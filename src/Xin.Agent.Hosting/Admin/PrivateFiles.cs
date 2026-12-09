using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xin.Agent.Core;

namespace Xin.Agent.Hosting;

internal static class PrivateFiles
{
    internal const UnixFileMode DirectoryMode = (UnixFileMode)448;
    internal const UnixFileMode FileMode600 = (UnixFileMode)384;
    // Linux statx has the same fixed-width ABI on x64 and arm64.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Owner;
        [FieldOffset(28)] public ushort Mode;
    }
    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int dir, string path, int flags, uint mask, out Stat stat);
    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int flock(int fd, int operation);

    internal static bool Check(string path, bool directory = false)
    {
        if (statx(-100, path, 0x100, 0x7ff, out var stat) != 0)
        {
            if (Marshal.GetLastPInvokeError() == 2) return false;
            throw new IOException($"Cannot inspect {path}");
        }
        if (stat.Owner != geteuid() || stat.Mode != (directory ? 0x41c0 : 0x8180) || (!directory && stat.Links != 1))
            throw new InvalidDataException($"Unsafe ownership, type or permissions on {path} (expected {(directory ? "0700" : "0600")}).");
        return true;
    }

    internal static void DirectoryAt(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        // A systemd user sandbox maps only the service UID. Root-owned system
        // directories then report the namespace overflow UID. Trust that mapping
        // only for fixed OS ancestors, never for the user's application files.
        if (statx(-100, "/", 0x100, 0x7ff, out var root) != 0) throw new IOException("Cannot inspect filesystem root");
        for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
        {
            if (statx(-100, parent, 0x100, 0x7ff, out var metadata) != 0)
            {
                if (Marshal.GetLastPInvokeError() == 2) continue;
                throw new IOException($"Cannot inspect {parent}");
            }
            bool systemOwner = metadata.Owner == 0 || metadata.Owner == root.Owner && parent is "/" or "/home" or "/var" or "/var/home" or "/tmp" or "/var/tmp";
            bool stickyRoot = (systemOwner || metadata.Owner == geteuid()) && (metadata.Mode & 0x200) != 0;
            if ((metadata.Mode & 0xf000) != 0x4000 || !systemOwner && metadata.Owner != geteuid() ||
                (metadata.Mode & 0x12) != 0 && !stickyRoot)
                throw new InvalidDataException($"Untrusted application directory ancestor: {parent}");
        }
        Directory.CreateDirectory(path, DirectoryMode);
        Skills.CheckPath(path);
        Check(path, true);
    }

    internal static FileStream Create(string path) => !OperatingSystem.IsLinux() ? throw new PlatformNotSupportedException() : new(path, new FileStreamOptions
    {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        UnixCreateMode = FileMode600
    });

    internal static void Write(string path, byte[] bytes)
    {
        Check(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = Create(temporary)) { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    internal static FileStream Lock(string path)
    {
        Check(path);
        var fd = open(path, 2 | 0x40 | 0x20000 | 0x80000, 384); // O_RDWR | O_CREAT | O_NOFOLLOW | O_CLOEXEC
        if (fd < 0) throw new IOException("Cannot open administration lock");
        var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(fd, true);
        if (flock(fd, 2) == 0) return new FileStream(handle, FileAccess.ReadWrite);
        handle.Dispose();
        throw new IOException("Cannot lock credential store");
    }
}

internal interface ICredentialStore
{
    string? Find(string id);
    void Change(Action<Dictionary<string, string>> update);
}

internal sealed class FileCredentials(string directory) : ICredentialStore
{
    private sealed record Document(int Version, Dictionary<string, string> Credentials);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private string PathName => Path.Combine(directory, "auth.json");
    private Dictionary<string, string> Read()
    {
        PrivateFiles.DirectoryAt(directory);
        if (!PrivateFiles.Check(PathName)) return [];
        var doc = JsonSerializer.Deserialize<Document>(Skills.ReadFile(PathName, 131072), Json);
        if (doc?.Version != 1 || doc.Credentials == null) throw new InvalidDataException("Unsupported auth.json format");
        return doc.Credentials;
    }
    internal void Protect(ProtectedValues redaction) { foreach (var value in Read().Values) redaction.Register(value); }
    public string? Find(string id) => Read().GetValueOrDefault(id);
    public void Change(Action<Dictionary<string, string>> update)
    {
        PrivateFiles.DirectoryAt(directory);
        using var held = PrivateFiles.Lock(Path.Combine(directory, ".auth.lock"));
        var values = Read();
        var previous = JsonSerializer.Serialize(values);
        update(values);
        if (JsonSerializer.Serialize(values) != previous)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document(1, values), Json);
            if (bytes.Length > 131072) throw new InvalidDataException("Credential store capacity exceeded.");
            PrivateFiles.Write(PathName, bytes);
        }
    }
    internal static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
