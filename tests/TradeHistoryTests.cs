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

    private static PortfolioAccount NewAccount() => new(Guid.NewGuid().ToString("N"), "Test account") { OpenedDay = Month };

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

    private static OperationItem Order(string id, DateOnly day, OperationType type, long quantity, long price) => new()
    {
        Id = id,
        Ticker = "TEST",
        Figi = "test-instrument",
        Date = Timestamp.FromDateTimeOffset(TradeCalendar.Midnight(day).AddHours(12)),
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
            return new AsyncUnaryCall<GetOperationsByCursorResponse>(Task.FromResult(response),
                Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
        }
    }
}
