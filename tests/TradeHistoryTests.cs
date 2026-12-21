using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Tinkoff.InvestApi.V1;

namespace Fukumieki.Tests;

[TestClass]
public sealed class TradeHistoryTests
{
    private static readonly DateOnly Month = new(2026, 12, 1);
    private static readonly DateOnly PostingDay = new(2026, 12, 11);
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task HistoryKeepsPostedNeoFeesAndFundingWhileIgnoringTransfers()
    {
        using var profile = new TemporaryProfile();
        var fake = new OperationsStub();
        fake.Operations.AddRange([
            Cash("fee", OperationType.OtherFee, -12, "Списание ежедневной комиссии за неоактив Neo Bitcoin"),
            Cash("funding", OperationType.Funding, -8),
            Cash("deposit", OperationType.Input, 1000),
            Cash("withdrawal", OperationType.Output, -500),
            Cash("cancelled", OperationType.Funding, -999, state: OperationState.Canceled)
        ]);
        using var broker = Connect(fake, new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache());
        var account = NewAccount();

        var report = await broker.GetTradeMonthAsync(account, Month, refresh: false, CancellationToken.None);
        var reopened = await broker.GetTradeMonthAsync(account, Month, refresh: false, CancellationToken.None);

        Assert.AreSame(report, reopened);
        Assert.HasCount(1, fake.Requests);
        Assert.IsEmpty(fake.Requests[0].OperationTypes);
        Assert.AreEqual(0, (int)fake.Requests[0].State);
        Assert.AreEqual(-20m, report.Totals[PostingDay]);
        var entries = report.CashOperations[PostingDay].ToArray();
        Assert.HasCount(2, entries);
        Assert.AreEqual(-12m, entries.Single(row => row.Label.Contains("Ежедневная комиссия", StringComparison.Ordinal)).NetRubles);
        Assert.AreEqual(-8m, entries.Single(row => row.Label.Contains("Фандинг", StringComparison.Ordinal)).NetRubles);
        Assert.IsFalse(report.Days.Contains(PostingDay));
    }

    [TestMethod]
    public async Task RestartOverlapsOneMoscowDayAndRefreshReplacesSelectedMonth()
    {
        using var profile = new TemporaryProfile();
        var account = NewAccount();
        var settings = new LocalSettingsStore(profile.SettingsPath);
        var opening = Order("open", new DateOnly(2026, 12, 9), OperationType.Buy, 10, 100);
        settings.CreateTradeHistoryCache().Save(account.Id, new TBankTradeHistoryCache.Snapshot(Month,
            new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero),
            [opening, Cash("funding", OperationType.Funding, -30)]));

        var fake = new OperationsStub();
        var closing = Order("close", PostingDay, OperationType.Sell, 5, 130);
        // A single order filled in two executions should appear as one closing row on this day.
        closing.TradesInfo = new OperationItemTrades();
        closing.TradesInfo.Trades.AddRange([
            new OperationItemTrade { Num = "fill-1", Date = closing.Date, Price = closing.Price, Quantity = 3 },
            new OperationItemTrade { Num = "fill-2", Date = closing.Date, Price = closing.Price, Quantity = 2 }
        ]);
        fake.Operations.AddRange([opening, closing, Cash("funding", OperationType.Funding, -8)]);
        using var broker = Connect(fake, settings.CreateTradeHistoryCache());

        var report = await broker.GetTradeMonthAsync(account, Month, refresh: false, CancellationToken.None);

        Assert.HasCount(1, fake.Requests);
        Assert.AreEqual(TradeCalendar.Midnight(PostingDay).ToUniversalTime(), fake.Requests[0].From.ToDateTimeOffset());
        Assert.HasCount(1, report.Days[PostingDay].ToArray());
        Assert.AreEqual(150m, report.Days[PostingDay].Single().NetRubles);
        Assert.AreEqual(142m, report.Totals[PostingDay]);

        fake.Operations[2] = Cash("funding", OperationType.Funding, -12);
        var refreshed = await broker.GetTradeMonthAsync(account, Month, refresh: true, CancellationToken.None);

