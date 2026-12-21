using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fukumieki.Tests;

[TestClass]
public sealed class TrendTests
{
    private static ChartCandle Bar(int i, decimal p) => new(i, p, p + 0.1m, p - 0.1m, p);

    [TestMethod]
    public void StableProfileHoldsThroughShortPullbackButClearsInRange()
    {
        var bars = Enumerable.Range(0, 360).Select(i =>
            Bar(i, i < 300 ? 100 + i : i < 308 ? 399 - (i - 299) : 391 + i % 2)).ToArray();
        foreach (var method in new[] { TrendMethod.Price, TrendMethod.Cross })
        {
            var options = new TrendOptions(Method: method, PriceProfile: 4);
            var stable = Trend.Evaluate(bars, options);
            var baseline = Trend.Evaluate(bars, options with { Profile = 2, PriceProfile = 2, EfficiencyPeriod = 20 });
            Assert.AreEqual(TrendState.Up, stable[307].State);
            Assert.AreEqual(TrendState.Flat, baseline[307].State);
            Assert.AreEqual(TrendState.Flat, stable[^1].State);
        }
    }

    [TestMethod]
    public void MovingAveragesAndAdxRequireConfirmationAndDetectBothDirections()
    {
        foreach (var method in new[] { TrendMethod.Price, TrendMethod.Cross, TrendMethod.Adx })
        foreach (int side in new[] { 1, -1 })
        {
            var bars = Enumerable.Range(0, 300).Select(i => Bar(i, 500 + i * side)).ToArray();
            var points = Trend.Evaluate(bars, new(Method: method));
            int first = method switch { TrendMethod.Price => 199, TrendMethod.Cross => 49, _ => 27 };
            Assert.AreEqual(TrendState.Unknown, points[first - 1].State);
            Assert.AreEqual(TrendState.Transition, points[first].State);
            Assert.AreEqual(side, points[first + 1].Direction);
            Assert.AreEqual(side, points[^1].Direction);
            if (method == TrendMethod.Price) Assert.AreEqual(500 + side * 99.5m, points[first].First);
        }
    }

    [TestMethod]
    public void RangeJumpAndZeroVolatilityDoNotStartAnEmaTrend()
    {
        var bars = Enumerable.Range(0, 300).Select(i => Bar(i, i < 250 ? 100 : 130 + i % 2)).ToArray();
        foreach (var method in new[] { TrendMethod.Price, TrendMethod.Cross })
        {
            var points = Trend.Evaluate(bars, new(Method: method, PriceProfile: 4));
            Assert.IsTrue(points.All(p => p.Direction == 0));
            Assert.AreEqual(TrendState.Flat, points[^1].State);
        }
        var constant = Enumerable.Range(0, 300).Select(i => new ChartCandle(i, 1, 1, 1, 1)).ToArray();
        foreach (var method in Enum.GetValues<TrendMethod>())
            Assert.IsTrue(Trend.Evaluate(constant, new(Method: method)).All(p => p.Direction == 0));
    }

    [TestMethod]
    public void FutureBarsNeverChangeConfirmedPoints()
    {
        var bars = Enumerable.Range(0, 150).Select(i => Bar(i, 100 + (decimal)Math.Sin(i / 3d) * 10 + i / 5m)).ToArray();
        foreach (var method in Enum.GetValues<TrendMethod>())
        {
            var options = new TrendOptions(Method: method, Period: 30);
            var all = Trend.Evaluate(bars, options);
            for (int i = 1; i < bars.Length; i++)
                Assert.AreEqual(all[i - 1], Trend.Evaluate(bars[..i], options)[^1]);
            if (method == TrendMethod.Structure)
            {
                Assert.IsTrue(all.Count(p => p.Pivot != null) > 5);
                Assert.IsTrue(all.Select((p, i) => p.Pivot is null || p.Pivot.Index < i).All(b => b));
            }
        }
    }

    [TestMethod]
    public void ZigZagRequiresClosingBreakAndRetracementBeforeConfirm()
    {
        var s = new MarketStructure(new(Reversal: 2));
        int i = 0;
        TrendPoint Next(decimal price, decimal? open = null, decimal? low = null) =>
            s.Next(i++, new(i, open ?? price, Math.Max(price, open ?? price), low ?? price, price), 1, 1);
        Next(100); Next(104); Next(101); Next(111); Next(108); Next(105);
        Assert.AreEqual(TrendState.Up, Next(108).State);
        var bos = Next(112);
        Assert.AreEqual("BoS ↑", bos.Event);
        Assert.AreEqual(new Swing(3, 111, "HH"), bos.BrokenLevel);
        var continuation = Next(113);
        Assert.IsNull(continuation.Event);
        Assert.IsNull(continuation.BrokenLevel);
        Assert.AreEqual(TrendState.Up, Next(111, low: 103).State);
        var change = Next(102, 110);
        Assert.AreEqual("CHoCH ↓", change.Event);
        Assert.AreEqual(TrendState.Transition, change.State);
        Next(99); Next(103); Next(106);
        Assert.AreEqual(TrendState.Transition, Next(103).State);
        var confirm = Next(98);
        Assert.AreEqual("Confirm ↓", confirm.Event);
        Assert.AreEqual(TrendState.Down, confirm.State);
    }

