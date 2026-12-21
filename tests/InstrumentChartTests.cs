using Google.Protobuf.WellKnownTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Tinkoff.InvestApi.V1;

namespace Fukumieki.Tests;

[TestClass]
public sealed class InstrumentChartTests
{
    [TestMethod]
    public void TrendStartsWithBitcoinAndRestoresTheExplicitChoice()
    {
        using var profile = new TemporaryProfile();
        var settings = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsNull(settings.ReadTrendInstrument());
        var btc = new ChartInstrument("btc", "BTC", "Bitcoin", "");
        var future = new ChartInstrument("future", "BTC", "Bitcoin", "SPBFUT");
        var other = new ChartInstrument("other", "BTC", "Other", "TEST");
        Assert.AreEqual("BTC — Bitcoin", btc.ToString());
        Assert.IsNull(ChartInstrument.Bitcoin([future, other with { ClassCode = "" }, btc with { Ticker = "BTCF" }]));
        Assert.AreEqual(btc, ChartInstrument.Bitcoin([future, other, btc]));
        settings.SaveTrendInstrument(btc);
        settings.SaveTrendInstrument(other);
        settings.SaveTrend(new());
        Assert.AreEqual(other, new LocalSettingsStore(profile.SettingsPath).ReadTrendInstrument());
    }

    [TestMethod]
    public void SearchPinsOnlyOneOpenPositionAfterCurrentWithoutDuplicates()
    {
        var current = new ChartInstrument("one", "AAA", "First", "");
        var open = new ChartInstrument("two", "BBB", "Second", "");
        var favorite = new ChartInstrument("three", "CCC", "Third", "");
        var position = new PortfolioPosition("BBB", "Second", PortfolioAssetKind.Share, -2, null, null, null)
            { ChartInstrument = open };
        var single = ChartInstrument.SinglePosition([position, position with { Amount = 0 },
            position with { Kind = PortfolioAssetKind.Currency }]);
        Assert.AreEqual(open, single);
        Assert.IsNull(ChartInstrument.SinglePosition([]));
        Assert.IsNull(ChartInstrument.SinglePosition([position, position with { ChartInstrument = null }]));
        CollectionAssert.AreEqual(new[] { current, open, favorite },
            ChartInstrument.SearchRows(current, single, [favorite, open, current]));
        CollectionAssert.AreEqual(new[] { current, favorite },
            ChartInstrument.SearchRows(current, current, [favorite]));
    }

    [TestMethod]
    public void PositionMarkerMatchesTheInstrumentAndUsesSignedVolume()
    {
        var first = new PortfolioPosition("TEST", "Test", PortfolioAssetKind.Share, 120, new(271.8m, "₽"), null, null)
            { ChartInstrument = new("uid", "TEST", "Test", "TQBR") };
        var shortPosition = first with { Amount = -35m, Average = new(270.5m, "₽") };

        Assert.AreEqual(new ChartPositionMarker(271.8m, false, "120"), ChartPositionMarker.Find("uid", [first]));
        Assert.AreEqual(new ChartPositionMarker(270.5m, true, "35"), ChartPositionMarker.Find("uid", [shortPosition]));
        Assert.IsNull(ChartPositionMarker.Find("other", [first]));
        Assert.IsNull(ChartPositionMarker.Find("uid", [first with { Amount = 0 }]));
        Assert.IsNull(ChartPositionMarker.Find("uid", [first with { Kind = PortfolioAssetKind.Future }]));
        Assert.IsNull(ChartPositionMarker.Find("uid", [first with { Kind = PortfolioAssetKind.Bond }]));
    }

