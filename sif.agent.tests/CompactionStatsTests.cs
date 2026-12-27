using System.Globalization;
using sif.agent.Services;
using Xunit;

namespace sif.agent.tests;

public sealed class CompactionStatsTests
{
    [Fact]
    public async Task ReportsNothingWhenHistoryWasNotCompacted()
    {
        var stats = new CompactionStats();

        Assert.False(await stats.TrackAsync((_, _) => Task.FromResult(false), false, () => 100, default));
        Assert.Null(stats.Format());
    }

    [Fact]
    public async Task TracksHistorySizeAroundCompactionAndPassesForce()
    {
        var stats = new CompactionStats();
        var tokens = 900;
        var forced = false;

        Assert.True(await stats.TrackAsync(
            (force, _) =>
            {
                forced = force;
                tokens = 200;
                return Task.FromResult(true);
            },
            true,
            () => tokens,
            default));

        Assert.True(forced);
        Assert.StartsWith("compacted 1 time in ", stats.Format());
        Assert.EndsWith("history ~900 → ~200 tokens", stats.Format());
    }

    [Fact]
    public void FormatsEveryCompactionWithTheirTotalTime()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            var stats = new CompactionStats();
            stats.Record(180000, 30000, TimeSpan.FromSeconds(4));
            stats.Record(181000, 32000, TimeSpan.FromSeconds(3.5));

            Assert.Equal(
                "compacted 2 times in 7.5s | history ~180,000 → ~30,000, ~181,000 → ~32,000 tokens",
                stats.Format());
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
