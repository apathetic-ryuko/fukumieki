using Google.Protobuf.WellKnownTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using LastPrice = Tinkoff.InvestApi.V1.LastPrice;
using Quotation = Tinkoff.InvestApi.V1.Quotation;

namespace Fukumieki.Tests;

[TestClass]
public sealed class IntradayTests
{
    [TestMethod]
    public void ProfitTargetUsesRealizedProfitAloneAndIncludesEquality()
    {
        Assert.AreEqual(DailyProfitLevel.None,
            IntradayRisk.GetDailyProfitAlert(9_999.99m, 5_000m, 9_999.99m, 10_000, 60).Level);
        Assert.AreEqual(new DailyProfitAlert(DailyProfitLevel.Target, 60m),
            IntradayRisk.GetDailyProfitAlert(10_000m, null, 10_000m, 10_000, 60));
        Assert.AreEqual(DailyProfitLevel.None,
            IntradayRisk.GetDailyProfitAlert(null, -20_000m, 10_000m, 10_000, 60).Level);
    }

    [TestMethod]
    public void ProfitProtectionIncludesBothThresholdsAndReportsActualLoss()
    {
        static DailyProfitAlert Alert(decimal? open, decimal peak = 10_000m, int protection = 50) =>
            IntradayRisk.GetDailyProfitAlert(8_000m, open, peak, 10_000, protection);

        Assert.AreEqual(DailyProfitLevel.None, Alert(null).Level);
        Assert.AreEqual(DailyProfitLevel.None, Alert(-4_000m, 9_999.99m).Level);
        Assert.AreEqual(DailyProfitLevel.None, Alert(-2_999.99m).Level);
        Assert.AreEqual(new DailyProfitAlert(DailyProfitLevel.Protection, 50m), Alert(-3_000m));
        Assert.AreEqual(new DailyProfitAlert(DailyProfitLevel.Protection, 40m), Alert(4_000m, 20_000m, 60));
        Assert.AreEqual(new DailyProfitAlert(DailyProfitLevel.Protection, 63.25m), Alert(-650m, 20_000m, 60));
        Assert.AreEqual(new DailyProfitAlert(DailyProfitLevel.Protection, 100m), Alert(-8_000m, protection: 0));
        Assert.AreEqual(DailyProfitLevel.None, Alert(2_000m, protection: 100).Level);
        Assert.AreEqual(DailyProfitLevel.Protection, Alert(1_999m, protection: 100).Level);
        Assert.AreEqual(DailyProfitLevel.Protection,
            IntradayRisk.GetDailyProfitAlert(10_000m, -5_000m, 10_000m, 10_000, 50).Level);
    }

    [TestMethod]
    public void ProfitPeaksRetainOnlyPositiveRealizedHighsByAccountAndDay()
    {
        var peaks = new IntradayPeaks();
        var day = new DateOnly(2026, 12, 21);
        peaks.Observe("a", day, -100m);
        Assert.IsNull(peaks.Get("a", day));
        peaks.Observe("a", day, 10_000m);
        peaks.Observe("a", day, 20_000m);
        peaks.Observe("a", day, 8_000m);
        peaks.Observe("b", day, 900m);
        Assert.AreEqual(20_000m, peaks.Get("a", day));
        Assert.AreEqual(900m, peaks.Get("b", day));
        var tomorrow = day.AddDays(1);
        Assert.IsNull(peaks.Get("a", tomorrow));
        peaks.Observe("a", tomorrow, 100m);
        peaks.Observe("a", day, 50_000m);
        Assert.AreEqual(100m, peaks.Get("a", tomorrow));
        Assert.IsNull(peaks.Get("b", tomorrow));
    }

    [TestMethod]
    public void DailyLossWarningAndLimitUseBothResultsAndIncludeTheirThresholds()
    {
        static DailyLossLevel Level(decimal? daily, decimal? unrealized, int limit = 10_000) =>
            IntradayRisk.GetDailyLossLevel(daily, unrealized, limit, null, 25);

        Assert.AreEqual(DailyLossLevel.None, Level(-9_500m, 2_000.01m));
        Assert.AreEqual(DailyLossLevel.Warning, Level(-9_500m, 2_000m));
        Assert.AreEqual(DailyLossLevel.Warning, Level(-12_000m, 2_000.01m));
        Assert.AreEqual(DailyLossLevel.LimitReached, Level(-12_000m, 2_000m));
        Assert.AreEqual(DailyLossLevel.LimitReached, Level(2_000m, -12_000.01m));
        Assert.AreEqual(DailyLossLevel.None, Level(15_000m, -2_000m));
        Assert.AreEqual(DailyLossLevel.None, Level(null, -12_000m));
        Assert.AreEqual(DailyLossLevel.None, Level(-12_000m, null));
        Assert.AreEqual(DailyLossLevel.LimitReached, Level(-0.01m, 0m, 0));
        Assert.AreEqual(DailyLossLevel.None, Level(-2m, 2m, 0));
    }