        Assert.HasCount(2, fake.Requests);
        Assert.AreEqual(TradeCalendar.Midnight(Month).ToUniversalTime(), fake.Requests[1].From.ToDateTimeOffset());
        Assert.AreEqual(138m, refreshed.Totals[PostingDay]);
        Assert.AreEqual(Now, settings.CreateTradeHistoryCache().Read(account.Id)?.SavedThrough);
    }

    [TestMethod]
    public async Task PartialExitOnOpeningDayUpdatesOneTradeAndRemainderBelongsToNextDay()
    {
        using var profile = new TemporaryProfile();
        var fake = new OperationsStub();
        using var broker = Connect(fake, new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache());
        var account = NewAccount();
        var buy = Order("open", PostingDay, OperationType.Buy, 100, 100);
        buy.Commission = new MoneyValue { Currency = "rub", Units = 10 };
        var first = Order("first", PostingDay, OperationType.Sell, 40, 105, minute: 1);
        first.Commission = new MoneyValue { Currency = "rub", Units = 2 };
        fake.Operations.AddRange([buy, first]);

        var initial = await broker.GetTradeMonthAsync(account, Month, false, CancellationToken.None);
        Assert.AreEqual(new ClosedTrade(PostingDay, "TEST", 194m, 6m), initial.Days[PostingDay].Single());

        var second = Order("second", PostingDay, OperationType.Sell, 30, 99, minute: 2);
        second.Commission = new MoneyValue { Currency = "rub", Units = 1 };
        var tomorrow = PostingDay.AddDays(1);
        fake.Operations.AddRange([second, Order("final", tomorrow, OperationType.Sell, 30, 110)]);
        var refreshed = await broker.GetTradeMonthAsync(account, Month, true, CancellationToken.None);
        Assert.AreEqual(new ClosedTrade(PostingDay, "TEST", 160m, 10m), refreshed.Days[PostingDay].Single());
        Assert.AreEqual(new ClosedTrade(tomorrow, "TEST", 297m, 3m), refreshed.Days[tomorrow].Single());
        Assert.AreEqual(457m, refreshed.Totals.Values.Sum());
        Assert.AreSame(refreshed, await broker.GetTradeMonthAsync(account, Month, false, CancellationToken.None));
    }

    [TestMethod]
    public async Task FiveSalesOfCarriedPositionCountOnceUntilMoscowMidnight()
    {
        using var profile = new TemporaryProfile();
        var fake = new OperationsStub();
        using var broker = Connect(fake, new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache());
        var account = NewAccount(Month.AddDays(-2));
        fake.Operations.Add(Order("open", Month.AddDays(-2), OperationType.Buy, 100, 100));
        for (var i = 0; i < 5; i++)
        {
            fake.Operations.Add(Order($"sell-{i}", Month.AddDays(-1), OperationType.Sell, 10, 101 + i,
                hour: 23, minute: 55 + i));
        }
        fake.Operations.Add(Order("after-midnight", Month, OperationType.Sell, 20, 98, hour: 0));

        var november = await broker.GetTradeMonthAsync(account, Month.AddMonths(-1), false, CancellationToken.None);
        var december = await broker.GetTradeMonthAsync(account, Month, false, CancellationToken.None);
        Assert.AreEqual(150m, november.Days[Month.AddDays(-1)].Single().NetRubles);
        Assert.AreEqual(-40m, december.Days[Month].Single().NetRubles);
    }

    [TestMethod]
    public async Task IntradayReentryAndReversalEachStartANewCycleForSameTicker()
    {
        using var profile = new TemporaryProfile();
        var fake = new OperationsStub();
        using var broker = Connect(fake, new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache());
        fake.Operations.AddRange([
            Order("open", PostingDay, OperationType.Buy, 10, 100),
            Order("trim", PostingDay, OperationType.Sell, 5, 110, minute: 1),
            Order("add", PostingDay, OperationType.Buy, 5, 120, minute: 2),
            Order("exit", PostingDay, OperationType.Sell, 10, 115, minute: 3),
            Order("reenter", PostingDay, OperationType.Buy, 4, 100, minute: 4),
            Order("reverse", PostingDay, OperationType.Sell, 8, 90, minute: 5),
            Order("cover", PostingDay, OperationType.Buy, 4, 85, minute: 6)
        ]);

        var report = await broker.GetTradeMonthAsync(NewAccount(), Month, false, CancellationToken.None);
        var trades = report.Days[PostingDay].ToArray();
        Assert.HasCount(3, trades);
        Assert.AreEqual(100m, trades[0].NetRubles);
        Assert.AreEqual(-40m, trades[1].NetRubles);
        Assert.AreEqual(20m, trades[2].NetRubles);
        Assert.AreEqual(80m, report.Totals[PostingDay]);
    }

    [TestMethod]
    public async Task SwitchingAccountsDuringLoadDiscardsLateClosings()
    {
        using var profile = new TemporaryProfile();
        using var cancellation = new CancellationTokenSource();
        var late = new TaskCompletionSource<GetOperationsByCursorResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new OperationsStub { PendingResponse = late.Task };
        var cache = new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache();
        using var broker = Connect(fake, cache);
        var first = NewAccount();
        var second = NewAccount();
        var previous = broker.GetTradeMonthAsync(first, Month, false, cancellation.Token);
        cancellation.Cancel();
        fake.PendingResponse = null;
        var current = broker.GetTradeMonthAsync(second, Month, false, CancellationToken.None);
        late.SetResult(new GetOperationsByCursorResponse
        {
            Items =
            {
                Order("buy", PostingDay, OperationType.Buy, 10, 100),
                Order("sell", PostingDay, OperationType.Sell, 5, 110, minute: 1)
            }
        });

        await Assert.ThrowsAsync<OperationCanceledException>(() => previous);
        Assert.IsEmpty((await current).Totals);
        Assert.IsNull(cache.Read(first.Id));
        Assert.AreEqual(second.Id, fake.Requests.Last().AccountId);
    }

    [TestMethod]
    public async Task IntradayPollsTodayAndCountsOnlyClosedVolumeWithAvailableFees()
    {
        using var profile = new TemporaryProfile();
        var fake = new OperationsStub();
        using var broker = Connect(fake, new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache());
        var account = NewAccount();
        var today = TradeCalendar.MoscowDate(Now);
        var buy = Order("buy", today.AddDays(-1), OperationType.Buy, 100, 300);
        buy.Commission = new MoneyValue { Currency = "rub", Units = -10 };
        var sell = Order("sell", today, OperationType.Sell, 40, 305);
        sell.Date = Timestamp.FromDateTimeOffset(TradeCalendar.Midnight(today).AddSeconds(1));
        sell.Commission = new MoneyValue { Currency = "rub", Units = 2 };
        var dividend = Cash("dividend", OperationType.Dividend, 1500);
        dividend.Date = sell.Date;
        fake.Operations.AddRange([buy, sell, dividend]);

        // 40 × 5 minus the apportioned entry fee (4) and the provisional exit fee (2).
        Assert.AreEqual(194m, await broker.GetDailyProfitAsync(account, today, CancellationToken.None));
        var month = await broker.GetTradeMonthAsync(account, Month, false, CancellationToken.None);
        Assert.AreEqual(1694m, month.Totals[today]);
        Assert.AreEqual(194m, await broker.GetDailyProfitAsync(account, today, CancellationToken.None));
        Assert.AreSame(month, await broker.GetTradeMonthAsync(account, Month, false, CancellationToken.None));
        Assert.HasCount(2, fake.Requests);
        Assert.AreEqual(TradeCalendar.Midnight(today).ToUniversalTime(), fake.Requests[1].From.ToDateTimeOffset());
        Assert.IsTrue(fake.Requests.All(request => request.AccountId == account.Id));

        var fee = Cash("fee", OperationType.BrokerFee, -3);
        fee.ParentOperationId = sell.Id;
        fee.Date = sell.Date;
        fake.Operations.Add(fee);
        Assert.AreEqual(193m, await broker.GetDailyProfitAsync(account, today, CancellationToken.None));
        Assert.AreEqual(1693m, (await broker.GetTradeMonthAsync(account, Month, false, CancellationToken.None)).Totals[today]);

        var reverse = Order("reverse", today, OperationType.Sell, 80, 310);
        reverse.Commission = new MoneyValue { Currency = "rub", Units = 8 };
        fake.Operations.Add(reverse);
        Assert.AreEqual(193m + 600m - 6m - 6m, await broker.GetDailyProfitAsync(account, today, CancellationToken.None));
        fake.Operations.Clear();
        fake.Operations.Add(buy);
        Assert.AreEqual(0m, await broker.GetDailyProfitAsync(NewAccount(), today, CancellationToken.None));
    }

    [TestMethod]
    public async Task CloseProfitMatchesAllFillsOfOnlyTheRequestedOrderNetOfBothCommissions()
    {
        using var profile = new TemporaryProfile();
        var fake = new OperationsStub();
        var account = NewAccount();
        var day = TradeCalendar.MoscowDate(Now);
        var opening = Order("open", day, OperationType.Buy, 10, 100, 9);
        opening.Commission = new() { Currency = "rub", Units = 10 };
        var close = Order("final", day, OperationType.Sell, 6, 110, 11);
        close.Commission = new() { Currency = "rub", Units = 2 };
        close.TradesInfo = new OperationItemTrades();
        close.TradesInfo.Trades.AddRange(new[] {
            new OperationItemTrade { Num = "1", Date = close.Date, Price = close.Price, Quantity = 2 },
            new OperationItemTrade { Num = "2", Date = close.Date, Price = close.Price, Quantity = 4 }
        });
        fake.Operations.AddRange([opening, Order("prior", day, OperationType.Sell, 4, 150, 10), close]);
        using var broker = Connect(fake, new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache());
        var report = await broker.ReadIntradayTradesAsync(account, day, default);
        var request = new PendingMarketClose(account.Id, "test-instrument", Guid.NewGuid(), 6);
        Assert.AreEqual(52m, report.CloseProfit(request, ["1", "2"]));
        Assert.IsNull(report.CloseProfit(request, ["2"]));
        Assert.IsNull(report.CloseProfit(request, ["1", "1"]));
        Assert.IsNull(report.CloseProfit(request with { StartingUnits = -6 }, ["1", "2"]));
        Assert.IsNull(report.CloseProfit(request with { InstrumentId = "other" }, ["1", "2"]));
    }

    [TestMethod]
    public async Task FilledDerivativeOrderUsesPointValueAndNeoCommissionConversion()
    {
        foreach (var neo in new[] { false, true })
        {
            using var profile = new TemporaryProfile();
            var fake = new OperationsStub();
            var account = NewAccount();
            var day = TradeCalendar.MoscowDate(Now);
            var open = Order("open", day, OperationType.Sell, 2, 120, 9);
            var close = Order("close", day, OperationType.Buy, 2, 110, 11);
            foreach (var order in new[] { open, close })
            {
                order.ClassCode = neo ? "SPBDMFUT" : "SPBFUT";
                order.InstrumentType = "futures";
                order.Price.Currency = "pt.";
                order.Commission = new() { Currency = neo ? "usd" : "rub", Units = 1 };
                order.TradesInfo = new OperationItemTrades();
                order.TradesInfo.Trades.Add(new OperationItemTrade
                    { Num = order.Id + "-fill", Date = order.Date, Quantity = 2, Price = order.Price });
                fake.Operations.Add(order);
            }
            var request = new PendingMarketClose(account.Id, "test-instrument", Guid.NewGuid(), -2);
            using var broker = new TBankPortfolio("unused-test-token",
                new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache(), new FixedClock(), fake,
                new MarginStub(), new OrderStateStub(request.RequestId));
            // 20 points at 200 RUB per point. For Neo, 200 / 2 = 100 RUB per USD.
            Assert.AreEqual(neo ? 3800m : 3998m, await broker.GetCloseProfitAsync(account, request, day, default));
        }
    }

    [TestMethod]
    public async Task IntradayPollRecoversNeoPositionProfitOnTheSameAccountAfterMissingCurrency()
    {
        using var profile = new TemporaryProfile();
        var clock = new FixedClock();
        var instruments = new DelayedCurrencyStub();
        using var broker = new TBankPortfolio("unused-test-token",
            new LocalSettingsStore(profile.SettingsPath).CreateTradeHistoryCache(), clock,
            new NeoPortfolioStub(), instruments);

        async Task<decimal?> Poll()
        {
            var portfolio = await broker.GetIntradayPortfolioAsync("same-account", default);
            return (await IntradayEstimate.FromPortfolioAsync(portfolio, PostingDay, default)).Unrealized;
        }

        Assert.IsNull(await Poll());
        Assert.IsNull(await Poll());
        Assert.AreEqual(1, instruments.Calls);
        clock.Current = clock.Current.AddSeconds(15);
        Assert.AreEqual(-150m, await Poll());
        Assert.AreEqual(-150m, await Poll());
        Assert.AreEqual(2, instruments.Calls);
    }

    private sealed class DelayedCurrencyStub : InstrumentsService.InstrumentsServiceClient
    {
        internal int Calls { get; private set; }

        public override AsyncUnaryCall<InstrumentResponse> GetInstrumentByAsync(InstrumentRequest request,
            Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Reply(new InstrumentResponse { Instrument = new() { Currency = Calls == 1 ? "" : "rub" } });
        }
    }

    private sealed class NeoPortfolioStub : OperationsService.OperationsServiceClient
    {
        public override AsyncUnaryCall<PortfolioResponse> GetPortfolioAsync(PortfolioRequest request,
            Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual("same-account", request.AccountId);
            return Reply(new PortfolioResponse
            {
                Positions =
                {
                    new Tinkoff.InvestApi.V1.PortfolioPosition
                    {
                        InstrumentUid = "neo", ClassCode = "SPBDMFUT", Quantity = new() { Units = 100 },
                        ExpectedYield = new() { Units = -150 }, CurrentPrice = new() { Currency = "pt.", Units = 300 }
                    },
                    // Keep the multi-position poll independent of the separate live-quote endpoint.
                    new Tinkoff.InvestApi.V1.PortfolioPosition
                    {
                        InstrumentUid = "share", InstrumentType = "share", Quantity = new() { Units = 1 },
                        ExpectedYield = new(), CurrentPrice = new() { Currency = "rub", Units = 100 }
                    }
                }
            });
        }
    }

    [TestMethod]
    public async Task UsdConversionUsesBrokerRateAndRecoversWhenItBecomesAvailable()
    {
        var position = new PortfolioPosition("USD", "USD instrument", PortfolioAssetKind.Share, 1, null, null, new(-10, "USD"));
        var portfolio = new BrokerPortfolio(null, [position]);
        var broker = new FxBroker();
        Assert.IsNull((await IntradayEstimate.FromPortfolioAsync(portfolio, PostingDay, default, broker)).Unrealized);
        broker.Quote = new UsdRate(90m, PostingDay, TradeCalendar.Midnight(PostingDay));
        Assert.AreEqual(-900m, (await IntradayEstimate.FromPortfolioAsync(portfolio, PostingDay, default, broker)).Unrealized);
        Assert.AreEqual(90m, (await CalendarExchangeRates.GetCurrentUsdAsync(broker, default)).Rubles);
        var unsupported = portfolio with { Positions = [position with { Result = new(-10, "EUR") }] };
        Assert.IsNull((await IntradayEstimate.FromPortfolioAsync(unsupported, PostingDay, default, broker)).Unrealized);
        Assert.AreEqual(2, broker.HistoricalRequests);
        broker.Quote = null;
        await Assert.ThrowsExactlyAsync<TradeCalendarException>(
            () => CalendarExchangeRates.GetCurrentUsdAsync(broker, default));
    }

    private sealed class FxBroker : IPortfolioBroker
    {
        internal UsdRate? Quote { get; set; }
        internal int HistoricalRequests { get; private set; }

        public Task<UsdRate?> GetUsdRateForDayAsync(DateOnly day, CancellationToken cancellation)
        {
            Assert.AreEqual(PostingDay, day);
            HistoricalRequests++;
            return Task.FromResult(Quote);
        }

        public Task<UsdRate?> GetIndicativeUsdRateAsync(CancellationToken cancellation) => Task.FromResult(Quote);
        public Task<PortfolioAccount[]> GetAccountsAsync(CancellationToken cancellation) => throw new NotSupportedException();
        public Task<BrokerPortfolio> GetPortfolioAsync(string accountId, CancellationToken cancellation) => throw new NotSupportedException();
        public Task<decimal> GetDailyProfitAsync(PortfolioAccount account, DateOnly day, CancellationToken cancellation) => throw new NotSupportedException();
        public Task<TradeMonth> GetTradeMonthAsync(PortfolioAccount account, DateOnly month, bool refresh,
            CancellationToken cancellation) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static AsyncUnaryCall<T> Reply<T>(T result) => new(Task.FromResult(result),
        Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });

    private sealed class MarginStub : InstrumentsService.InstrumentsServiceClient
    {
        public override AsyncUnaryCall<GetFuturesMarginResponse> GetFuturesMarginAsync(GetFuturesMarginRequest request,
            Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default) =>
            Reply(new GetFuturesMarginResponse
                { MinPriceIncrement = new() { Units = 1 }, MinPriceIncrementAmount = new() { Units = 200 } });

        public override AsyncUnaryCall<FutureResponse> FutureByAsync(InstrumentRequest request,
            Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default) =>
            Reply(new FutureResponse { Instrument = new() { BasicAssetSize = new() { Units = 2 } } });
    }

    private sealed class OrderStateStub(Guid requestId) : OrdersService.OrdersServiceClient
    {
        public override AsyncUnaryCall<OrderState> GetOrderStateAsync(GetOrderStateRequest request,
            Metadata? headers = null, DateTime? deadline = null, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual(requestId.ToString(), request.OrderId);
            Assert.AreEqual(OrderIdType.Request, request.OrderIdType);
            return Reply(new OrderState
            {
                Figi = "test-instrument", LotsRequested = 2, LotsExecuted = 2,
                ExecutionReportStatus = OrderExecutionReportStatus.ExecutionReportStatusFill,
                Stages = { new OrderStage { TradeId = "close-fill", Quantity = 2 } }
            });
        }
    }

    private static PortfolioAccount NewAccount(DateOnly? openedDay = null) =>
        new(Guid.NewGuid().ToString("N"), "Test account") { OpenedDay = openedDay ?? Month };

    private static TBankPortfolio Connect(OperationsStub fake, TBankTradeHistoryCache cache) =>
        new("unused-test-token", cache, new FixedClock(), fake);

    private static OperationItem Cash(string id, OperationType type, long payment, string description = "",
        OperationState state = OperationState.Executed) => new()
    {
        Id = id,
        Date = Timestamp.FromDateTimeOffset(TradeCalendar.Midnight(PostingDay).AddMinutes(150)),
        Type = type,
        State = state,
        Description = description,
        Payment = new MoneyValue { Currency = "rub", Units = payment }
    };

    private static OperationItem Order(string id, DateOnly day, OperationType type, long quantity, long price,
        int hour = 12, int minute = 0) => new()
    {
        Id = id,
        Ticker = "TEST",
        Figi = "test-instrument",
        Date = Timestamp.FromDateTimeOffset(TradeCalendar.Midnight(day).AddHours(hour).AddMinutes(minute)),
        Type = type,
        State = OperationState.Executed,
        QuantityDone = quantity,
        Price = new MoneyValue { Currency = "rub", Units = price }
    };

    private sealed class FixedClock : TimeProvider
    {
        internal DateTimeOffset Current { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class OperationsStub : OperationsService.OperationsServiceClient
    {
        public List<OperationItem> Operations { get; } = [];
        public List<GetOperationsByCursorRequest> Requests { get; } = [];
        public Task<GetOperationsByCursorResponse>? PendingResponse { get; set; }

        public override AsyncUnaryCall<GetOperationsByCursorResponse> GetOperationsByCursorAsync(
            GetOperationsByCursorRequest request, Metadata? headers = null, DateTime? deadline = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.Clone());
            var from = request.From.ToDateTimeOffset();
            var to = request.To.ToDateTimeOffset();
            var response = new GetOperationsByCursorResponse();
            response.Items.AddRange(Operations.Where(item => item.Date.ToDateTimeOffset() >= from &&
                item.Date.ToDateTimeOffset() <= to));
            return new AsyncUnaryCall<GetOperationsByCursorResponse>(PendingResponse ?? Task.FromResult(response),
                Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
        }
    }
}
