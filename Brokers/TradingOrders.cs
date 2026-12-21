using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Fukumieki;

// Order submission is opt-in. Portfolio and chart readers have no write operations.
internal interface ITradingBroker
{
    Task<MarketClosePosition?> ReadMarketClosePositionAsync(string accountId, string instrumentId, CancellationToken cancellation);
    Task<OrderExecution> SubmitOrderAsync(TradingOrder order, CancellationToken cancellation);
    Task<OrderExecution?> ReadOrderAsync(string accountId, Guid requestId, CancellationToken cancellation);
}

internal enum TradeSide { Buy, Sell }
internal enum TradeOrderKind { Market }
internal enum OrderExecutionStatus { Unknown, Accepted, PartiallyFilled, Filled, Cancelled, Rejected }

internal sealed record TradingOrder(string AccountId, string InstrumentId, Guid RequestId, TradeSide Side,
    TradeOrderKind Kind, long Lots);

internal sealed record OrderExecution(OrderExecutionStatus Status, long RequestedLots, long ExecutedLots)
{
    public bool IsTerminal => Status is OrderExecutionStatus.Filled or OrderExecutionStatus.Cancelled or OrderExecutionStatus.Rejected;
}

internal sealed record MarketCloseResult(OrderExecution Execution, bool IsPreviousOrder = false);

internal sealed record MarketCloseEntry(string Ticker, MarketCloseResult? Result = null, Exception? Error = null,
    AutoCloseReason? Reason = null, PendingMarketClose? Request = null);

internal interface ICloseProfitReader
{
    Task<decimal?> GetCloseProfitAsync(PortfolioAccount account, PendingMarketClose request,
        DateOnly day, CancellationToken cancellation);
}

internal sealed record MarketClosePosition(decimal Units, int LotSize, bool Blocked, bool MarketAvailable);

internal sealed record PendingMarketClose(string AccountKey, string InstrumentId, Guid RequestId, decimal StartingUnits,
    bool SubmissionStarted = false);

internal sealed class MarketCloseException(string message) : Exception(message);

internal sealed class OrderSubmissionUncertainException(Exception inner) :
    Exception("The broker did not confirm the submission result.", inner);

internal sealed class MarketCloseService(LocalSettingsStore settings)
{
    internal async Task<MarketCloseResult> CloseAsync(ITradingBroker broker, string accountKey, string accountId,
        string instrumentId, decimal expectedUnits, CancellationToken cancellation,
        Action<PendingMarketClose?>? trackRequest = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var pending = settings.ReadPendingMarketClose(accountKey, instrumentId);
        if (pending is { SubmissionStarted: true })
        {
            trackRequest?.Invoke(pending);
            var execution = await broker.ReadOrderAsync(accountId, pending.RequestId, cancellation);
            if (execution is null)
                throw new MarketCloseException("Статус предыдущей заявки неизвестен. Проверьте заявки у брокера.");
            if (!execution.IsTerminal) return new(execution, IsPreviousOrder: true);

            if (execution.ExecutedLots > 0 || execution.Status == OrderExecutionStatus.Filled)
            {
                var updated = await broker.ReadMarketClosePositionAsync(accountId, instrumentId, cancellation);
                if (updated?.Units == pending.StartingUnits)
                    return new(execution, IsPreviousOrder: true);
            }
            settings.ClearPendingMarketClose(pending);
            // A click that reconciles a previous order never sends a second one.
            return new(execution, IsPreviousOrder: true);
        }

        cancellation.ThrowIfCancellationRequested();
        pending = new PendingMarketClose(accountKey, instrumentId, Guid.NewGuid(), expectedUnits);
        if (!settings.TryReserveMarketClose(pending))
            throw new MarketCloseException("По этой позиции уже проверяется или отправляется заявка.");

        var keepReservation = false;
        try
        {
            var position = await broker.ReadMarketClosePositionAsync(accountId, instrumentId, cancellation);
            var order = PlanOrder(position, accountId, pending);
            cancellation.ThrowIfCancellationRequested();
            if (!settings.TryBeginMarketCloseSubmission(pending))
                throw new MarketCloseException("Другая попытка закрытия позиции уже началась.");
            cancellation.ThrowIfCancellationRequested();
            trackRequest?.Invoke(pending with { SubmissionStarted = true });
            keepReservation = true;
            var result = await broker.SubmitOrderAsync(order, cancellation);
            keepReservation = !result.IsTerminal || result.ExecutedLots > 0 || result.Status == OrderExecutionStatus.Filled;
            return new(result);
        }
        catch (BrokerRequestException)
        {
            // Submission reports this exception only for a definite rejection.
            keepReservation = false;
            throw;
        }
        finally
        {
            if (!keepReservation)
            {
                trackRequest?.Invoke(null);
                settings.ClearPendingMarketClose(pending);
            }
        }
    }

