using Microsoft.Data.Sqlite;

namespace Xin.Agent.Persistence.Sqlite;

internal sealed class SqliteWriteContext(SqliteConnection db)
{
    internal object Sync { get; } = new();
    private readonly HashSet<Action> committed = [];
    private readonly HashSet<string> changed = [];
    internal void Changed(string run) => changed.Add(run);
    // Only direct parents project child status/result. Descendant interactions and inclusive
    // usage are separate projections and explicitly invalidate their ancestor subscribers.
    internal void ChildProjectionChanged(string run)
    {
        Changed(run);
        foreach (var parent in Rows("SELECT parent FROM invocations WHERE child=$0", r => r.GetString(0), run)) Changed(parent);
    }
    internal void DescendantProjectionChanged(string run)
    {
        Changed(run);
        foreach (var ancestor in Rows("SELECT ancestor FROM run_tree WHERE child=$0", r => r.GetString(0), run)) Changed(ancestor);
    }
    internal void SharedCallBudgetChanged(string run)
    {
        // execution/metrics exposes root-budget remaining calls even on sibling executions.
        var root = Scalar("SELECT root FROM invocations WHERE child=$0", run) as string ?? run;
        Changed(root);
        Changed(run);
        foreach (var member in Rows("SELECT child FROM run_tree WHERE ancestor=$0", r => r.GetString(0), root)) Changed(member);
    }
    internal void AfterCommit(Action action) => committed.Add(action);

    internal T Write<T>(Func<T> operation)
    {
        lock (Sync)
        {
            using var transaction = db.BeginTransaction();
            current = transaction;
            try
            {
                var value = operation();
                foreach (var run in changed)
                    Exec("UPDATE runs SET record_revision=record_revision+1 WHERE id=$0", run);
                transaction.Commit();
                foreach (var action in committed) action();
                return value;
            }
            finally { current = null; committed.Clear(); changed.Clear(); }
        }
    }

    private SqliteTransaction? current;
    private SqliteCommand Command(string sql, object?[] args)
    {
        var command = db.CreateCommand();
        command.Transaction = current;
        command.CommandText = sql;
        for (var i = 0; i < args.Length; ++i) command.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value);
        return command;
    }

    internal List<T> Rows<T>(string sql, Func<SqliteDataReader, T> read, params object?[] args)
    {
        using var command = Command(sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }

    internal int Exec(string sql, params object?[] args)
    {
        using var command = Command(sql, args);
        return command.ExecuteNonQuery();
    }

    internal object? Scalar(string sql, params object?[] args)
    {
        using var command = Command(sql, args);
        return command.ExecuteScalar();
    }

}
