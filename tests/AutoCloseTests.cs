using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fukumieki.Tests;

[TestClass]
public sealed class AutoCloseTests
{
    private static readonly DateOnly Day = new(2026, 12, 21);
    private static PortfolioPosition Position(string id, decimal units, decimal? result,
        PortfolioAssetKind kind = PortfolioAssetKind.Share) =>
        new(id, id, kind, units, null, null, result is null ? null : new(result.Value, "₽"))
        {
            ChartInstrument = new(id, id, id, "test")
        };

    [TestMethod]
    public async Task EvaluatesEachInstrumentAtTheInclusiveLimitWithoutNettingAndClosesBothDirections()
    {
        using var broker = new Broker();
        var session = broker.Start();
        broker.Portfolio = new(null, [
            Position("gain", 10, 100_000), Position("long", 30, -5_000),
            Position("short", -20, -5_001, PortfolioAssetKind.Future), Position("near", 10, -4_999.99m),
            Position("cash", 100, -10_000, PortfolioAssetKind.Currency), Position("flat", 0, -6_000),
            Position("missing", 10, null), Position("duplicate", 10, -6_000), Position("duplicate", 10, 0),
            Position("no-id", 10, -6_000) with { ChartInstrument = null }
        ]);
        var results = await broker.Poll(session);
        Assert.HasCount(2, results);
        CollectionAssert.AreEqual(new[] { "long", "short" }, broker.Progress);
        Assert.AreEqual(2, broker.Orders.Count);
        Assert.AreEqual(("long", TradeSide.Sell, 3L), (broker.Orders[0].InstrumentId, broker.Orders[0].Side, broker.Orders[0].Lots));
        Assert.AreEqual(("short", TradeSide.Buy, 2L), (broker.Orders[1].InstrumentId, broker.Orders[1].Side, broker.Orders[1].Lots));
        Assert.IsTrue(broker.Orders.All(o => o.AccountId == "selected" && o.Kind == TradeOrderKind.Market));
        Assert.IsEmpty(await broker.Poll(session));
        Assert.HasCount(2, broker.Orders);
    }

    [TestMethod]
    public async Task ZeroLimitOnlyTriggersOnNegativeProfitAndAFlatSnapshotRearmsTheInstrument()
    {
        using var broker = new Broker();
        var session = broker.Start(limit: 0);
        broker.Portfolio = new(null, [Position("flat-profit", 20, 0), Position("loss", 10, -0.01m)]);
        await broker.Poll(session);
        Assert.AreEqual("loss", broker.Orders.Single().InstrumentId);
        broker.Portfolio = new(null, []);
        await broker.Poll(session);
        broker.Portfolio = new(null, [Position("loss", 10, -1)]);
        await broker.Poll(session);
        Assert.HasCount(2, broker.Orders);
        Assert.AreNotEqual(broker.Orders[0].RequestId, broker.Orders[1].RequestId);
    }

    [TestMethod]
    public async Task RecoveryReversalAndChangedVolumeAtPreflightPreventSubmission()
    {
        using var broker = new Broker();
        var session = broker.Start();
        var stale = new BrokerPortfolio(null, [Position("a", 20, -5_001)]);
        foreach (var fresh in new[] { Position("a", 20, -4_999), Position("a", -20, -5_100),
                     Position("a", 10, -5_100), Position("b", 20, -5_100) })
        {
            broker.Portfolio = new(null, [fresh]);
            var report = await session.CheckAsync(stale, Day, broker.Closing, CancellationToken.None);
            Assert.IsInstanceOfType<MarketCloseException>(report.Single().Error);
        }
        Assert.IsEmpty(broker.Orders);
    }

    [TestMethod]
    public async Task RecoveryBelowLimitSkipsOrderAndNextLossCanShrinkToExactLimit()
    {
        using var broker = new Broker();
        var session = broker.Start();
        var initial = new BrokerPortfolio(null, [Position("a", 20, -5_500)]);
        broker.Portfolio = new(null, [Position("a", 20, -4_999)]);
        await session.CheckAsync(initial, Day, broker.Closing, CancellationToken.None);
        Assert.IsEmpty(broker.Orders);

        broker.Portfolio = new(null, [Position("a", 20, -5_000)]);
        await session.CheckAsync(initial, Day, broker.Closing, CancellationToken.None);
        Assert.AreEqual("a", broker.Orders.Single().InstrumentId);
    }

