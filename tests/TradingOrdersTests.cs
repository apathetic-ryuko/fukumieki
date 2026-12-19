using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fukumieki.Tests;

[TestClass]
public sealed class TradingOrdersTests
{
    [TestMethod]
    [DataRow(70, false)]
    [DataRow(-70, true)]
    public async Task MarketCloseSendsTheOppositeSideInWholeLots(int units, bool buy)
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        var service = new MarketCloseService(store);
        var broker = new TestTradingBroker { Position = new(units, 10, false, true) };

        var result = await service.CloseAsync(broker, "provider:account", "account", "instrument", units, CancellationToken.None);

        var order = broker.Submitted.Single();
        Assert.AreEqual("account", order.AccountId);
        Assert.AreEqual("instrument", order.InstrumentId);
        Assert.AreEqual(buy ? TradeSide.Buy : TradeSide.Sell, order.Side);
        Assert.AreEqual(TradeOrderKind.Market, order.Kind);
        Assert.AreEqual(7, order.Lots);
        Assert.AreEqual(OrderExecutionStatus.Filled, result.Execution.Status);
        Assert.IsFalse(result.IsPreviousOrder);
        Assert.AreEqual(order.RequestId, store.ReadPendingMarketClose("provider:account", "instrument")?.RequestId);
    }

    [TestMethod]
    [DataRow(20, 10, false, true, 10)]
    [DataRow(-10, 10, false, true, 10)]
    [DataRow(7, 10, false, true, 7)]
    [DataRow(10, 10, true, true, 10)]
    [DataRow(10, 10, false, false, 10)]
    public async Task InvalidOrChangedPositionDoesNotSendAnOrder(int units, int lot, bool blocked, bool available, int expected)
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        var service = new MarketCloseService(store);
        var broker = new TestTradingBroker { Position = new(units, lot, blocked, available) };

        await Assert.ThrowsExactlyAsync<MarketCloseException>(() =>
            service.CloseAsync(broker, "provider:account", "account", "instrument", expected, CancellationToken.None));

        Assert.IsEmpty(broker.Submitted);
        Assert.IsNull(store.ReadPendingMarketClose("provider:account", "instrument"));
    }

    [TestMethod]
    public async Task UnknownSubmissionStaysReservedAfterRestartAndRechecksTheSameRequest()
    {
        using var profile = new TemporaryProfile();
        var first = new MarketCloseService(new LocalSettingsStore(profile.SettingsPath));
        var broker = new TestTradingBroker
        {
            Position = new(20, 10, false, true),
            SubmitError = new OrderSubmissionUncertainException(new TimeoutException())
        };
        await Assert.ThrowsExactlyAsync<OrderSubmissionUncertainException>(() =>
            first.CloseAsync(broker, "provider:account", "account", "instrument", 20, CancellationToken.None));
        var original = broker.Submitted.Single();

        var stored = new LocalSettingsStore(profile.SettingsPath);
        var restarted = new MarketCloseService(stored);
        await Assert.ThrowsExactlyAsync<MarketCloseException>(() =>
            restarted.CloseAsync(broker, "provider:account", "account", "instrument", 20, CancellationToken.None));
        Assert.AreEqual(original.RequestId, broker.LastStatusRequest);
        Assert.HasCount(1, broker.Submitted);

        broker.PreviousExecution = new(OrderExecutionStatus.Cancelled, 2, 1);
        broker.Position = new(10, 10, false, true);
        var execution = await restarted.CloseAsync(broker, "provider:account", "account", "instrument", 10, CancellationToken.None);
        Assert.AreEqual(1, execution.Execution.ExecutedLots);
        Assert.IsTrue(execution.IsPreviousOrder);
        Assert.IsNull(stored.ReadPendingMarketClose("provider:account", "instrument"));
        Assert.HasCount(1, broker.Submitted);
    }

    [TestMethod]
    public async Task DefinitePermissionDenialReleasesTheReservation()
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        var service = new MarketCloseService(store);
        var broker = new TestTradingBroker
        {
            Position = new(10, 10, false, true),
            SubmitError = new BrokerRequestException(BrokerFailure.Forbidden, new InvalidOperationException())
        };

        var error = await Assert.ThrowsExactlyAsync<BrokerRequestException>(() =>
            service.CloseAsync(broker, "provider:account", "account", "instrument", 10, CancellationToken.None));

        Assert.AreEqual(BrokerFailure.Forbidden, error.Failure);
        Assert.IsNull(store.ReadPendingMarketClose("provider:account", "instrument"));
    }

    [TestMethod]
    public void ReplacingAnInterruptedPreflightPreventsItsRequestFromBeingSent()
    {
        using var profile = new TemporaryProfile();
        var first = new LocalSettingsStore(profile.SettingsPath);
        var second = new LocalSettingsStore(profile.SettingsPath);
        var old = new PendingMarketClose("provider:account", "instrument", Guid.NewGuid(), 10);
        var current = old with { RequestId = Guid.NewGuid() };

        Assert.IsTrue(first.TryReserveMarketClose(old));
        Assert.IsTrue(second.TryReserveMarketClose(current));
        Assert.IsFalse(first.TryBeginMarketCloseSubmission(old));
        first.ClearPendingMarketClose(old);
        Assert.IsTrue(second.TryBeginMarketCloseSubmission(current));
        Assert.IsFalse(first.TryReserveMarketClose(old));
    }

    [TestMethod]
    public async Task CloseAllOnlyUsesTheConfirmedAccountAndContinuesAfterAnInstrumentFails()
    {
        using var profile = new TemporaryProfile();
        var service = new MarketCloseService(new LocalSettingsStore(profile.SettingsPath));
        var broker = new TestTradingBroker
        {
            ReadPosition = id => id switch
            {
                "long" => new(30, 10, false, true),
                "blocked" => new(2, 1, true, true),
                "short" => new(-4, 1, false, true),
                _ => throw new AssertFailedException($"Unexpected instrument {id}")
            }
        };
        var positions = new[]
        {
            Position("long", 30), Position("blocked", 2), Position("short", -4),
            Position("cash", 100, PortfolioAssetKind.Currency), Position("flat", 0)
        };

        var result = await service.CloseAllAsync(broker, "provider:selected", "selected", positions, CancellationToken.None);

        Assert.HasCount(3, result);
        Assert.IsInstanceOfType<MarketCloseException>(result[1].Error);
        CollectionAssert.AreEqual(new[] { "long", "short" }, broker.Submitted.Select(order => order.InstrumentId).ToArray());
        Assert.IsTrue(broker.Submitted.All(order => order.AccountId == "selected"));
        Assert.AreEqual(TradeSide.Sell, broker.Submitted[0].Side);
        Assert.AreEqual(3L, broker.Submitted[0].Lots);
        Assert.AreEqual(TradeSide.Buy, broker.Submitted[1].Side);
        Assert.AreEqual(4L, broker.Submitted[1].Lots);
    }

    [TestMethod]
    public async Task CloseAllStopsSendingWhenTheAccountContextIsCancelled()
    {
        using var profile = new TemporaryProfile();
        using var request = new CancellationTokenSource();
        var service = new MarketCloseService(new LocalSettingsStore(profile.SettingsPath));
        var broker = new TestTradingBroker
        {
            Position = new(10, 10, false, true),
            OnSubmit = request.Cancel
        };

        var result = await service.CloseAllAsync(broker, "provider:selected", "selected",
            [Position("first", 10), Position("second", 10)], request.Token);

        Assert.HasCount(1, broker.Submitted);
        Assert.AreEqual(OrderExecutionStatus.Filled, result[0].Result?.Execution.Status);
        Assert.IsInstanceOfType<OperationCanceledException>(result[1].Error);
    }

    private static PortfolioPosition Position(string id, decimal amount, PortfolioAssetKind kind = PortfolioAssetKind.Share) =>
        new(id, id, kind, amount, null, null, null) { ChartInstrument = new(id, id, id, "test") };

    private sealed class TestTradingBroker : ITradingBroker
    {
        public MarketClosePosition? Position { get; set; }
        public OrderExecution? PreviousExecution { get; set; }
        public Guid? LastStatusRequest { get; private set; }
        public Exception? SubmitError { get; init; }
        public Func<string, MarketClosePosition?>? ReadPosition { get; init; }
        public Action? OnSubmit { get; init; }
        public List<TradingOrder> Submitted { get; } = [];

        public Task<MarketClosePosition?> ReadMarketClosePositionAsync(string accountId, string instrumentId, CancellationToken cancellation) =>
            Task.FromResult(ReadPosition is null ? Position : ReadPosition(instrumentId));

        public Task<OrderExecution> SubmitOrderAsync(TradingOrder order, CancellationToken cancellation)
        {
            Submitted.Add(order);
            OnSubmit?.Invoke();
            return SubmitError is not null
                ? Task.FromException<OrderExecution>(SubmitError)
                : Task.FromResult(new OrderExecution(OrderExecutionStatus.Filled, order.Lots, order.Lots));
        }

        public Task<OrderExecution?> ReadOrderAsync(string accountId, Guid requestId, CancellationToken cancellation)
        {
            LastStatusRequest = requestId;
            return Task.FromResult(PreviousExecution);
        }
    }
}
