using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class SidecarProcessTests
{
    [Fact]
    public void Start_then_Stop_leaves_no_running_process()
    {
        using var sidecar = new SidecarProcess("cmd", "/c ping -n 60 127.0.0.1 > nul", "http://127.0.0.1:9/health");
        sidecar.Start();
        Assert.True(sidecar.IsRunning);
        sidecar.Stop();
        Assert.False(sidecar.IsRunning);
    }
}