    [TestMethod]
    public async Task CancellingDuringVolumeCheckAbortsTheBatchEvenWhenBrokerIgnoresCancellation()
    {
        using var broker = new Broker();
        using var stop = new CancellationTokenSource();
        broker.Portfolio = new(null, [Position("a", 10, -5_000), Position("b", 10, -5_000)]);
        broker.OnRead = stop.Cancel;
        var session = broker.Start();
        await broker.Poll(session, stop.Token);
        Assert.IsEmpty(broker.Orders);
        Assert.HasCount(1, broker.Progress);
        Assert.IsNull(broker.Store.ReadPendingMarketClose("provider:selected", "a"));
    }

    [TestMethod]
    public async Task PartialFillAndLostResponseReconcileTheOriginalKeyEvenAfterPositionDisappears()
    {
        foreach (var loseResponse in new[] { false, true })
        {
            using var broker = new Broker { LoseResponse = loseResponse, Execution = new(OrderExecutionStatus.PartiallyFilled, 2, 1) };
            broker.Portfolio = new(null, [Position("a", 20, -5_100)]);
            var session = broker.Start();
            var first = (await broker.Poll(session)).Single();
            if (loseResponse) Assert.IsInstanceOfType<OrderSubmissionUncertainException>(first.Error);
            else Assert.AreEqual(OrderExecutionStatus.PartiallyFilled, first.Result?.Execution.Status);
            broker.Portfolio = new(null, []);
            broker.Execution = new(OrderExecutionStatus.Filled, 2, 2);
            var second = (await broker.Poll(session)).Single();
            Assert.AreEqual(OrderExecutionStatus.Filled, second.Result?.Execution.Status);
            Assert.AreEqual(broker.Orders.Single().RequestId, broker.CheckedId);
            Assert.IsNull(broker.Store.ReadPendingMarketClose("provider:selected", "a"));
        }
    }

    [TestMethod]
    public async Task RejectedOrderRequiresObservedRecoveryBeforeAnotherBreach()
    {
        using var broker = new Broker { Execution = new(OrderExecutionStatus.Rejected, 1, 0) };
        var session = broker.Start();
        foreach (var value in new decimal?[] { -5_000, -7_000, null, -5_000, -4_999 })
        {
            broker.Portfolio = new(null, [Position("a", 10, value)]);
            await broker.Poll(session);
            Assert.HasCount(1, broker.Orders);
        }
        broker.Portfolio = new(null, [Position("a", 10, -5_000)]);
        await broker.Poll(session);
        Assert.HasCount(2, broker.Orders);
    }

    [TestMethod]
    public async Task RejectionDoesNotRepeatOnEachPollAndUncertainRequestSurvivesReactivation()
    {
        using var broker = new Broker { Execution = new(OrderExecutionStatus.Rejected, 1, 0) };
        broker.Portfolio = new(null, [Position("a", 10, -5_000)]);
        var session = broker.Start();
        await broker.Poll(session);
        Assert.IsEmpty(await broker.Poll(session));
        Assert.HasCount(1, broker.Orders);
        broker.LoseResponse = true;
        await broker.Poll(broker.Start());
        broker.Execution = new(OrderExecutionStatus.Accepted, 1, 0);
        var reconciled = await broker.Poll(broker.Start());
        Assert.IsTrue(reconciled.Single().Result?.IsPreviousOrder);
        Assert.HasCount(2, broker.Orders);
        Assert.AreEqual(broker.Orders.Last().RequestId, broker.CheckedId);
    }

    private static PortfolioPosition Trade(string id, decimal units, decimal? profit, decimal entry = 1_000m) =>
        Position(id, units, profit) with
        {
            Average = new(entry, "₽"),
            Last = profit is { } pnl ? new(entry + pnl / units, "₽") : null
        };