    internal async Task<IReadOnlyList<MarketCloseEntry>> CloseAllAsync(ITradingBroker broker, string accountKey, string accountId,
        IReadOnlyList<PortfolioPosition> positions, CancellationToken cancellation)
    {
        var open = OpenPositions(positions);
        var duplicates = open.Select(row => row.ChartInstrument?.Id)
            .GroupBy(id => id).Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        var report = new List<MarketCloseEntry>(open.Length);
        MarketCloseException? skipRemaining = null;
        foreach (var position in open)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (skipRemaining is not null)
                {
                    report.Add(new(position.Ticker, Error: skipRemaining));
                    continue;
                }
                if (position.ChartInstrument?.Id is not { Length: > 0 } instrumentId ||
                    position.Amount is not { } units || units == 0m || duplicates.Contains(instrumentId))
                    throw new MarketCloseException("Не удалось однозначно определить инструмент и объём.");

                var result = await CloseAsync(broker, accountKey, accountId, instrumentId, units, cancellation);
                report.Add(new(position.Ticker, result));
            }
            catch (Exception error) when (IsTradeError(error, cancellation))
            {
                report.Add(new(position.Ticker, Error: error));
                skipRemaining = error switch
                {
                    BrokerRequestException { Failure: BrokerFailure.Unauthorized } => new("Пропущено: API-токен не принят."),
                    BrokerRequestException { Failure: BrokerFailure.Throttled } => new("Пропущено: брокер ограничил частоту запросов."),
                    _ => null
                };
            }
        }
        return report;
    }

    internal static PortfolioPosition[] OpenPositions(IEnumerable<PortfolioPosition> positions) =>
        positions.Where(IntradayEstimate.IsOpenInstrument).ToArray();

    internal static bool IsTradeError(Exception error, CancellationToken cancellation) =>
        error is MarketCloseException or OrderSubmissionUncertainException or BrokerRequestException ||
        LocalSettingsStore.IsStorageError(error) ||
        (cancellation.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException);

    private static TradingOrder PlanOrder(MarketClosePosition? position, string accountId, PendingMarketClose pending)
    {
        if (position is { Blocked: true })
            throw new MarketCloseException("По инструменту есть активная заявка или заблокированный объём.");
        if (position is null || position.Units != pending.StartingUnits)
            throw new MarketCloseException("Позиция изменилась. Проверьте объём перед повторным подтверждением.");
        if (!position.MarketAvailable)
            throw new MarketCloseException("Рыночная заявка для этого инструмента сейчас недоступна.");
        if (position.LotSize <= 0)
            throw new MarketCloseException("Брокер не вернул размер лота инструмента.");
        var lots = Math.Abs(position.Units) / position.LotSize;
        if (lots < 1 || lots > long.MaxValue || lots != decimal.Truncate(lots))
            throw new MarketCloseException("Весь объём позиции нельзя закрыть целым числом лотов.");
        return new TradingOrder(accountId, pending.InstrumentId, pending.RequestId,
            position.Units < 0 ? TradeSide.Buy : TradeSide.Sell, TradeOrderKind.Market, (long)lots);
    }
}