    [TestMethod]
    public void FatalLossStrictlyExceedsConfiguredPercentageAndHasHighestPriority()
    {
        static DailyLossLevel Level(decimal? daily, decimal? unrealized, decimal? peak = 120_000m, int percent = 25) =>
            IntradayRisk.GetDailyLossLevel(daily, unrealized, 10_000, peak, percent);

        Assert.AreEqual(DailyLossLevel.LimitReached, Level(-35_000m, 5_000m));
        Assert.AreEqual(DailyLossLevel.Fatal, Level(-35_000.01m, 5_000m));
        Assert.AreEqual(DailyLossLevel.Fatal, Level(-8_000m, -2_000m, percent: 5));
        Assert.AreEqual(DailyLossLevel.LimitReached, Level(-35_000m, 5_000m, percent: 30));
        Assert.AreEqual(DailyLossLevel.LimitReached, Level(-35_000m, 5_000m, peak: 0m));
        Assert.AreEqual(DailyLossLevel.None, Level(null, -35_000m));
    }

    [TestMethod]
    public void DailyValuationPeakUsesTheHighestRublesSnapshotForEachAccount()
    {
        var peaks = new IntradayValuationPeaks();
        var day = new DateOnly(2026, 12, 16);
        peaks.Observe("first", day, new(100_000m, "₽"));
        peaks.Observe("first", day, new(120_000m, "RUB"));
        peaks.Observe("first", day, new(80_000m, "₽"));
        peaks.Observe("first", day, new(200_000m, "USD"));
        peaks.Observe("first", day, null);
        peaks.Observe("second", day, new(55_000m, "₽"));
        Assert.AreEqual(120_000m, peaks.Get("first", day));
        Assert.AreEqual(55_000m, peaks.Get("second", day));

        var tomorrow = day.AddDays(1);
        Assert.IsNull(peaks.Get("first", tomorrow));
        peaks.Observe("first", tomorrow, new(80_000m, "₽"));
        peaks.Observe("first", day, new(500_000m, "₽"));
        Assert.AreEqual(80_000m, peaks.Get("first", tomorrow));
        Assert.IsNull(peaks.Get("second", tomorrow));
    }

    [TestMethod]
    public void RoundsToRublesAndShortensOnlyFromOneHundredMillion()
    {
        static string Display(decimal amount) => IntradayFormat.Money(amount).Replace('\u00a0', ' ');
        Assert.AreEqual("0 ₽", Display(-0.49m));
        Assert.AreEqual("−1 ₽", Display(-0.5m));
        Assert.AreEqual("+111 111 ₽", Display(111110.5m));
        Assert.AreEqual("+1 153 000 ₽", Display(1153000m));
        Assert.AreEqual("−99 999 999 ₽", Display(-99999999.49m));
        Assert.AreEqual("+100,000М ₽", Display(99999999.5m));
        Assert.AreEqual("−100,000М ₽", Display(-100000000m));
        Assert.AreEqual("+115,346М ₽", Display(115345500m));
        Assert.AreEqual("+115,345М ₽", Display(115345499.99m));
    }

    [TestMethod]
    public async Task LiveQuoteChangesDisplayedPriceAndPercentButKeepsBrokerProfit()
    {
        var share = new PortfolioPosition("SBER", "Сбербанк", PortfolioAssetKind.Share, 100,
            new(300, "₽"), new(298.5m, "₽"), new(-150, "₽"));
        var time = new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero);
        var portfolio = new BrokerPortfolio(null, [share])
        {
            SinglePositionQuote = new(new(303m, "₽"), time)
        };

