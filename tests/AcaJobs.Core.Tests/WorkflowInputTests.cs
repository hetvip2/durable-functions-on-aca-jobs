using AcaJobs.Core;
using Xunit;

namespace AcaJobs.Core.Tests;

public sealed class WorkflowInputTests
{
    private static readonly AcaJobTarget Target = new("subscription", "resource-group", "job");

    [Fact]
    public void FanOutDefaultsToFiveShards()
    {
        var input = new WorkflowInput(Target).ForMode("fanout");

        Assert.Equal(5, input.FanOut);
        Assert.False(input.FailAfterStart);
    }

    [Fact]
    public void FanOutAcceptsTwentyFiveShards()
    {
        var input = new WorkflowInput(Target, FanOut: 25).ForMode("fanout");

        Assert.Equal(25, input.FanOut);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void FanOutRejectsShardCountsOutsideSupportedRange(int shardCount)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new WorkflowInput(Target, FanOut: shardCount).ForMode("fanout"));

        Assert.Equal("FanOut must be between 1 and 50.", error.Message);
    }
}