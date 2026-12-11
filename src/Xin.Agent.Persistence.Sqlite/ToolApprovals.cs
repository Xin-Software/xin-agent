using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xin.Agent.Core;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    private (string Proposal, string Digest) ToolProposal(string run, string visit, Resource tool, JsonElement arguments)
    {
        DemandResource(run, tool.Type, tool.Id);
        var descriptor = (ToolDescriptor)tool.Capabilities!;
        var workspace = descriptor.Workspace == "none" ? null : SelectedWorkspace(run, descriptor.Workspace == "write");
        var proposal = JsonSerializer.Serialize(new { run, visit, tool = tool.Id, tool.Revision, arguments, workspace, access = descriptor.Workspace, descriptor.Network }, JsonSerializerOptions.Web);
        return (proposal, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(proposal))));
    }

    public void StageToolApproval(string run, string visit, string block, Resource tool, JsonElement arguments) => writer.Write(() =>
    {
        var (proposal, digest) = ToolProposal(run, visit, tool, arguments);
        writer.Exec("INSERT INTO block_questions VALUES($0,$1,$2,'confirm',$3,$4,$5,'staged',NULL,NULL,NULL,$6,$7)", visit, run, block,
            "Approve " + tool.Id + " once?", proposal, "[\"approve\",\"reject\"]", Now(), DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        writer.Exec("INSERT INTO tool_approvals VALUES($0,$1,NULL)", visit, digest);
        journal.Append(run, "tool.proposed", new { tool = tool.Id, tool.Revision, interactionId = visit });
        return 0;
    });

    public void ConsumeToolApproval(string run, string call, Resource tool, JsonElement arguments) => writer.Write(() =>
    {
        var block = Catalog.CurrentBlock.Value;
        if (block?.Run != run) throw new InvalidOperationException("tool_approval_required");
        var (_, digest) = ToolProposal(run, block.Value.Visit, tool, arguments);
        if (!OperationAdmitted(run) || writer.Exec("""
            UPDATE tool_approvals SET call=$0 WHERE call IS NULL AND digest=$1 AND visit=$2 AND EXISTS
            (SELECT 1 FROM block_questions q JOIN runs r ON r.id=q.run WHERE q.id=$2 AND q.run=$3 AND q.state='resolved'
            AND q.answer='approve' AND q.expires>$4)
            """, call, digest, block.Value.Visit, run, Now()) != 1)
            throw new InvalidOperationException("tool_approval_required");
        journal.Append(run, "tool.approved", new { tool = tool.Id, interactionId = block.Value.Visit });
        return 0;
    });
}
