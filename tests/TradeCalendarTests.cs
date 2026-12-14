using Microsoft.VisualStudio.TestTools.UnitTesting;

// Removing a token also clears the process-wide trade history.
[assembly: DoNotParallelize]

namespace Fukumieki.Tests;

[TestClass]
public sealed class TradeCalendarTests
{
    [TestMethod]
    public void PartialClosingsUseOldestLotsAndKeepTheirOwnMoscowDates()
    {
        var firstClose = new DateTimeOffset(2026, 11, 30, 20, 59, 0, TimeSpan.Zero);
        var finalClose = firstClose.AddMinutes(2);
        var results = TradeCalendar.Realizations([
            Execution(firstClose.AddDays(-2), "buy-1", 1, 10, 100, 10),
            Execution(firstClose.AddDays(-1), "buy-2", 1, 10, 130, 10),
            Execution(firstClose, "sell-1", -1, 15, 150, 15),
            Execution(finalClose, "sell-2", -1, 5, 140, 5)
        ]).ToArray();

        Assert.HasCount(2, results);
        Assert.AreEqual(new DateOnly(2026, 11, 30), TradeCalendar.MoscowDate(results[0].Closing.Time));
        Assert.AreEqual(new DateOnly(2026, 12, 1), TradeCalendar.MoscowDate(results[1].Closing.Time));
        Assert.AreEqual(600m, results[0].Gross);
        Assert.AreEqual(30m, results[0].Fees.Sum(fee => fee.Value));
        Assert.AreEqual(50m, results[1].Gross);
        Assert.AreEqual(10m, results[1].Fees.Sum(fee => fee.Value));
    }

    [TestMethod]
    public void ReversalSplitsQuantityAndCommissionBetweenLongAndShort()
    {
        var start = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        var results = TradeCalendar.Realizations([
            Execution(start, "buy", 1, 4, 100, 2),
            Execution(start.AddDays(1), "reverse", -1, 8, 110, 8),
            Execution(start.AddDays(2), "cover", 1, 4, 105, 2)
        ]).ToArray();

        Assert.HasCount(2, results);
        Assert.AreEqual("reverse", results[0].Closing.OperationId);
        Assert.AreEqual(4m, results[0].Closing.Quantity);
        Assert.AreEqual(34m, results[0].Gross - results[0].Fees.Sum(fee => fee.Value));
        Assert.AreEqual("cover", results[1].Closing.OperationId);
        Assert.AreEqual(4m, results[1].Closing.Quantity);
        Assert.AreEqual(14m, results[1].Gross - results[1].Fees.Sum(fee => fee.Value));
    }

    [TestMethod]
    public void MonthTotalsIncludeCashOnlyDaysWithoutCountingCashAsTrades()
    {
        var mixed = new DateOnly(2026, 12, 11);
        var cashOnly = mixed.AddDays(1);
        var report = new TradeMonth(
            [new(mixed, "TEST", 100m, 4m)],
            [new(mixed, "Фандинг", -12m), new(cashOnly, "Купоны", 20m)]);

        Assert.AreEqual(88m, report.Totals[mixed]);
        Assert.AreEqual(20m, report.Totals[cashOnly]);
        Assert.AreEqual(108m, report.Totals.Values.Sum());
        Assert.HasCount(1, report.Days[mixed].ToArray());
        Assert.IsFalse(report.Days.Contains(cashOnly));
    }

    [TestMethod]
    public void CompactUsdRoundsHalfAwayFromZero()
    {
        Assert.AreEqual("+1$", TradeCalendar.Format(0.5m, "$", CalendarAmountStyle.Compact));
        Assert.AreEqual("−1$", TradeCalendar.Format(-0.5m, "$", CalendarAmountStyle.Compact));
        Assert.AreEqual("0$", TradeCalendar.Format(-0.49m, "$", CalendarAmountStyle.Compact));
    }

    private static TradeExecution Execution(DateTimeOffset time, string id, int side, decimal quantity, decimal price,
        decimal fee) => new("instrument", id, id, time, side, quantity, new PortfolioAmount(price, "rub"),
        [new PortfolioAmount(fee, "rub")], null);
}
