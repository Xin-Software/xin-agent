using System.Collections.Concurrent;

namespace Xin.Agent.Core;

// One replaceable preview per active run. Replay and final outcomes remain in the execution journal.
public sealed class ExecutionPreviews(ProtectedValues secrets)
{
    private readonly ConcurrentDictionary<string, Preview> current = new();
    public sealed record Preview(string Attempt, long Version, string Text, string Kind);

    public void Update(string run, string attempt, long version, string text, bool process = false)
    {
        if (text.Length > 8192) throw new InvalidDataException("stream_output_limit");
        current[run] = new(attempt, version, secrets.Preview(text), process ? "process.preview" : "assistant.preview");
    }

    public Preview? Read(string run) => current.GetValueOrDefault(run);
    public void Clear(string run, string attempt)
    {
        if (current.TryGetValue(run, out var value) && value.Attempt == attempt)
            current.TryRemove(new KeyValuePair<string, Preview>(run, value));
    }
}
