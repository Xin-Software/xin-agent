using Xin.Agent.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Xin.Agent.Persistence.Sqlite;

public sealed partial class RunStore
{
    public void RecordSelectionFallback(string run) => writer.Write(() =>
    {
        journal.Append(run, "resource.selection_fallback");
        return 0;
    });

    public void RecordResource(string run, Resource resource) => writer.Write(() =>
    {
        DemandResource(run, resource.Type, resource.Id);
        WriteResolution(run, resource);
        return 0;
    });

    private void WriteResolution(string run, Resource resource)
    {
        writer.Exec("INSERT INTO resolutions(run,type,id,revision) VALUES($0,$1,$2,$3)", run, resource.Type, resource.Id, resource.Revision);
        journal.Append(run, "resource.resolved", new { resource.Type, resource.Id, resource.Revision });
    }

    public List<object> Resolved(string owner, string run)
    {
        lock (writer.Sync)
        {
            Get(owner, run);
            return writer.Rows<object>("SELECT type,id,revision FROM resolutions WHERE run=$0 ORDER BY rowid LIMIT 128",
                r => new { type = r.GetString(0), id = r.GetString(1), revision = r.GetString(2) }, run);
        }
    }
}