    [TestMethod]
    public void ConfirmIsOnlyTheFirstBreakOfANewSwingAfterChoch()
    {
        foreach (var side in new[] { 1, -1 })
        {
            var structure = new MarketStructure(new(Reversal: 2));
            int i = 0;
            TrendPoint Next(decimal value)
            {
                var price = 100 + side * (value - 100);
                return structure.Next(i++, new(i, price, price, price, price), 1, 1);
            }
            foreach (var price in new[] { 100, 104, 101, 111, 108, 105, 108, 112, 115, 112 })
                Next(price);
            Assert.AreEqual(side > 0 ? "CHoCH ↓" : "CHoCH ↑", Next(103).Event);
            Assert.IsNull(Next(99).Event);
            Assert.IsNull(Next(102).Event);
            Assert.IsNull(Next(99.95m).Event);
            Assert.AreEqual(side > 0 ? "Confirm ↓" : "Confirm ↑", Next(98).Event);
            Assert.IsNull(Next(97).Event);
            Next(101);
            Next(98);
            Assert.AreEqual(side > 0 ? "BoS ↓" : "BoS ↑", Next(96).Event);
        }
    }

    [TestMethod]
    public void ConfirmRequiresBreakingTheReversalExtremeAgainstThePreviousTrend()
    {
        foreach (var side in new[] { 1, -1 })
        foreach (var resume in new[] { false, true })
        {
            var structure = new MarketStructure(new(Reversal: 2));
            int i = 0;
            TrendPoint Next(decimal value)
            {
                var price = 100 + side * (value - 100);
                return structure.Next(i++, new(i, price, price, price, price), 1, 1);
            }
            foreach (var price in new[] { 100, 104, 101, 111, 108, 105, 108, 112, 115 })
                Next(price);
            Assert.AreEqual(side, Next(112).Direction);
            Assert.AreEqual(side > 0 ? "CHoCH ↓" : "CHoCH ↑", Next(103).Event);
            // The inner swing at 104 must not replace the reversal extreme at 99.
            foreach (var price in new[] { 99, 108, 104, 107, 102 })
                Assert.IsNull(Next(price).Event);
            var result = Next(resume ? 116 : 98);
            if (resume)
            {
                Assert.IsNull(result.Event);
                Assert.IsNull(Next(98).Event);
            }
            else
            {
                Assert.AreEqual(-side, result.Direction);
                Assert.AreEqual(side > 0 ? "Confirm ↓" : "Confirm ↑", result.Event);
                Assert.IsNull(Next(97).Event);
            }
        }
    }

    [TestMethod]
    public void FailedSwingWarnsBeforeBreakAndKeepsTheOriginalTrend()
    {
        foreach (var side in new[] { 1, -1 })
        foreach (bool recovery in new[] { true, false })
        {
            var structure = new MarketStructure(new(Reversal: 2));
            int i = 0;
            TrendPoint Next(decimal value)
            {
                decimal price = 100 + side * (value - 100);
                return structure.Next(i++, new(i, price, price, price, price), 1, 1);
            }
            foreach (var price in new[] { 100, 104, 101, 111, 108, 105, 108, 112, 115, 112, 107, 110, 113 })
                Assert.IsFalse(Next(price).Event?.StartsWith("MSS") == true);
            var warning = Next(110);
            Assert.AreEqual(side > 0 ? "LH" : "HL", warning.Pivot?.Label);
            Assert.AreEqual(i - 2, warning.Pivot?.Index);
            Assert.AreEqual(side > 0 ? "MSS ↓" : "MSS ↑", warning.Pivot?.Warning);
            Assert.AreEqual(side > 0 ? "MSS ↓" : "MSS ↑", warning.Event);
            Assert.AreEqual(side, warning.Direction);
            Assert.IsNull(Next(109).Event);
            if (recovery)
            {
                Assert.IsNull(Next(114).Event);
                var bos = Next(116);
                Assert.AreEqual(side > 0 ? "BoS ↑" : "BoS ↓", bos.Event);
                Assert.AreEqual(8, bos.BrokenLevel?.Index);
                Assert.AreEqual(100m + side * 15, bos.BrokenLevel?.Price);
                Assert.AreEqual(side, Next(117).Direction);
            }
            else
            {
                var change = Next(104);
                Assert.AreEqual(side > 0 ? "CHoCH ↓" : "CHoCH ↑", change.Event);
                Assert.AreEqual(TrendState.Transition, change.State);
            }
        }
    }

    [TestMethod]
    public void PriceFilterIsOffByDefaultAndIndependentOfCross()
    {
        var options = new TrendOptions();
        Assert.AreEqual(0, options.ActiveProfile);
        var cross = options with { Method = TrendMethod.Cross };
        Assert.AreEqual(4, cross.ActiveProfile);
        var bars = Enumerable.Range(0, 250).Select(i => Bar(i, i < 245 ? 100 : 130)).ToArray();
        Assert.AreEqual(TrendState.Up, Trend.Evaluate(bars, options)[^1].State);
        Assert.AreEqual(0, Trend.Evaluate(bars, options with { PriceProfile = 4 })[^1].Direction);
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        store.SaveTrend(cross with { PriceProfile = 1, Profile = 3 });
        Assert.AreEqual(3, store.ReadTrend().ActiveProfile);
        Assert.AreEqual(1, (store.ReadTrend() with { Method = TrendMethod.Price }).ActiveProfile);
    }

    [TestMethod]
    public void ParametersAndLocalStorageAreOptInAndRoundTrip()
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsFalse(store.ReadKeepCandles());
        var options = new TrendOptions(TrendMethod.Structure, Period: 100, Percent: true, Reversal: 1.5m);
        store.SaveTrend(options);
        store.SaveKeepCandles(true);
        var reopened = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual(options, reopened.ReadTrend());
        Assert.IsTrue(reopened.ReadKeepCandles());
        Assert.IsFalse((options with { Fast = 80 }).Valid);
        Assert.IsFalse((options with { AdxEnd = 25 }).Valid);
    }
}
