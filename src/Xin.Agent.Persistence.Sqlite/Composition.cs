
namespace Xin.Agent.Service;

public sealed partial class RunStore
{
    public string RootOf(string instance)
    {
        lock (writer.Sync) return writer.Scalar("SELECT run FROM children WHERE child=$0", instance) as string ?? instance;
    }

}
