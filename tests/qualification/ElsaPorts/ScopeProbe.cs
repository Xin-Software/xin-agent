using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xin.Agent.Core;
using Xin.Agent.Persistence.Sqlite;

namespace PortProbe;

// Exercise the actual Xin resource-scope persistence code, independently of native scheduling.
internal static class ScopeProbe
{
    internal static void Check(string directory, string phase)
    {
        var path = Path.Combine(directory, "scopes.db");
        using var store = new RunStore(path);
        var run = store
            .Admit("owner", new Submission("echo", "xin-echo-v1", "probe", "scope", null, "scope"))
            .RunId;
        if (phase == "start")
        {
            store.RouteInput(run, "", "fork", "", ["tool/common", "tool/tests", "tool/review"]);
            store.RouteInput(run, "fork", "left", "", ["tool/common", "tool/tests"]);
            store.RouteInput(run, "fork", "right", "", ["tool/common", "tool/review"]);
            store.RouteInput(run, "left", "join", "", null);
            store.RouteInput(run, "right", "join", "", null);
            store.RouteInput(run, "left", "alternative", "", null);
            store.RouteInput(run, "right", "restricted", "", ["tool/common"]);
            store.RouteInput(run, "left", "repeated", "", null);
            store.RouteInput(run, "right", "repeated", "", null);
        }
        using var db = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path }.ToString()
        );
        db.Open();
        foreach (
            var (target, expected) in new (string, string[])[]
            {
                ("join", ["tool/common"]),
                ("alternative", ["tool/common", "tool/tests"]),
                ("restricted", ["tool/common"]),
                // Existing storage is run/activity-scoped: a later visit retains the earlier intersection.
                ("repeated", ["tool/common"]),
            }
        )
        {
            using var command = db.CreateCommand();
            command.CommandText =
                "SELECT grants FROM resource_scopes WHERE run=$run AND block=$target";
            command.Parameters.AddWithValue("$run", run);
            command.Parameters.AddWithValue("$target", target);
            var actual = JsonSerializer.Deserialize<string[]>((string)command.ExecuteScalar()!)!;
            if (!actual.Order().SequenceEqual(expected.Order()))
                throw new InvalidOperationException("Unexpected persisted scope for " + target);
        }
        Console.WriteLine(
            "Resource scopes: intersection, exclusive selection, narrowing and repeated-visit limitation verified."
        );
    }
}
