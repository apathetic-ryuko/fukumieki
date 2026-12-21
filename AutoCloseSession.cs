using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Fukumieki;

internal enum AutoCloseReason { Loss, Trailing }

// Both stops share one submission and reconciliation path per instrument.
internal sealed class AutoCloseSession(LocalSettingsStore settings, MarketCloseService marketClose,
    IPortfolioBroker portfolios, ITradingBroker trading, string accountKey, string accountId, int? limit,
    TrailingStopTracker? trailing = null)
{
    internal TrailingStopTracker? Trailing => trailing;

    private sealed class Attempt(PortfolioPosition position, AutoCloseReason reason)
    {
        internal readonly AutoCloseReason Reason = reason;
        internal readonly PortfolioPosition Position = position;
        internal PendingMarketClose? Request;
        internal OrderExecution? Execution;
        internal DateTimeOffset NextCheck;
        internal bool Uncertain;
        internal bool NeedsStatus => Request is not null && Execution?.IsTerminal != true;
    }

    private readonly Dictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);
    private bool _busy;

    private async Task<bool?> IsAtLimitAsync(PortfolioPosition position, DateOnly day, CancellationToken token)
    {
        if (!limit.HasValue) return false;
        if (position.Result is not { } result || position.Amount is null or 0) return null;
        if (result.Value >= 0m) return false;
        var rubles = await IntradayEstimate.ResultInRublesAsync(position, day, token, portfolios);
        return rubles is { } value ? value < 0m && value <= -limit.Value : null;
    }

    internal async Task<IReadOnlyList<MarketCloseEntry>> CheckAsync(BrokerPortfolio portfolio, DateOnly day,
        Action<string, AutoCloseReason> closing, CancellationToken token)
    {
        if (token.IsCancellationRequested) return [];
        var open = MarketCloseService.OpenPositions(portfolio.Positions);
        var byId = open.ToLookup(p => p.ChartInstrument?.Id, StringComparer.Ordinal);
        trailing?.Observe(byId);
        if (_busy) return [];
        _busy = true;
        var report = new List<MarketCloseEntry>();
        try
        {
            foreach (var (id, attempt) in _attempts.ToArray())
            {
                if (token.IsCancellationRequested) return report;
                if (attempt.NeedsStatus)
                    await CheckStatusAsync(attempt, report, token);
                if (attempt.NeedsStatus) continue;

                // A fill can precede the portfolio update. Keep the latch until the position actually ends.
                var rows = byId[id].ToArray();
                if (rows.Length > 1 || rows is [{ Amount: null }]) continue;
                if (rows is [var current] && Math.Sign(current.Amount!.Value) == Math.Sign(attempt.Position.Amount!.Value))
                {
                    if (attempt.Execution is { ExecutedLots: > 0 } or { Status: OrderExecutionStatus.Filled }) continue;
                    // A failed attempt can re-arm only after observing recovery, never on a missing quote.
                    if (trailing is not null && trailing.IsTriggered(current) != false) continue;
                    if (await IsAtLimitAsync(current, day, token) != false) continue;
                }
                if (attempt.Request is { } request)
                    settings.ClearPendingMarketClose(request);
                _attempts.Remove(id);
            }

            foreach (var position in open)
            {
                if (token.IsCancellationRequested) break;
                var id = position.ChartInstrument?.Id;
                if (string.IsNullOrWhiteSpace(id) || byId[id].Count() != 1 || _attempts.ContainsKey(id)) continue;
                var reason = trailing?.IsTriggered(position) == true ? AutoCloseReason.Trailing : AutoCloseReason.Loss;
                if (reason == AutoCloseReason.Loss && await IsAtLimitAsync(position, day, token) != true) continue;
                token.ThrowIfCancellationRequested();
                var attempt = new Attempt(position, reason);
                _attempts.Add(id, attempt);
                closing(position.Ticker, reason);
                try
                {
                    // A previous instrument's close or a currency lookup may have taken time.
                    var fresh = trailing is null
                        ? await portfolios.GetIntradayPortfolioAsync(accountId, token)
                        : await portfolios.GetTrailingPortfolioAsync(accountId, token);
                    token.ThrowIfCancellationRequested();
                    var freshOpen = MarketCloseService.OpenPositions(fresh.Positions)
                        .ToLookup(p => p.ChartInstrument?.Id, StringComparer.Ordinal);
                    trailing?.Observe(freshOpen);
                    if (freshOpen[id].ToArray() is not [var current] || current.Amount != position.Amount ||
                        (reason == AutoCloseReason.Trailing
                            ? trailing!.IsTriggered(current)
                            : await IsAtLimitAsync(current, day, token)) != true)
                    {
                        _attempts.Remove(id);
                        throw new MarketCloseException(reason == AutoCloseReason.Trailing
                            ? "Позиция изменилась или условие трейлинг-стопа не подтвердилось. Заявка не отправлена."
                            : "Позиция или убыток изменились. Заявка не отправлена.");
                    }

                    var result = await marketClose.CloseAsync(trading, accountKey, accountId, id,
                        position.Amount!.Value, token, request => attempt.Request = request);
                    attempt.Execution = result.Execution;
                    report.Add(new(position.Ticker, result, Reason: reason, Request: attempt.Request));
                }
                catch (Exception error) when (MarketCloseService.IsTradeError(error, token))
                {
                    report.Add(new(position.Ticker, Error: error, Reason: reason));
                    if (error is BrokerRequestException { Failure: BrokerFailure.Throttled or BrokerFailure.Unauthorized })
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _busy = false;
        }
        return report;
    }

    private async Task CheckStatusAsync(Attempt attempt, List<MarketCloseEntry> report, CancellationToken token)
    {
        if (DateTimeOffset.UtcNow < attempt.NextCheck) return;
        attempt.NextCheck = DateTimeOffset.UtcNow.AddSeconds(5);
        try
        {
            var execution = await trading.ReadOrderAsync(accountId, attempt.Request!.RequestId, token);
            if (execution is null || execution == attempt.Execution) return;
            attempt.Execution = execution;
            attempt.Uncertain = false;
            report.Add(new(attempt.Position.Ticker, new MarketCloseResult(execution),
                Reason: attempt.Reason, Request: attempt.Request));
        }
        catch (Exception error) when (MarketCloseService.IsTradeError(error, token))
        {
            if (!attempt.Uncertain && !token.IsCancellationRequested)
                report.Add(new(attempt.Position.Ticker, Error: error, Reason: attempt.Reason));
            attempt.Uncertain = true;
        }
    }
}
