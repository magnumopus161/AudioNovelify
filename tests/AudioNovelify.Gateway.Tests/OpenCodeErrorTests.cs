using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public class OpenCodeErrorTests
{
    [Fact]
    public async Task Failed_run_reports_the_error_event_not_the_step_events()
    {
        using var http = new HttpClient();
        var gateway = new LlmGateway(
            http,
            () => new LlmProviderSettings(LlmProviderKind.OpenCodeCli, "", "", ""),
            (_, _, _, _) => Task.FromResult(new CliProcessResult(
                1,
                """
                {"type":"step_start","part":{"type":"step-start"}}
                {"type":"error","error":{"type":"provider.go-access","message":"Subscription has ended.","status":403}}
                """,
                "")),
            executableResolver: (_, _) => "opencode");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.CompleteAsync("s", "u"));

        Assert.Equal("OpenCode CLI failed (exit 1): Subscription has ended.", ex.Message);
    }
}
