using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Tinkoff.InvestApi.V1;

namespace Fukumieki;

internal sealed partial class TBankPortfolio
{
    private const string NeoAssetClassCode = "SPBDMFUT";
    private const string NeoDailyFeeLabel = "Ежедневная комиссия за неоактив";
    private static readonly OperationType[] TradeOrderTypes =
        [OperationType.Buy, OperationType.BuyMargin, OperationType.BuyCard,
         OperationType.Sell, OperationType.SellMargin, OperationType.SellCard];
    private static readonly Dictionary<OperationType, string> CalendarCashLabels = new()
    {
        [OperationType.MarginFee] = "Маржинальное кредитование",
        [OperationType.Funding] = "Фандинг",
        [OperationType.Dividend] = "Дивиденды",
        [OperationType.Coupon] = "Купоны"
    };
    private static readonly OperationType[] CashFeeCandidates =
        [OperationType.BrokerFee, OperationType.ServiceFee, OperationType.OtherFee,
         OperationType.Overnight, OperationType.OverCom, OperationType.Other];
    private static readonly HashSet<OperationType> CalendarOperationTypes =
        [.. TradeOrderTypes, .. CashFeeCandidates, .. CalendarCashLabels.Keys];
    private static readonly SemaphoreSlim HistoryGate = new(1);
    private static readonly Dictionary<string, TradeHistory> TradeHistories = new(StringComparer.Ordinal);

    private readonly TBankTradeHistoryCache _tradeHistoryCache;

    internal static void ClearTradeHistory(TBankTradeHistoryCache cache)
    {
        HistoryGate.Wait();
        try
        {
            TradeHistories.Clear();
            cache.Clear();
        }
        finally
        {
            HistoryGate.Release();
        }
    }

    private sealed class TradeHistory
    {
        public TBankTradeHistoryCache.Snapshot? Snapshot { get; set; }
        public (DateOnly Day, OperationItem[] Rows, TradeMonth Trades)? Intraday { get; set; }
        public Dictionary<DateOnly, TradeMonth> Months { get; } = new();
        public Dictionary<string, (decimal RublesPerPoint, decimal? RublesPerNeoDollar)> Futures { get; } = new(StringComparer.Ordinal);
    }

    public Task<TradeMonth> GetTradeMonthAsync(
        PortfolioAccount account, DateOnly month, bool refresh, CancellationToken cancellation) =>
        LoadTradesAsync(account, month, refresh, intraday: false, cancellation);

    internal Task<TradeMonth> ReadIntradayTradesAsync(PortfolioAccount account, DateOnly day, CancellationToken cancellation) =>
        LoadTradesAsync(account, day, refresh: true, intraday: true, cancellation);

    public async Task<decimal> GetDailyProfitAsync(PortfolioAccount account, DateOnly day, CancellationToken cancellation)
    {
        var report = await ReadIntradayTradesAsync(account, day, cancellation).ConfigureAwait(false);
        return report.Days[day].Sum(trade => trade.NetRubles);
    }

    private async Task<TradeMonth> LoadTradesAsync(PortfolioAccount account, DateOnly start, bool refresh,
        bool intraday, CancellationToken cancellation)
    {
        await HistoryGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!TradeHistories.TryGetValue(account.Id, out var history))
            {
                TradeHistories.Add(account.Id, history = new TradeHistory());
            }

            if (!refresh && history.Months.TryGetValue(start, out var cached)) return cached;

            var now = _clock.GetUtcNow();
            var today = TradeCalendar.MoscowDate(now);
            var currentMonth = TradeCalendar.MonthStart(today);
            var accountStart = TradeCalendar.EarliestMonth(account);
            var snapshot = history.Snapshot;
            DateOnly? syncStart = null;
            if (snapshot is null || start > TradeCalendar.MoscowDate(snapshot.SavedThrough))
            {
                snapshot ??= _tradeHistoryCache.Read(account.Id);
                syncStart = accountStart;
                if (snapshot is { } saved && saved.FirstDay <= accountStart && saved.SavedThrough <= now)
                {
                    var overlap = TradeCalendar.MoscowDate(saved.SavedThrough).AddDays(-1);
                    syncStart = overlap > saved.FirstDay ? overlap : saved.FirstDay;
                }
                else
                {
                    snapshot = null;
                }

                var first = syncStart.Value;
                var additions = await FetchTradeOperationsAsync(account.Id, first, today.AddDays(1), now, cancellation)
                    .ConfigureAwait(false);
                OperationItem[] operations = snapshot is not null
                    ? [.. snapshot.Operations.Where(row => OperationDay(row) < first), .. additions]
                    : [.. additions];
                snapshot = new TBankTradeHistoryCache.Snapshot(snapshot?.FirstDay ?? first, now, operations);
                cancellation.ThrowIfCancellationRequested();
                SaveTradeHistory(account.Id, history, snapshot);
            }