    [TestMethod]
    public async Task TrailingAloneArmsAtExactTriggerAndFollowsEachPositionsOwnHigh()
    {
        using var broker = new Broker();
        var session = broker.Start(null, new(1, 50));
        broker.Portfolio = new(null, [Trade("long", 10, 100), Trade("short", -20, 200),
            Trade("below", 10, 99.99m), Trade("loss", 10, -9_000)]);
        Assert.IsEmpty(await broker.Poll(session));
        broker.Portfolio = new(null, [Trade("long", 10, 400), Trade("short", -20, 100.01m),
            Trade("below", 10, 25), Trade("loss", 10, -9_000)]);
        Assert.IsEmpty(await broker.Poll(session));
        broker.Portfolio = new(null, [Trade("long", 10, 200), Trade("short", -20, 100)]);
        var rows = await broker.Poll(session);
        Assert.HasCount(2, rows);
        Assert.IsTrue(rows.All(r => r.Reason == AutoCloseReason.Trailing));
        CollectionAssert.AreEqual(new[] { "long", "short" }, broker.Progress);
        Assert.AreEqual((TradeSide.Sell, 1L), (broker.Orders[0].Side, broker.Orders[0].Lots));
        Assert.AreEqual((TradeSide.Buy, 2L), (broker.Orders[1].Side, broker.Orders[1].Lots));
        Assert.IsEmpty(await broker.Poll(session));
        Assert.HasCount(2, broker.Orders);
    }

    [TestMethod]
    public async Task GapThroughBothStopsAndSeparateLossOnlySendOneOrderPerInstrument()
    {
        using var broker = new Broker();
        var session = broker.Start(5_000, new(1, 50));
        broker.Portfolio = new(null, [Trade("gap", 10, 120)]);
        await broker.Poll(session);
        broker.Portfolio = new(null, [Trade("gap", 10, -5_001), Trade("loss", -10, -5_000)]);
        var report = await broker.Poll(session);
        Assert.AreEqual(AutoCloseReason.Trailing, report[0].Reason);
        Assert.AreEqual(AutoCloseReason.Loss, report[1].Reason);
        await broker.Poll(session);
        CollectionAssert.AreEqual(new[] { "gap", "loss" }, broker.Orders.Select(o => o.InstrumentId).ToArray());
    }

    [TestMethod]
    public async Task TrailingRechecksRecoveryVolumeAndMissingDataBeforePosting()
    {
        using var broker = new Broker();
        var session = broker.Start(null, new(2, 60));
        broker.Portfolio = new(null, [Trade("a", 10, 200)]);
        await broker.Poll(session);
        var alert = new BrokerPortfolio(null, [Trade("a", 10, 120)]);
        foreach (var fresh in new[] { Trade("a", 10, 120.01m), Trade("a", 10, null), Trade("a", 20, 120) })
        {
            broker.Portfolio = new(null, [fresh]);
            var report = await session.CheckAsync(alert, Day, broker.Closing, default);
            Assert.IsInstanceOfType<MarketCloseException>(report.Single().Error);
        }
        Assert.IsEmpty(broker.Orders);
        broker.Portfolio = new(null, [Trade("a", 20, 50)]);
        Assert.IsEmpty(await broker.Poll(session));
    }

    [TestMethod]
    public async Task PartialExitScalesProtectionButReversalNewEntryAndFlatSnapshotForgetThePeak()
    {
        using var broker = new Broker();
        var session = broker.Start(null, new(1, 50));
        broker.Portfolio = new(null, [Trade("part", 40, 800), Trade("flip", 10, 300),
            Trade("flat", 10, 200), Trade("entry", 10, 200), Trade("add", 10, 200)]);
        await broker.Poll(session);
        broker.Portfolio = new(null, [Trade("part", 10, 200), Trade("flip", -10, 50),
            Trade("entry", 10, 50, 1_001), Trade("add", 20, 50)]);
        Assert.IsEmpty(await broker.Poll(session));
        broker.Portfolio = new(null, [Trade("part", 10, 100), Trade("flat", 10, 50)]);
        await broker.Poll(session);
        Assert.AreEqual(("part", 1L), (broker.Orders.Single().InstrumentId, broker.Orders.Single().Lots));
    }

    [TestMethod]
    public async Task FullProtectionWaitsForDeclineAndZeroProtectionWaitsForBreakEven()
    {
        foreach (var protection in new[] { 0, 100 })
        {
            using var broker = new Broker();
            var session = broker.Start(null, new(0, protection));
            foreach (var pnl in new decimal?[] { 0, -1, 10, 10, null, protection == 100 ? 10 : 0.01m })
            {
                broker.Portfolio = new(null, [Trade("a", 10, pnl)]);
                Assert.IsEmpty(await broker.Poll(session));
            }
            broker.Portfolio = new(null, [Trade("a", 10, protection == 100 ? 9.99m : 0m)]);
            await broker.Poll(session);
            Assert.HasCount(1, broker.Orders);
        }
    }

