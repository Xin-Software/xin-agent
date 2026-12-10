using Xin.Agent.Core;
using Xunit;

namespace Xin.Agent.Tests;

public sealed class ExecutionPreviewTests
{
    [Fact]
    public void SplitCredentialsAndStaleAttemptsStayOutOfPreviews()
    {
        var catalog = new Catalog();
        catalog.Secrets.Register("example-token");
        var previews = catalog.Previews;
        previews.Update("run", "first", 1, "Output example-to");
        Assert.Equal("Output ", previews.Read("run")!.Text);
        previews.Update("run", "second", 2, "Output example-token received", process: true);
        previews.Clear("run", "first");
        Assert.Equal("Output [redacted] received", previews.Read("run")!.Text);
        Assert.Null(new Catalog().Previews.Read("run"));
        previews.Clear("run", "second");
        Assert.Null(previews.Read("run"));
    }
}
