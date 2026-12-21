using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fukumieki.Tests;

[TestClass]
public sealed class TrendHistoryTests
{
    private const long Day = 86400;
    private const long Now = Day * 20000 + 3600;

    private sealed class Source : ITrendCandleSource
    {
        internal List<(long From, long To)> Calls { get; } = [];
        internal bool EmptyToday;
        internal decimal Price = 100;
        internal bool LastOpen;
        internal CancellationTokenSource? Cancel;

        public Task<ChartCandle[]> GetRangeAsync(string id, ChartTimeframe frame, long from, long to, CancellationToken token)
        {
            Calls.Add((from, to));
            Cancel?.Cancel();
            if (EmptyToday && from >= Now - 3600) return Task.FromResult<ChartCandle[]>([]);
            var result = new List<ChartCandle>();
            for (long time = from; time < to; time += 60)
                result.Add(new(time, Price, Price, Price, Price, !LastOpen || time + 60 < to));
            return Task.FromResult(result.ToArray());
        }
    }

    [TestMethod]
    public async Task CachedPreviewAndScrollingDoNotRefetchTheCurrentPage()
    {
        using var profile = new TemporaryProfile();
        var disk = new LocalSettingsStore(profile.SettingsPath).CreateCandleCache();
        var source = new Source();
        var session = new TrendHistory(source, "uid", ChartTimeframe.Minute);
        await session.LoadAsync(Now + 10, 50, disk, false, default);
        source.Calls.Clear();
        var reopened = new TrendHistory(source, "uid", ChartTimeframe.Minute);
        var preview = await reopened.LoadAsync(Now + 20, 50, disk, false, default, cachedOnly: true);
        Assert.HasCount(60, preview);
        Assert.IsEmpty(source.Calls);
        await reopened.LoadAsync(Now + 20, 50, disk, false, default);
        Assert.AreEqual((Now, Now + 20), source.Calls.Single());
        source.Calls.Clear();
        await reopened.LoadAsync(Now + 30, 200, disk, false, default, extend: true);
        Assert.AreEqual(Now - 3600, source.Calls.Single().To);
    }

    [TestMethod]
    public async Task ReopenReadsOnlyMissingHistoryAndRefreshReplacesPages()
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        var source = new Source();
        TrendHistory Session() => new(source, "id", ChartTimeframe.Minute);
        var disk = store.CreateCandleCache();
        var initial = await Session().LoadAsync(Now, 80, disk, false, default);
        Assert.HasCount(2, source.Calls);
        source.Calls.Clear();
        var reopened = Session();
        var data = await reopened.LoadAsync(Now, 80, store.CreateCandleCache(), false, default);
        CollectionAssert.AreEqual(initial, data);
        Assert.IsEmpty(source.Calls);
        await reopened.LoadAsync(Now + 180, 80, disk, false, default);
        Assert.AreEqual((Now, Now + 180), source.Calls.Single());
        source.Price = 120;
        var refreshed = await reopened.LoadAsync(Now + 180, 80, disk, true, default);
        Assert.IsTrue(refreshed.All(c => c.Close == 120));
        Assert.AreEqual(refreshed.Length, refreshed.DistinctBy(c => c.Time).Count());
        store.RemoveApiToken();
        await reopened.PersistAsync(disk, default);
        Assert.AreEqual(0L, disk.Size);
    }

    [TestMethod]
    public async Task EmptyIntervalIsCoveredButUnfinishedBarIsRechecked()
    {
        var source = new Source { EmptyToday = true };
        var session = new TrendHistory(source, "id", ChartTimeframe.Minute);
        await session.LoadAsync(Now, 100, null, false, default);
        source.Calls.Clear();
        await session.LoadAsync(Now, 100, null, false, default);
        Assert.IsEmpty(source.Calls);
        source.EmptyToday = false;
        source.LastOpen = true;
        var first = await session.LoadAsync(Now + 60, 100, null, false, default);
        Assert.IsFalse(first[^1].Complete);
        source.LastOpen = false;
        var next = await session.LoadAsync(Now + 120, 100, null, false, default);
        Assert.AreEqual((Now, Now + 120), source.Calls.Last());
        Assert.IsTrue(next[^2].Complete);
    }

    [TestMethod]
    public async Task CancellationNeverMarksAResponseAsCovered()
    {
        using var cts = new CancellationTokenSource();
        var source = new Source { Cancel = cts };
        var session = new TrendHistory(source, "id", ChartTimeframe.Minute);
        await Assert.ThrowsAsync<OperationCanceledException>(() => session.LoadAsync(Now, 50, null, false, cts.Token));
        source.Cancel = null;
        await session.LoadAsync(Now, 50, null, false, default);
        Assert.HasCount(2, source.Calls);
        Assert.AreEqual(source.Calls.First(), source.Calls.Last());
    }
}