    [TestMethod]
    public async Task FutureUsesPointsAndSkipsMismatchedOrMissingBasis()
    {
        using var broker = new Broker();
        var session = broker.Start(null, new(1, 50));
        var future = TBankPortfolio.MapPosition(new Tinkoff.InvestApi.V1.PortfolioPosition
        {
            InstrumentType = "futures", InstrumentUid = "future", Quantity = new() { Units = 10 },
            AveragePositionPrice = new() { Currency = "rub", Units = 1_000 },
#pragma warning disable CS0612, CS0618
            AveragePositionPricePt = new() { Units = 50_000 },
#pragma warning restore CS0612, CS0618
            ExpectedYield = new() { Units = 100 }
        }, null, null);
        Assert.AreEqual("п.", future.Average?.Unit);
        foreach (var value in new[] { 100, 50 })
        {
            broker.Portfolio = new(null, [future with { Last = new(50_000 + value * 5, "п."), Result = null },
                Trade("currency", 10, value) with { Average = new(100, "USD") },
                Position("missing", 10, value), Trade("zero", 10, value, 0)]);
            await broker.Poll(session);
        }
        Assert.AreEqual("future", broker.Orders.Single().InstrumentId);
    }

    [TestMethod]
    public async Task UncertainTrailingOrderReconcilesOriginalKeyWithoutResubmission()
    {
        using var broker = new Broker { LoseResponse = true };
        var session = broker.Start(null, new(1, 50));
        broker.Portfolio = new(null, [Trade("a", 10, 100)]);
        await broker.Poll(session);
        broker.Portfolio = new(null, [Trade("a", 10, 50)]);
        Assert.IsInstanceOfType<OrderSubmissionUncertainException>((await broker.Poll(session)).Single().Error);
        broker.Execution = new(OrderExecutionStatus.Filled, 1, 1);
        var row = (await broker.Poll(session)).Single();
        Assert.AreEqual(AutoCloseReason.Trailing, row.Reason);
        Assert.AreEqual(OrderExecutionStatus.Filled, row.Result?.Execution.Status);
        Assert.AreEqual(broker.Orders.Single().RequestId, broker.CheckedId);
    }

    [TestMethod]
    public async Task BrokerQuotesDriveLongAndShortStopsWithoutDependingOnReportedProfit()
    {
        foreach (var direction in new[] { 1, -1 })
        {
            using var broker = new Broker();
            var session = broker.Start(null, new(1, 50));
            PortfolioPosition Map(string id, long price)
            {
                var source = new Tinkoff.InvestApi.V1.PortfolioPosition
                {
                    InstrumentUid = id, InstrumentType = id == "share" ? "share" : "futures",
                    ClassCode = id == "neo" ? "SPBDMFUT" : "",
                    Quantity = new() { Units = direction * 10 },
                    AveragePositionPrice = new() { Currency = "rub", Units = id == "share" ? 1000 : 50000 },
                    CurrentPrice = new() { Currency = "rub", Units = price },
                    ExpectedYield = new() { Units = -123 }
                };
#pragma warning disable CS0612, CS0618
                if (id != "share") source.AveragePositionPricePt = new() { Units = 1000 };
#pragma warning restore CS0612, CS0618
                return TBankPortfolio.MapPosition(source, null, new() { Units = price });
            }
            foreach (var move in new[] { 9, 4, 10, 40, 21, 20 })
            {
                var price = 1000 + direction * move;
                var rows = new[] { Map("share", price), Map("future", price), Map("neo", price) };
                CollectionAssert.AreEqual(new[] { "₽", "п.", "USD" }, rows.Select(p => p.Last!.Value.Unit).ToArray());
                broker.Portfolio = new(null, rows);
                await broker.Poll(session);
                Assert.HasCount(move == 20 ? 3 : 0, broker.Orders);
            }
            Assert.IsTrue(broker.Orders.All(o => o.Side == (direction > 0 ? TradeSide.Sell : TradeSide.Buy)));
        }
    }