        var result = await IntradayEstimate.FromPortfolioAsync(portfolio, new DateOnly(2026, 12, 16), CancellationToken.None);
        Assert.AreEqual(-150m, result.Unrealized);
        Assert.IsNotNull(result.Position);
        Assert.AreEqual(new PortfolioAmount(303m, "₽"), result.Position.Last);
        Assert.AreEqual(time, result.Position.LastTradeTime);
        Assert.AreEqual(1m, result.Position.ChangePercent);
    }

    [TestMethod]
    public void ReadsNewestTimestampedQuoteForTheRequestedInstrument()
    {
        var time = new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero);
        LastPrice Price(string uid, string figi, long value, DateTimeOffset at) => new()
        {
            InstrumentUid = uid, Figi = figi, Price = new Quotation { Units = value },
            Time = Timestamp.FromDateTimeOffset(at)
        };

        var quote = TBankPortfolio.ReadIntradayQuote([
            Price("other", "other-figi", 900, time.AddSeconds(1)),
            Price("uid", "figi", 300, time.AddSeconds(-1)),
            Price("", "figi", 303, time),
            new LastPrice { InstrumentUid = "uid", Price = new Quotation { Units = 999 } }
        ], "uid", "figi", "₽");

        Assert.AreEqual(new PositionQuote(new PortfolioAmount(303m, "₽"), time), quote);
    }

    [TestMethod]
    public async Task SingleInstrumentIgnoresCashAndUsesDirectionForShorts()
    {
        var cash = new PortfolioPosition("RUB", "Рубль", PortfolioAssetKind.Currency, 5000, null, null, null);
        var share = new PortfolioPosition("SBER", "Сбербанк", PortfolioAssetKind.Share, 100,
            new(300, "₽"), new(298.5m, "₽"), new(-150, "₽"));
        var result = await Estimate(cash, share);
        Assert.AreEqual(-150m, result.Unrealized);
        Assert.IsNotNull(result.Position);
        Assert.AreEqual(new IntradayPosition("SBER", 100, share.Last, share.Average), result.Position);
        Assert.AreEqual(-0.5m, result.Position.ChangePercent);

        var shortPosition = share with { Amount = -100m, Result = new(150, "₽") };
        Assert.AreEqual(0.5m, (await Estimate(shortPosition)).Position?.ChangePercent);
        Assert.IsNull((await Estimate(share with { Average = new(0, "₽") })).Position?.ChangePercent);
        Assert.IsNull((await Estimate(share with { Last = new(300, "п.") })).Position?.ChangePercent);
        Assert.AreEqual(new IntradayEstimate(0, null), await Estimate(cash));
        Assert.AreEqual(new IntradayEstimate(0, null) { OpenPositionCount = 2 },
            await Estimate(share, shortPosition with { Ticker = "TEST" }));
        Assert.IsNull((await Estimate(share with { Result = null })).Unrealized);
    }

    [TestMethod]
    public async Task PricesKeepTheirUnitsAndPrecisionWhenAQuoteIsMissing()
    {
        var future = new PortfolioPosition("TEST", "Фьючерс", PortfolioAssetKind.Future, 3,
            new(1234.125m, "п."), null, null);
        var result = await Estimate(future);
        Assert.IsNotNull(result.Position);
        Assert.IsNull(result.Position.ChangePercent);
        Assert.AreEqual("—", IntradayFormat.Price(result.Position.Last));
        Assert.AreEqual("1 234,125 п.", IntradayFormat.Price(result.Position.Average).Replace('\u00a0', ' '));

        var quote = await Estimate(future with { Last = new(1235m, "п."), Average = null });
        Assert.IsNotNull(quote.Position);
        Assert.AreEqual("1 235,00 п.", IntradayFormat.Price(quote.Position.Last).Replace('\u00a0', ' '));
        Assert.AreEqual("—", IntradayFormat.Price(quote.Position.Average));
        Assert.AreEqual("0,05234\u00a0₽", IntradayFormat.Price(new PortfolioAmount(0.05234m, "₽")));
    }

    [TestMethod]
    public void HistoricalUsdRateUsesLatestCompletedCandleOnOrBeforeRequestedDay()
    {
        var day = new DateOnly(2026, 12, 20);
        Tinkoff.InvestApi.V1.HistoricCandle Candle(int offset, long rubles, bool complete = true) => new()
        {
            Time = Timestamp.FromDateTimeOffset(TradeCalendar.Midnight(day.AddDays(offset))),
            Close = new Quotation { Units = rubles },
            IsComplete = complete
        };

        var rate = TBankPortfolio.ReadHistoricalUsdRate(
            [Candle(1, 150), Candle(0, 100, false), Candle(-2, 90), Candle(-3, 80)], day);
        Assert.IsNotNull(rate);
        Assert.AreEqual(day.AddDays(-2), rate.Day);
        Assert.AreEqual(90m, rate.Rubles);
        Assert.IsNull(TBankPortfolio.ReadHistoricalUsdRate([Candle(1, 150), Candle(-8, 80)], day));
    }

    private static Task<IntradayEstimate> Estimate(params PortfolioPosition[] positions) =>
        IntradayEstimate.FromPortfolioAsync(new BrokerPortfolio(null, positions), new DateOnly(2026, 12, 16),
            CancellationToken.None);
}