            var end = intraday ? start.AddDays(1) : start.AddMonths(1);
            if (refresh && (syncStart is null || start < syncStart))
            {
                var replacement = await FetchTradeOperationsAsync(account.Id, start, end, now, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                // Compare only today's rows, including late corrections to fees on existing orders.
                if (intraday && history.Intraday is { } previous && previous.Day == start &&
                    previous.Rows.SequenceEqual(replacement))
                {
                    return previous.Trades;
                }
                var operations = snapshot.Operations.Where(row => OperationDay(row) < start || OperationDay(row) >= end);
                var lastSavedDay = TradeCalendar.MoscowDate(snapshot.SavedThrough);
                var savedThrough = (intraday ? start == today : start == currentMonth) && start <= lastSavedDay.AddDays(1)
                    ? now
                    : snapshot.SavedThrough;
                snapshot = snapshot with { SavedThrough = savedThrough, Operations = [.. operations, .. replacement] };
                cancellation.ThrowIfCancellationRequested();
                SaveTradeHistory(account.Id, history, snapshot);
            }

            var report = await BuildTradeMonthAsync(snapshot.Operations, history, start, end, intraday, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (intraday) history.Intraday = (start, snapshot.Operations.Where(row => OperationDay(row) == start).ToArray(), report);
            else history.Months[start] = report;
            return report;
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
        finally
        {
            HistoryGate.Release();
        }
    }

    private void SaveTradeHistory(string account, TradeHistory history, TBankTradeHistoryCache.Snapshot snapshot)
    {
        history.Snapshot = snapshot;
        // A revised commission can belong to a position from an earlier month.
        history.Months.Clear();
        history.Intraday = null;
        _tradeHistoryCache.Save(account, snapshot);
    }

    private async Task<List<OperationItem>> FetchTradeOperationsAsync(
        string account, DateOnly first, DateOnly end, DateTimeOffset now, CancellationToken cancellation)
    {
        var operations = new List<OperationItem>();
        for (var start = first; start < end;)
        {
            var next = start.AddYears(1);
            if (next > end) next = end;
            var from = TradeCalendar.Midnight(start).ToUniversalTime();
            var to = TradeCalendar.Midnight(next).ToUniversalTime().AddTicks(-1);
            if (to > now) to = now;
            if (from > to) break;

            var request = new GetOperationsByCursorRequest
            {
                AccountId = account,
                From = Timestamp.FromDateTimeOffset(from),
                To = Timestamp.FromDateTimeOffset(to),
                Limit = 1000
            };
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var page = await _operations.GetOperationsByCursorAsync(request,
                    deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
                // The broker's request filters can omit posted funding and Neo asset fees.
                operations.AddRange(page.Items.Where(row => row.State == OperationState.Executed &&
                    CalendarOperationTypes.Contains(row.Type) && OperationDay(row) >= start && OperationDay(row) < next));
                if (!page.HasNext) break;
                if (page.NextCursor.Length == 0 || !cursors.Add(page.NextCursor))
                {
                    throw new TradeCalendarException("Брокер вернул повторяющуюся страницу истории сделок.");
                }
                request.Cursor = page.NextCursor;
            }
            start = next;
        }

        return operations;
    }

    private async Task<TradeMonth> BuildTradeMonthAsync(OperationItem[] operations, TradeHistory history,
        DateOnly start, DateOnly end, bool tradesOnly, CancellationToken cancellation)
    {
        var knownOperations = new HashSet<(OperationType Type, string Key)>();
        var unique = operations.Where(item =>
            First(item.Id, item.Cursor) is not { } key || knownOperations.Add((item.Type, key))).ToArray();
        var ledgerRows = unique.Select(row => (Row: row, CashLabel: CalendarCashLabel(row))).ToArray();
        var fees = ledgerRows.Where(item => item.CashLabel is null &&
                item.Row.Type == OperationType.BrokerFee && item.Row.ParentOperationId.Length > 0)
            .ToLookup(item => item.Row.ParentOperationId, item => item.Row);
        var orders = unique.Where(row => TradeOrderTypes.Contains(row.Type)).ToArray();
        var byInstrument = orders.ToLookup(TradeInstrument);
        var executions = orders.SelectMany(row => Executions(row, fees[row.Id]))
            .Where(execution => TradeCalendar.MoscowDate(execution.Time) < end);
        var realized = new List<(int CycleId, ClosedTrade Result)>();
        var fills = new List<(TradeExecution Fill, decimal Net)>();
        foreach (var part in TradeCalendar.Realizations(executions))
        {
            cancellation.ThrowIfCancellationRequested();
            var closing = part.Closing;
            var day = TradeCalendar.MoscowDate(closing.Time);
            if (day < start) continue;

            var operation = byInstrument[closing.Instrument].Last(row => OperationKey(row) == closing.OperationId);
            var ticker = First(operation.Ticker, operation.Figi, operation.Name, closing.Instrument)!;
            var currency = closing.Price.Unit;
            var gross = part.Gross;
            var isNeo = operation.ClassCode.Equals(NeoAssetClassCode, StringComparison.OrdinalIgnoreCase);
            var isFuture = isNeo || operation.InstrumentKind == InstrumentType.Futures ||
                operation.InstrumentType.ToLowerInvariant() is "future" or "futures" || currency == "pt.";
            decimal? neoRate = null;
            if (isFuture)
            {
                if (operation.ClassCode.Length == 0)
                {
                    var instrument = await FindTradeInstrumentAsync(operation, closing.Instrument, cancellation).ConfigureAwait(false);
                    isNeo = string.Equals(instrument?.ClassCode, NeoAssetClassCode, StringComparison.OrdinalIgnoreCase);
                    ticker = First(operation.Ticker, instrument?.Ticker, ticker)!;
                }

                var (point, rublesPerNeoDollar) = await GetFutureConversionAsync(history, operation, closing, ticker, isNeo, cancellation)
                    .ConfigureAwait(false);
                gross *= point;
                neoRate = rublesPerNeoDollar;
            }
            else
            {
                gross *= await CalendarExchangeRates.RublesPerUnitAsync(this, currency, day, cancellation).ConfigureAwait(false);
            }

            var costs = 0m;
            foreach (var fee in part.Fees.GroupBy(fee => fee.Unit, StringComparer.OrdinalIgnoreCase))
            {
                var rate = fee.Key.Equals("usd", StringComparison.OrdinalIgnoreCase) && neoRate.HasValue
                    ? neoRate.Value
                    : await CalendarExchangeRates.RublesPerUnitAsync(this, fee.Key, day, cancellation).ConfigureAwait(false);
                costs += fee.Sum(value => value.Value) * rate;
            }
            if (tradesOnly && operation.TradesInfo?.Trades.Any(t => t.Num == closing.TradeId) == true)
                fills.Add((closing, gross - costs));
            realized.Add((part.CycleId, new ClosedTrade(day, ticker, gross - costs, costs)));
        }

        var deals = realized.GroupBy(row => (row.CycleId, row.Result.Day))
            .Select(group => group.First().Result with
            {
                NetRubles = group.Sum(row => row.Result.NetRubles),
                CommissionRubles = group.Sum(row => row.Result.CommissionRubles)
            });
        if (tradesOnly) return new TradeMonth(deals, []) { ClosedFills = fills };
        var cashOperations = new List<CalendarCashOperation>();
        var cashRows = ledgerRows.Where(item => item.CashLabel is not null)
            .Select(item => (item.Row, CashLabel: item.CashLabel!, Day: OperationDay(item.Row)))
            .Where(item => item.Day >= start && item.Day < end)
            .OrderBy(item => item.Row.Date);
        foreach (var (operation, label, day) in cashRows)
        {
            var payment = operation.Payment;
            var amount = RawMoney(payment);
            if (amount == 0 && label == NeoDailyFeeLabel && operation.Commission is { } fee)
            {
                payment = fee;
                amount = -Math.Abs(RawMoney(fee));
            }
            if (amount == 0) continue;

            cancellation.ThrowIfCancellationRequested();
            var currency = First(payment?.Currency, "rub")!;
            var rubles = amount * await CalendarExchangeRates.RublesPerUnitAsync(this, currency, day, cancellation).ConfigureAwait(false);
            var instrument = First(operation.Ticker, operation.Figi);
            cashOperations.Add(new CalendarCashOperation(day, instrument is null ? label : $"{label} · {instrument}", rubles));
        }

        return new TradeMonth(deals, cashOperations);
    }

    private static string? CalendarCashLabel(OperationItem operation)
    {
        if (CalendarCashLabels.TryGetValue(operation.Type, out var label)) return label;
        if (!CashFeeCandidates.Contains(operation.Type)) return null;

        var text = $"{operation.Name} {operation.Description}";
        if (text.Contains("фандинг", StringComparison.OrdinalIgnoreCase)) return CalendarCashLabels[OperationType.Funding];

        var hasNeoAsset = operation.ClassCode.Equals(NeoAssetClassCode, StringComparison.OrdinalIgnoreCase) ||
            text.Contains("неоактив", StringComparison.OrdinalIgnoreCase) ||
            operation.Ticker.Contains("NEO", StringComparison.OrdinalIgnoreCase);
        var hasDailyCharge = text.Contains("комисси", StringComparison.OrdinalIgnoreCase) &&
            (text.Contains("ежедневн", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("перенос", StringComparison.OrdinalIgnoreCase));
        var isNeoCarryFee = operation.Type is OperationType.OtherFee or OperationType.OverCom &&
            (RawMoney(operation.Payment) < 0 || RawMoney(operation.Commission) != 0);
        return hasNeoAsset && (hasDailyCharge || isNeoCarryFee) ? NeoDailyFeeLabel : null;
    }

    private async Task<Instrument?> FindTradeInstrumentAsync(OperationItem operation, string key, CancellationToken cancellation)
    {
        if (_instruments.TryGetValue(key, out var instrument)) return instrument;
        if (operation.InstrumentUid.Length == 0 && operation.Figi.Length == 0) return null;

        try
        {
            var response = await _instrumentService.GetInstrumentByAsync(new InstrumentRequest
            {
                Id = key, IdType = operation.InstrumentUid.Length > 0 ? InstrumentIdType.Uid : InstrumentIdType.Figi
            }, deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            if (response.Instrument is { } result) _instruments.TryAdd(key, result);
            return response.Instrument;
        }
        catch (RpcException error) when (!cancellation.IsCancellationRequested &&
                                        error.StatusCode is StatusCode.NotFound or StatusCode.InvalidArgument)
        {
            return null;
        }
    }

    private async Task<(decimal RublesPerPoint, decimal? RublesPerNeoDollar)> GetFutureConversionAsync(
        TradeHistory history, OperationItem operation, TradeExecution closing, string ticker, bool isNeo,
        CancellationToken cancellation)
    {
        if (history.Futures.TryGetValue(closing.Instrument, out var conversion)) return conversion;

        var id = First(operation.InstrumentUid, operation.Figi);
        if (id is not null)
        {
            try
            {
                var margin = await _instrumentService.GetFuturesMarginAsync(new GetFuturesMarginRequest { InstrumentId = id },
                    deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
                if (Number(margin.MinPriceIncrement) is > 0m and var increment &&
                    Number(margin.MinPriceIncrementAmount) is > 0m and var amount)
                {
                    var point = amount / increment;
                    decimal? neoRate = null;
                    if (isNeo)
                    {
                        var future = await _instrumentService.FutureByAsync(new InstrumentRequest
                        {
                            Id = id,
                            IdType = operation.InstrumentUid.Length > 0 ? InstrumentIdType.Uid : InstrumentIdType.Figi
                        }, deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
                        if (Number(future.Instrument?.BasicAssetSize) is not (> 0m and var size))
                        {
                            throw new TradeCalendarException($"Брокер не вернул размер базового актива для {ticker}.");
                        }
                        neoRate = point / size;
                    }
                    return history.Futures[closing.Instrument] = (point, neoRate);
                }
            }
            catch (RpcException error) when (!cancellation.IsCancellationRequested && !isNeo &&
                                            error.StatusCode is StatusCode.NotFound or StatusCode.InvalidArgument)
            {
                // Expired contracts can disappear from the instrument directory.
            }
        }

        if (!isNeo && closing.PaymentPointValue is > 0m and var paymentPoint) return (paymentPoint, null);
        throw new TradeCalendarException($"Не удалось определить рублёвую стоимость пункта для {ticker}.");
    }

    private static IEnumerable<TradeExecution> Executions(OperationItem order, IEnumerable<OperationItem> linkedFees)
    {
        var key = TradeInstrument(order);
        if (key.Length == 0) yield break;

        var side = order.Type is OperationType.Buy or OperationType.BuyMargin or OperationType.BuyCard ? 1 : -1;
        var fees = linkedFees.Select(fee => Fee(fee.Payment)).OfType<PortfolioAmount>().ToArray();
        if (fees.Length == 0 && Fee(order.Commission) is { } commission) fees = [commission];

        var trades = order.TradesInfo?.Trades.Where(trade => trade.Quantity > 0 && trade.Price is not null).ToArray() ?? [];
        if (trades.Length == 0 && (order.QuantityDone > 0 ? order.QuantityDone : order.Quantity) is > 0 and var quantity &&
            order.Price is { } price)
        {
            trades = [new OperationItemTrade { Num = order.Id, Date = order.Date, Quantity = quantity, Price = price }];
        }
        if (trades.Length == 0) yield break;

        var totalQuantity = trades.Sum(trade => (decimal)trade.Quantity);
        var points = trades.All(trade => trade.Price.Currency.Equals("pt.", StringComparison.OrdinalIgnoreCase))
            ? trades.Sum(trade => RawMoney(trade.Price) * trade.Quantity) : 0m;
        var payment = -side * RawMoney(order.Payment);
        decimal? paymentPoint = points > 0 && payment > 0 &&
            string.Equals(order.Payment?.Currency, "rub", StringComparison.OrdinalIgnoreCase) ? payment / points : null;
        var remainingFees = fees.ToArray();
        for (var index = 0; index < trades.Length; index++)
        {
            var trade = trades[index];
            var share = trade.Quantity / totalQuantity;
            var costs = index == trades.Length - 1 ? remainingFees :
                fees.Select(fee => fee with { Value = fee.Value * share }).ToArray();
            if (index < trades.Length - 1)
            {
                for (var i = 0; i < costs.Length; i++)
                {
                    remainingFees[i] = remainingFees[i] with { Value = remainingFees[i].Value - costs[i].Value };
                }
            }

            var operationId = OperationKey(order);
            yield return new TradeExecution(key, operationId, First(trade.Num, $"{operationId}:{index:D8}")!,
                (trade.Date ?? order.Date).ToDateTimeOffset(), side, trade.Quantity,
                new PortfolioAmount(RawMoney(trade.Price), First(trade.Price.Currency, order.Price?.Currency) ?? ""),
                costs, paymentPoint);
        }
    }

    private static PortfolioAmount? Fee(MoneyValue? value) => RawMoney(value) is not 0m and var cost
        ? new PortfolioAmount(Math.Abs(cost), First(value?.Currency) ?? "rub") : null;

    private static string TradeInstrument(OperationItem row) => First(row.InstrumentUid, row.Figi, row.PositionUid) ?? "";
    private static string OperationKey(OperationItem row) => First(row.Id, row.Cursor) ?? "";
    private static DateOnly OperationDay(OperationItem row) =>
        TradeCalendar.MoscowDate(row.Date?.ToDateTimeOffset() ?? DateTimeOffset.UnixEpoch);
    private static decimal RawMoney(MoneyValue? money) => money is null ? 0m : money.Units + money.Nano / 1_000_000_000m;
}
