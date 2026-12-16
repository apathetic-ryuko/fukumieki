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
        public override DateTimeOffset GetUtcNow() => Now;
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