    [TestMethod]
    public void AutoCloseToneUsesOnlyConfirmedNetResult()
    {
        Assert.AreEqual(MascotReportTone.Profit, PortfolioWindow.AutoCloseTone(0.01m));
        Assert.AreEqual(MascotReportTone.Loss, PortfolioWindow.AutoCloseTone(-0.01m));
        Assert.AreEqual(MascotReportTone.Neutral, PortfolioWindow.AutoCloseTone(0m));
        Assert.AreEqual(MascotReportTone.Neutral, PortfolioWindow.AutoCloseTone(null));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void BothStopReportsShowRealizedProfitOnlyAfterFullExecution(bool trailing)
    {
        var entry = new MarketCloseEntry("TEST", new(new(OrderExecutionStatus.Filled, 2, 2)),
            Reason: trailing ? AutoCloseReason.Trailing : AutoCloseReason.Loss);
        StringAssert.Contains(PortfolioWindow.AutoCloseRow(entry, 123.45m).Status, "+123,45");
        StringAssert.Contains(PortfolioWindow.AutoCloseRow(entry, -10m).Status, "-10,00");
        StringAssert.Contains(PortfolioWindow.AutoCloseRow(entry, null).Status, "недоступен");
        var partial = entry with { Result = new(new(OrderExecutionStatus.PartiallyFilled, 2, 1)) };
        Assert.IsFalse(PortfolioWindow.AutoCloseRow(partial, null).Status.Contains("P&L"));
        var prior = entry with { Result = new(new(OrderExecutionStatus.Filled, 2, 2), IsPreviousOrder: true) };
        Assert.IsFalse(PortfolioWindow.AutoCloseRow(prior, 10m).Status.Contains("P&L"));
    }

    private sealed class Broker : IPortfolioBroker, ITradingBroker
    {
        private readonly TemporaryProfile _profile = new();
        internal LocalSettingsStore Store { get; }
        internal Broker() => Store = new(_profile.SettingsPath);
        internal BrokerPortfolio Portfolio = new(null, []);
        internal List<TradingOrder> Orders { get; } = [];
        internal List<string> Progress { get; } = [];
        internal Action? OnRead;
        internal bool LoseResponse;
        internal Guid? CheckedId;
        internal OrderExecution? Execution;
        internal void Closing(string ticker, AutoCloseReason reason) => Progress.Add(ticker);
        internal AutoCloseSession Start(int? limit = 5_000, TrailingStopTracker? trailing = null) =>
            new(Store, new MarketCloseService(Store), this, this, "provider:selected", "selected", limit, trailing);
        internal Task<IReadOnlyList<MarketCloseEntry>> Poll(AutoCloseSession session, CancellationToken token = default) =>
            session.CheckAsync(Portfolio, Day, Closing, token);

        public Task<BrokerPortfolio> GetIntradayPortfolioAsync(string accountId, CancellationToken token)
        {
            Assert.AreEqual("selected", accountId);
            return Task.FromResult(Portfolio);
        }

        public Task<MarketClosePosition?> ReadMarketClosePositionAsync(string accountId, string id, CancellationToken token)
        {
            OnRead?.Invoke();
            var p = Portfolio.Positions.SingleOrDefault(p => p.ChartInstrument?.Id == id);
            return Task.FromResult<MarketClosePosition?>(p?.Amount is { } units ? new(units, 10, false, true) : null);
        }

        public Task<OrderExecution> SubmitOrderAsync(TradingOrder order, CancellationToken token)
        {
            Orders.Add(order);
            Assert.AreEqual(order.RequestId, Store.ReadPendingMarketClose("provider:selected", order.InstrumentId)?.RequestId);
            if (LoseResponse) throw new OrderSubmissionUncertainException(new TimeoutException());
            return Task.FromResult(Execution ?? new(OrderExecutionStatus.Filled, order.Lots, order.Lots));
        }

        public Task<OrderExecution?> ReadOrderAsync(string accountId, Guid id, CancellationToken token)
        {
            CheckedId = id;
            return Task.FromResult(Execution);
        }

        public Task<PortfolioAccount[]> GetAccountsAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<BrokerPortfolio> GetPortfolioAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<decimal> GetDailyProfitAsync(PortfolioAccount account, DateOnly day, CancellationToken token) => throw new NotSupportedException();
        public Task<TradeMonth> GetTradeMonthAsync(PortfolioAccount account, DateOnly month, bool refresh, CancellationToken token) => throw new NotSupportedException();
        public Task<UsdRate?> GetIndicativeUsdRateAsync(CancellationToken token) => throw new NotSupportedException();
        public void Dispose() => _profile.Dispose();
    }
}
