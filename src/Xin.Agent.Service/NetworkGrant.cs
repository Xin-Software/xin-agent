using System.Net;
using System.Net.Sockets;

namespace Xin.Agent.Service;

public sealed record NetworkTarget(string Name, string Address, int Port)
{
    public IPEndPoint Endpoint()
    {
        if (string.IsNullOrEmpty(Name) || Name.Length > 32 || !Name.All(char.IsAsciiLetterOrDigit) ||
            !IPAddress.TryParse(Address, out var ip) || Port is < 1 or > 65535)
            throw new InvalidDataException("Invalid command network target");
        return new IPEndPoint(ip, Port);
    }
}

// Each socket is bound to one configured IP and port. The child has no route to any other destination.
internal sealed class NetworkGrant : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(10));
    private readonly List<Task> workers = [];
    public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("xin-egress-").FullName;
    private int attempts;
    private int failed;

    public NetworkGrant(NetworkTarget[] targets)
    {
        try
        {
            foreach (var target in targets)
            {
                var remote = target.Endpoint();
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(DirectoryPath, target.Name)));
                    socket.Listen(2);
                    workers.Add(Serve(socket, remote, lifetime.Token));
                }
                catch { socket.Dispose(); throw; }
            }
        }
        catch
        {
            lifetime.Cancel();
            Task.WhenAll(workers).GetAwaiter().GetResult();
            lifetime.Dispose();
            Directory.Delete(DirectoryPath, true);
            throw;
        }
    }

    private async Task Serve(Socket listener, IPEndPoint target, CancellationToken ct)
    {
        using (listener)
        {
            try
            {
                while (!ct.IsCancellationRequested && Volatile.Read(ref attempts) < 8)
                {
                    using var local = await listener.AcceptAsync(ct);
                    if (Interlocked.Increment(ref attempts) > 8) throw new IOException("network_connection_limit");
                    using var remote = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    await remote.ConnectAsync(target, ct);
                    using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var send = Copy(local, remote, connection.Token);
                    var receive = Copy(remote, local, connection.Token);
                    var first = await Task.WhenAny(send, receive);
                    if (first.IsFaulted) await connection.CancelAsync();
                    await Task.WhenAll(send, receive);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e) when (e is SocketException or IOException) { Interlocked.Exchange(ref failed, 1); }
        }
    }

    private static async Task Copy(Socket source, Socket destination, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var total = 0;
        while (true)
        {
            int size = await source.ReceiveAsync(buffer, SocketFlags.None, ct);
            if (size == 0) { destination.Shutdown(SocketShutdown.Send); return; }
            if ((total += size) > 65536) throw new IOException("network_byte_limit");
            for (var sent = 0; sent < size;)
            {
                int count = await destination.SendAsync(buffer.AsMemory(sent, size - sent), SocketFlags.None, ct);
                if (count == 0) throw new IOException("network_closed");
                sent += count;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        await Task.WhenAll(workers);
        lifetime.Dispose();
        Directory.Delete(DirectoryPath, true);
        if (Volatile.Read(ref failed) != 0) throw new IOException("network_grant_failed");
    }
}
