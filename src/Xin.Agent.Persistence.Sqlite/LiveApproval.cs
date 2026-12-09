using Xin.Agent.Core;
using System.Security.Cryptography;
using System.Text;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public async Task<string> ApprovedServiceNameAsync(string run, CancellationToken cancellationToken)
    {
        const string operation = "service_name:{}";
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operation)));
        var interaction = Guid.NewGuid().ToString("N");
        writer.Write(() =>
        {
            if ((string?)writer.Scalar("SELECT state FROM runs WHERE id=$0", run) != "running")
                throw new InvalidOperationException("run_closed");
            writer.Exec("INSERT INTO live_grants VALUES($0,$1,$2,0)", run, interaction, digest);
            writer.Exec("INSERT INTO interactions(id,run,revision,state,expires) VALUES($0,$1,1,'pending',$2)", interaction,
                run, DateTimeOffset.UtcNow.AddSeconds(45).ToString("O"));
            journal.Append(run, "interaction.requested");
            return 0;
        });
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = writer.Write(() =>
            {
                var decision = Interactions(null, interaction).Single();
                if (decision.State == "pending" && DateTimeOffset.Parse(decision.ExpiresAt) > DateTimeOffset.UtcNow) return 0;
                if (decision.State == "pending") CloseInteraction(run, "expired");
                if (decision.State != "resolved" || decision.Response != "approve") return -1;
                if (writer.Exec("UPDATE live_grants SET consumed=1 WHERE run=$0 AND interaction=$1 AND digest=$2 AND consumed=0", run, interaction, digest) != 1)
                    throw new InvalidOperationException("grant_invalid");
                InvokeServiceName(run);
                return 1;
            });
            if (outcome > 0) return "xin-agent";
            if (outcome < 0) throw new InvalidOperationException("approval_denied");
            await Task.Delay(100, cancellationToken);
        }
    }

    public List<Run> LiveRecoveries()
    {
        lock (writer.Sync) return writer.Rows($"SELECT {Columns} FROM runs JOIN live_grants ON run=id WHERE state IN ('running','cancelling')", ReadRun);
    }
}
