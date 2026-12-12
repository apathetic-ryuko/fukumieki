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
    private static readonly OperationType[] TradeOperationTypes =
        [OperationType.Buy, OperationType.BuyMargin, OperationType.BuyCard,
         OperationType.Sell, OperationType.SellMargin, OperationType.SellCard, OperationType.BrokerFee];
    private static readonly SemaphoreSlim HistoryGate = new(1);
    private static readonly Dictionary<string, TradeHistory> TradeHistories = new(StringComparer.Ordinal);

    private sealed class TradeHistory
    {
        public DateOnly? LastMonth { get; set; }
        public OperationItem[] Operations { get; set; } = [];
        public Dictionary<DateOnly, TradeMonth> Months { get; } = new();
        public Dictionary<string, (decimal RublesPerPoint, decimal? RublesPerNeoDollar)> Futures { get; } = new(StringComparer.Ordinal);
    }

    public async Task<TradeMonth> GetTradeMonthAsync(
        PortfolioAccount account, DateOnly month, bool refresh, CancellationToken cancellation)
    {
        await HistoryGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!TradeHistories.TryGetValue(account.Id, out var history))
            {
                TradeHistories.Add(account.Id, history = new TradeHistory());
            }

            if (!refresh && history.Months.TryGetValue(month, out var cached)) return cached;

            var now = DateTimeOffset.UtcNow;
            var end = month.AddMonths(1);
            // Older accounts may be missing OpenedDate in the broker's response.
            var start = history.LastMonth?.AddMonths(1) ?? TradeCalendar.MonthStart(account.OpenedDay ?? new DateOnly(2000, 1, 1));
            if (start < end)
            {
                var additions = await FetchTradeOperationsAsync(account.Id, start, end, now, cancellation).ConfigureAwait(false);
                history.Operations = [.. history.Operations, .. additions];
                history.LastMonth = month;
            }

            var operations = history.Operations;
            if (refresh && start >= end)
            {
                var replacement = await FetchTradeOperationsAsync(account.Id, month, end, now, cancellation).ConfigureAwait(false);
                operations = [.. operations.Where(row => OperationDay(row) < month || OperationDay(row) >= end), .. replacement];
            }

            var report = await BuildTradeMonthAsync(operations, history, month, end, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (refresh)
            {
                history.Operations = operations;
                // A revised commission can belong to a position from an earlier month.
                history.Months.Clear();
            }
            history.Months[month] = report;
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
                State = OperationState.Executed,
                Limit = 1000,
                WithoutOvernights = true
            };
            request.OperationTypes.AddRange(TradeOperationTypes);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var page = await _client.Operations.GetOperationsByCursorAsync(request,
                    deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
                operations.AddRange(page.Items.Where(row => OperationDay(row) >= start && OperationDay(row) < next));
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
        DateOnly start, DateOnly end, CancellationToken cancellation)
    {
        var unique = operations.DistinctBy(item => item.Id.Length > 0 ? item.Id : item.Cursor).ToArray();
        var fees = unique.Where(row => row.Type == OperationType.BrokerFee && row.ParentOperationId.Length > 0)
            .ToLookup(row => row.ParentOperationId);
        var orders = unique.Where(row => row.Type != OperationType.BrokerFee && OperationDay(row) < end).ToArray();
        var byInstrument = orders.ToLookup(TradeInstrument);
        var deals = new List<ClosedTrade>();
        foreach (var cycle in TradeCalendar.ClosedCycles(orders.SelectMany(row => Executions(row, fees[row.Id]))))
        {
            cancellation.ThrowIfCancellationRequested();
            var closing = cycle[^1];
            var day = TradeCalendar.MoscowDate(closing.Time);
            if (day < start || day >= end) continue;

            var operation = byInstrument[closing.Instrument].Last(row => row.Id == closing.OperationId);
            var ticker = First(operation.Ticker, operation.Figi, operation.Name, closing.Instrument)!;
            var currency = closing.Price.Unit;
            if (cycle.Any(row => !string.Equals(row.Price.Unit, currency, StringComparison.OrdinalIgnoreCase)))
            {
                throw new TradeCalendarException($"Валюта цены изменилась внутри позиции {ticker}.");
            }

            var gross = -cycle.Sum(row => row.Side * row.Quantity * row.Price.Value);
            var isNeo = operation.ClassCode.Equals("SPBDMFUT", StringComparison.OrdinalIgnoreCase);
            var isFuture = isNeo || operation.InstrumentKind == InstrumentType.Futures ||
                operation.InstrumentType.ToLowerInvariant() is "future" or "futures" || currency == "pt.";
            decimal? neoRate = null;
            if (isFuture)
            {
                if (operation.ClassCode.Length == 0)
                {
                    var instrument = await FindTradeInstrumentAsync(operation, closing.Instrument, cancellation).ConfigureAwait(false);
                    isNeo = string.Equals(instrument?.ClassCode, "SPBDMFUT", StringComparison.OrdinalIgnoreCase);
                    ticker = First(operation.Ticker, instrument?.Ticker, ticker)!;
                }

                var (point, rublesPerNeoDollar) = await GetFutureConversionAsync(history, operation, closing, ticker, isNeo, cancellation)
                    .ConfigureAwait(false);
                gross *= point;
                neoRate = rublesPerNeoDollar;
            }
            else
            {
                gross *= await CalendarExchangeRates.RublesPerUnitAsync(currency, day, cancellation).ConfigureAwait(false);
            }

            var costs = 0m;
            foreach (var fee in cycle.SelectMany(row => row.Fees).GroupBy(fee => fee.Unit, StringComparer.OrdinalIgnoreCase))
            {
                var rate = fee.Key.Equals("usd", StringComparison.OrdinalIgnoreCase) && neoRate.HasValue
                    ? neoRate.Value
                    : await CalendarExchangeRates.RublesPerUnitAsync(fee.Key, day, cancellation).ConfigureAwait(false);
                costs += fee.Sum(value => value.Value) * rate;
            }
            deals.Add(new ClosedTrade(day, ticker, gross - costs, costs));
        }

        return new TradeMonth(deals);
    }

    private async Task<Instrument?> FindTradeInstrumentAsync(OperationItem operation, string key, CancellationToken cancellation)
    {
        if (_instruments.TryGetValue(key, out var instrument)) return instrument;
        if (operation.InstrumentUid.Length == 0 && operation.Figi.Length == 0) return null;

        try
        {
            var response = await _client.Instruments.GetInstrumentByAsync(new InstrumentRequest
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
                var margin = await _client.Instruments.GetFuturesMarginAsync(new GetFuturesMarginRequest { InstrumentId = id },
                    deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
                if (Number(margin.MinPriceIncrement) is > 0m and var increment &&
                    Number(margin.MinPriceIncrementAmount) is > 0m and var amount)
                {
                    var point = amount / increment;
                    decimal? neoRate = null;
                    if (isNeo)
                    {
                        var future = await _client.Instruments.FutureByAsync(new InstrumentRequest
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

            yield return new TradeExecution(key, order.Id, First(trade.Num, $"{order.Id}:{index:D8}")!,
                (trade.Date ?? order.Date).ToDateTimeOffset(), side, trade.Quantity,
                new PortfolioAmount(RawMoney(trade.Price), First(trade.Price.Currency, order.Price?.Currency) ?? ""),
                costs, paymentPoint);
        }
    }

    private static PortfolioAmount? Fee(MoneyValue? value) => RawMoney(value) is not 0m and var cost
        ? new PortfolioAmount(Math.Abs(cost), First(value?.Currency) ?? "rub") : null;

    private static string TradeInstrument(OperationItem row) => First(row.InstrumentUid, row.Figi, row.PositionUid) ?? "";
    private static DateOnly OperationDay(OperationItem row) =>
        TradeCalendar.MoscowDate(row.Date?.ToDateTimeOffset() ?? DateTimeOffset.UnixEpoch);
    private static decimal RawMoney(MoneyValue? money) => money is null ? 0m : money.Units + money.Nano / 1_000_000_000m;
}
