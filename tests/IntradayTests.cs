using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fukumieki.Tests;

[TestClass]
public sealed class IntradayTests
{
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
        Assert.AreEqual(new IntradayEstimate(0, null), await Estimate(share, shortPosition with { Ticker = "TEST" }));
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

    private static Task<IntradayEstimate> Estimate(params PortfolioPosition[] positions) =>
        IntradayEstimate.FromPortfolioAsync(new BrokerPortfolio(null, positions), new DateOnly(2026, 12, 16),
            CancellationToken.None);
}
