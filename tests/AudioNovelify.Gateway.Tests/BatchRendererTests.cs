using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class BatchRendererTests
{
    [Fact]
    public void SubBatch_sorts_by_length_and_respects_min_size()
    {
        var lens = new[] { 100, 5, 50, 7 };
        var groups = BatchRenderer.SubBatch(lens, minSize: 2, ratio: 5.0);
        Assert.Equal(2, groups.Count);
        Assert.Equal(new[] { 1, 3 }, groups[0]);
    }
}
