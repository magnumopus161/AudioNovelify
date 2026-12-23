using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class ModelSearchTests
{
    private static readonly string[] Models = ["openai/gpt-5", "openai/gpt-5-mini", "anthropic/claude-sonnet"];

    [Theory]
    [InlineData("mini", "openai/gpt-5-mini")]
    [InlineData("ANTH son", "anthropic/claude-sonnet")]
    public void Filters_by_every_term(string query, string expected) =>
        Assert.Equal([expected], ModelSearch.Filter(Models, query));

    [Theory]
    [InlineData("")]
    [InlineData("openai/gpt-5")]
    [InlineData("no-such-model")]
    public void Returns_everything_when_there_is_nothing_to_narrow(string query) =>
        Assert.Equal(Models, ModelSearch.Filter(Models, query));
}
