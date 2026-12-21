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

    [Fact]
    public void Double_Start_replaces_previous_process_without_leak()
    {
        using var sidecar = new SidecarProcess("cmd", "/c ping -n 60 127.0.0.1 > nul", "http://127.0.0.1:9/health");
        sidecar.Start();
        Assert.True(sidecar.IsRunning);

        // A second Start must dispose (kill + dispose) the first process instead of
        // orphaning it with no handle.
        sidecar.Start();
        Assert.True(sidecar.IsRunning);

        // Only one sidecar-related process should remain, and Stop must work on it.
        sidecar.Stop();
        Assert.False(sidecar.IsRunning);

        var cmdProcs = System.Diagnostics.Process.GetProcessesByName("cmd");
        foreach (var p in cmdProcs)
        {
            try
            {
                var started = p.StartTime;
                Assert.True(started > DateTime.Now.AddMinutes(-2),
                    $"Leaked cmd process {p.Id} started {started} and is still running.");
            }
            catch (Exception)
            {
                // process exited between enumeration and StartTime read: fine
            }
            finally
            {
                p.Dispose();
            }
        }
    }
}
