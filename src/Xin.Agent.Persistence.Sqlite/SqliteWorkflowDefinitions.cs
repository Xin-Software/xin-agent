using Xin.Agent.Core;
using System.Text.Json;

namespace Xin.Agent.Persistence.Sqlite;

internal sealed class SqliteWorkflowDefinitions(SqliteWriteContext writer) : IWorkflowDefinitions
{
    public List<WorkflowFileReference> Files()
    {
        lock (writer.Sync)
            return writer.Rows(
                "SELECT id,version,path FROM workflow_files",
                r => new WorkflowFileReference(
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2)
                )
            );
    }

    public List<string> CallableRevisions()
    {
        lock (writer.Sync)
            return writer.Rows("SELECT version FROM workflow_revisions WHERE CASE WHEN json_valid(body) THEN json_type(body,'$.customProperties.xinCallable') END = 'object'", r => r.GetString(0));
    }

    public string? RevisionBody(string version)
    {
        lock (writer.Sync) return writer.Scalar("SELECT body FROM workflow_revisions WHERE version=$0", version) as string;
    }

    public bool IsPublished(string id, string version)
    {
        lock (writer.Sync) return writer.Scalar("SELECT 1 FROM workflow_history WHERE id=$0 AND version=$1", id, version) != null;
    }

    public void RecordDefinition(DefinitionFile file, bool published) =>
        writer.Write(() => WriteDefinition(file, published));

    private int WriteDefinition(DefinitionFile file, bool published)
    {
        writer.Exec(
            "INSERT OR IGNORE INTO workflow_revisions VALUES($0,$1,$2)",
            file.Version,
            file.Id,
            file.Body
        );
        if (published)
        {
            writer.Exec(
                "INSERT OR REPLACE INTO workflow_files VALUES($0,$1,$2)",
                file.Id,
                file.Version,
                file.Path
            );
            writer.Exec(
                "INSERT OR REPLACE INTO workflow_history VALUES($0,$1,$2)",
                file.Id,
                file.Version,
                DateTimeOffset.UtcNow.ToString("O")
            );
        }
        return 0;
    }

    public JsonElement PublishedBody(string id, string version)
    {
        lock (writer.Sync) return JsonSerializer.Deserialize<JsonElement>((string?)writer.Scalar("SELECT body FROM workflow_revisions WHERE id=$0 AND version=$1", id, version) ?? throw new ApiError(404, "unknown_revision"));
    }

    public List<string> HistoryVersions(string id)
    {
        lock (writer.Sync)
            return writer.Rows(
                "SELECT version FROM workflow_history WHERE id=$0 ORDER BY published DESC",
                r => r.GetString(0),
                id
            );
    }

    public void RemoveFile(string id) =>
        writer.Write(() => writer.Exec("DELETE FROM workflow_files WHERE id=$0", id));

    public List<string> DraftIds()
    {
        lock (writer.Sync)
            return writer.Rows(
                "SELECT id FROM workflow_drafts UNION SELECT id FROM workflow_history ORDER BY id",
                r => r.GetString(0)
            );
    }

    public WorkflowDraft? Draft(string id)
    {
        lock (writer.Sync)
            return writer.Rows(
                    "SELECT revision,basis,design FROM workflow_drafts WHERE id=$0",
                    r => new WorkflowDraft(
                        id,
                        r.GetInt64(0),
                        r.IsDBNull(1) ? null : r.GetString(1),
                        JsonSerializer.Deserialize<JsonElement>(r.GetString(2))
                    ),
                    id
                )
                .SingleOrDefault();
    }

    public void DiscardDraft(string id, long revision) =>
        writer.Write(() =>
        {
            if (writer.Exec("DELETE FROM workflow_drafts WHERE id=$0 AND revision=$1", id, revision) != 1)
                throw new ApiError(409, "draft_changed");
            return 0;
        });

    public WorkflowDraft SaveDraft(string id, long expected, string? basis, JsonElement design) =>
        writer.Write(() => WriteDraft(id, expected, basis, design));

    public WorkflowDraft PublishDraft(DefinitionFile file, WorkflowDraft draft) => writer.Write(() =>
    {
        WriteDefinition(file, true);
        return WriteDraft(file.Id, draft.Revision, file.Version, draft.Design);
    });

    private WorkflowDraft WriteDraft(string id, long expected, string? basis, JsonElement design)
    {
        var current = Draft(id);
        if ((current?.Revision ?? 0) != expected)
            throw new ApiError(409, "draft_changed");
        writer.Exec("INSERT INTO workflow_clock DEFAULT VALUES");
        var revision = Convert.ToInt64(writer.Scalar("SELECT last_insert_rowid()"));
        writer.Exec("DELETE FROM workflow_clock WHERE tick<$0", revision);
        writer.Exec(
            "INSERT OR REPLACE INTO workflow_drafts VALUES($0,$1,$2,$3)",
            id,
            revision,
            basis,
            design.GetRawText()
        );
        return Draft(id)!;
    }
}
