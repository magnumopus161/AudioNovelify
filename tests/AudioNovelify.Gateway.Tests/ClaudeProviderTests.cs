using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class ClaudeProviderTests
{
    [Fact]
    public async Task Complete_runs_claude_without_tools_and_returns_the_result_text()
    {
        IReadOnlyList<string> seenArgs = [];
        string? seenInput = null;
        using var http = new HttpClient();
        var gateway = new LlmGateway(
            http,
            () => new LlmProviderSettings(LlmProviderKind.ClaudeCli, "", "", "haiku"),
            (_, args, input, _) =>
            {
                seenArgs = args;
                seenInput = input;
                return Task.FromResult(new CliProcessResult(0, """{"type":"result","is_error":false,"result":"[1]"}""", ""));
            },
            executableResolver: (_, _) => "claude");

        var text = await gateway.CompleteAsync("system", "user");

        Assert.Equal("[1]", text);
        Assert.Contains("--safe-mode", seenArgs);
        Assert.Equal("", seenArgs[seenArgs.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("haiku", seenArgs[seenArgs.ToList().IndexOf("--model") + 1]);
        Assert.Contains("user", seenInput);
    }

    [Fact]
    public async Task Model_list_comes_from_the_cli()
    {
        using var http = new HttpClient();
        var gateway = new LlmGateway(
            http,
            () => new LlmProviderSettings(LlmProviderKind.ClaudeCli, "", "", ""),
            (_, _, _, _) => Task.FromResult(new CliProcessResult(
                0,
                """{"type":"control_response","response":{"subtype":"success","response":{"models":[{"value":"default"},{"value":"model-a"},{"value":"model-b"}]}}}""",
                "")),
            executableResolver: (_, _) => "claude");

        var result = await gateway.ListModelsAsync();

        Assert.Equal(["model-a", "model-b"], result.Models);
    }

    [Fact]
    public void Error_payload_throws() =>
        Assert.Throws<InvalidOperationException>(() =>
            LlmJsonHelper.ParseClaudeJsonOutput("""{"is_error":true,"result":"limit reached"}"""));

    [Fact]
    public void Config_key_round_trips() =>
        Assert.Equal(
            LlmProviderKind.ClaudeCli,
            LlmProviderSettings.ParseProvider(LlmProviderSettings.ToConfigKey(LlmProviderKind.ClaudeCli)));
}
