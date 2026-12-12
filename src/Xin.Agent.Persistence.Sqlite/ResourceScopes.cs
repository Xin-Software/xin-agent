using Xin.Agent.Core;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    private string[]? Scope(string run, string block) =>
        writer.Scalar("SELECT grants FROM resource_scopes WHERE run=$0 AND block=$1", run, block) is string json
            ? JsonSerializer.Deserialize<string[]>(json) : null;

    private void SaveScope(string run, string block, IEnumerable<string> keys) =>
        writer.Exec("INSERT OR REPLACE INTO resource_scopes VALUES($0,$1,$2)", run, block,
            JsonSerializer.Serialize(keys.Distinct().Order(StringComparer.Ordinal)));

    public void DemandResource(string run, string type, string id)
    {
        lock (writer.Sync)
        {
            var owner = writer.Scalar("SELECT owner FROM runs WHERE id=$0", run) as string
                ?? throw new InvalidOperationException("unknown_run");
            var key = type + "/" + id;
            var active = Catalog.CurrentBlock.Value;
            if (!InvocationPolicyCurrent(run) || !Catalog.Permits(owner, key) || Scope(run, "") is { } admitted && !admitted.Contains(key) ||
                active?.Run == run && Scope(run, active.Value.Block) is { } local && !local.Contains(key))
                throw new InvalidOperationException("resource_grant_denied") { Data = { ["xin.diagnostic"] = "permission" } };
        }
    }

    public void RouteInput(string run, string source, string target, string value, string[]? grants, bool persistValue = true) => writer.Write(() =>
    {
        // A join can only keep grants available on every contributing leg.
        var inherited = Scope(run, source);
        var previous = Scope(run, target);
        var scopes = new[] { inherited, grants, previous }.OfType<string[]>().ToArray();
        if (scopes.Length != 0)
            SaveScope(run, target, scopes.Skip(1).Aggregate(scopes[0].AsEnumerable(), (a, b) => a.Intersect(b)));
        if (!persistValue) return 0;
        return writer.Exec("INSERT OR REPLACE INTO block_values VALUES($0,$1,$2)", run, "input." + target, Catalog.Secrets.Redact(value));
    });
}