    [TestMethod]
    public void LiveCandleRequestSubscribesToTheSelectedIntervalWithoutWaitingForClose()
    {
        var frames = new[]
        {
            SubscriptionInterval.OneMinute, SubscriptionInterval.FiveMinutes, SubscriptionInterval.FifteenMinutes,
            SubscriptionInterval.OneHour,
            SubscriptionInterval._4Hour, SubscriptionInterval.OneDay, SubscriptionInterval.Week
        };
        foreach (var timeframe in System.Enum.GetValues<ChartTimeframe>())
        {
            var request = TBankPortfolio.ChartStreamRequest("uid", timeframe);
            Assert.AreEqual(SubscriptionAction.Subscribe, request.SubscribeCandlesRequest.SubscriptionAction);
            Assert.IsFalse(request.SubscribeCandlesRequest.WaitingClose);
            var instrument = request.SubscribeCandlesRequest.Instruments.Single();
            Assert.AreEqual("uid", instrument.InstrumentId);
            Assert.AreEqual(frames[(int)timeframe], instrument.Interval);
        }
    }

    [TestMethod]
    public void SearchPrefersTqbrAmongMatchesWithoutReplacingAnExactTicker()
    {
        var matches = new ChartInstrument[]
        {
            new("other-venue", "TEST", "Test", "SPBFUT"),
            new("similar", "TEST2", "Test 2", "TQBR"),
            new("preferred", "TEST", "Test", "TQBR")
        };

        CollectionAssert.AreEqual(new[] { "preferred", "other-venue", "similar" },
            TBankPortfolio.RankChartInstruments(matches, "test").Select(row => row.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "other-venue", "similar" },
            TBankPortfolio.RankChartInstruments(matches[..2], "TEST").Select(row => row.Id).ToArray());
    }

    [TestMethod]
    public void CandleRequestsUseBrokerIntervalsAndSplitMinuteHistory()
    {
        var now = new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero);
        var cases = new (ChartTimeframe Frame, CandleInterval Interval)[]
        {
            (ChartTimeframe.Minute, CandleInterval._1Min), (ChartTimeframe.FiveMinutes, CandleInterval._5Min),
            (ChartTimeframe.FifteenMinutes, CandleInterval._15Min),
            (ChartTimeframe.Hour, CandleInterval.Hour), (ChartTimeframe.FourHours, CandleInterval._4Hour),
            (ChartTimeframe.Day, CandleInterval.Day), (ChartTimeframe.Week, CandleInterval.Week)
        };
        foreach (var (frame, interval) in cases)
        {
            var requests = TBankPortfolio.ChartCandleRequests("uid", frame, now).ToArray();
            Assert.IsTrue(requests.All(request => request.InstrumentId == "uid" && request.Interval == interval));
            Assert.AreEqual(now, requests[^1].To.ToDateTimeOffset());
            if (frame == ChartTimeframe.FifteenMinutes)
            {
                Assert.AreEqual(now.AddDays(-21), requests.Single().From.ToDateTimeOffset());
                Assert.AreEqual(900L, TrendHistory.Interval(frame));
                Assert.AreEqual(now.ToUnixTimeSeconds(), TrendHistory.Align(now.AddMinutes(14).ToUnixTimeSeconds(), frame));
            }
            if (frame == ChartTimeframe.Minute)
            {
                Assert.HasCount(4, requests);
                Assert.IsTrue(requests.All(request =>
                    request.To.ToDateTimeOffset() - request.From.ToDateTimeOffset() == TimeSpan.FromDays(1)));
                for (var index = 1; index < requests.Length; index++)
                    Assert.AreEqual(requests[index - 1].To, requests[index].From);
            }
        }
    }

    [TestMethod]
    public void CandlesAreOrderedAndLatestCopyAtBatchBoundaryWins()
    {
        static HistoricCandle Candle(long seconds, int close) => new()
        {
            Time = new Timestamp { Seconds = seconds },
            IsComplete = true,
            Open = new Quotation { Units = 10 },
            High = new Quotation { Units = 13 },
            Low = new Quotation { Units = 9 },
            Close = new Quotation { Units = close, Nano = 250_000_000 }
        };

        var candles = TBankPortfolio.ReadChartCandles([Candle(120, 10), Candle(60, 11), Candle(120, 12), new()]);
        CollectionAssert.AreEqual(new[]
        {
            new ChartCandle(60, 10, 13, 9, 11.25m),
            new ChartCandle(120, 10, 13, 9, 12.25m)
        }, candles);
    }
}
