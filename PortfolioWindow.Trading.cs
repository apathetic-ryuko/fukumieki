using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace Fukumieki;

public sealed partial class PortfolioWindow
{
    private readonly MarketCloseService _marketClose;
    private bool _closingPosition;
    private string? _positionCloseResult;
    private MascotReport? _positionCloseReport;

    private void ClosePositionFromBoard(IntradayPosition position) => _ = ClosePositionsAsync(position);

    private async Task<bool> ClosePositionsAsync(IntradayPosition? position = null, RiskCloseAction? riskAction = null)
    {
        if (_closingPosition || _closed || _intraday is not { } panel) return false;
        if (position is not null && position.InstrumentId is not { Length: > 0 }) return false;
        if (_broker is not { } broker || broker is not ITradingBroker trading ||
            AccountPicker.SelectedItem is not PortfolioAccount account)
        {
            QueuePositionCloseResult(position, "Торговый API недоступен.");
            return false;
        }

        var accountKey = _provider.AccountKey(account.Id);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_calendarLifetime.Token);
        void CancelOnAccountChange(object? sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(AccountPicker.SelectedItem, account)) request.Cancel();
        }

        _closingPosition = true;
        AccountPicker.SelectionChanged += CancelOnAccountChange;
        panel.SetClosePositionBusy(true);
        try
        {
            if (position?.InstrumentId is { } instrumentId)
            {
                var question = MascotPhrases.Pick(MascotScenario.ClosePositionConfirmation);
                if (await ConfirmWithMascotAsync(question, "Да", "Нет", request.Token) != MascotConfirmationResult.Confirmed)
                    return false;
                var result = await _marketClose.CloseAsync(trading, accountKey, account.Id,
                    instrumentId, position.Quantity, request.Token);
                var message = DescribeClose(result);
                if (result.IsPreviousOrder)
                    QueuePositionCloseResult(null, $"{position.Ticker}. {message}");
                else
                    QueuePositionCloseResult(position, message);
            }
            else if (riskAction is { } action)
            {
                return await CloseAccountPositionsAsync(broker, trading, account, accountKey, action, request.Token);
            }
        }
        catch (Exception error) when (MarketCloseService.IsTradeError(error, request.Token))
        {
            QueuePositionCloseResult(position, DescribeTradeError(error));
        }
        finally
        {
            AccountPicker.SelectionChanged -= CancelOnAccountChange;
            _closingPosition = false;
            panel.SetClosePositionBusy(false);
        }
        return false;
    }

    private async Task<bool> CloseAccountPositionsAsync(IPortfolioBroker broker, ITradingBroker trading, PortfolioAccount account,
        string accountKey, RiskCloseAction action, CancellationToken cancellation)
    {
        TryShowMascotMessage("Проверяю открытые позиции выбранного счёта…");
        var portfolio = await broker.GetIntradayPortfolioAsync(account.Id, cancellation);
        cancellation.ThrowIfCancellationRequested();
        var positions = MarketCloseService.OpenPositions(portfolio.Positions);
        if (positions.Length == 0)
        {
            QueuePositionCloseResult(null, $"На счёте «{account.Name}» нет открытых позиций.");
            return false;
        }

        if (action.IsSingle != (positions.Length == 1) ||
            (action.IsSingle && action.InstrumentId is { } id && positions[0].ChartInstrument?.Id != id))
        {
            QueuePositionCloseResult(null, "Состав открытых позиций изменился. Проверьте его перед повторной попыткой.");
            return false;
        }

        var question = MascotPhrases.Pick(action.IsSingle
                ? MascotScenario.CloseAccountPositionConfirmation : MascotScenario.CloseAllPositionsConfirmation)
            .Replace("{target}", action.IsSingle ? positions[0].Ticker : positions.Length.ToString(PortfolioAmount.Russian),
                StringComparison.Ordinal)
            .Replace("{account}", account.Name, StringComparison.Ordinal);
        if (await ConfirmWithMascotAsync(question, "Да", "Нет", cancellation, wide: true) != MascotConfirmationResult.Confirmed)
            return false;

        TryShowMascotMessage("Отправляю заявки на закрытие…");
        var report = await _marketClose.CloseAllAsync(trading, accountKey, account.Id, positions, cancellation);
        if (_closed) return false;
        var rows = report.Select(entry => new MascotReportRow(entry.Ticker, DescribeBatchEntry(entry))).ToArray();
        _positionCloseReport = new("Рыночное закрытие", $"Счёт «{account.Name}»", rows);
        TryShowPositionCloseResult();
        return report.Count == positions.Length && report.All(entry =>
            entry.Result is { IsPreviousOrder: false, Execution: { Status: OrderExecutionStatus.Filled, RequestedLots: > 0 } execution } &&
            execution.ExecutedLots == execution.RequestedLots);
    }

    private void QueuePositionCloseResult(IntradayPosition? position, string message)
    {
        if (_closed) return;
        if (position is null) _positionCloseReport = new(message);
        else _positionCloseResult = $"{position.Ticker}. {message}";
        TryShowPositionCloseResult();
    }

    private void TryShowPositionCloseResult()
    {
        if (!_closed && MascotToggle.IsChecked == true && _intraday is { } panel &&
            _positionCloseReport is { } report)
        {
            _ = ShowCloseReportAsync(panel, report);
            return;
        }
        if (_positionCloseResult is { } message && TryShowMascotMessage(message, TimeSpan.FromSeconds(10)))
            _positionCloseResult = null;
    }

    private async Task ShowCloseReportAsync(IntradayPanel panel, MascotReport report)
    {
        _positionCloseReport = null;
        var result = await panel.ShowReportAsync(report);
        if (_closed) return;
        if (result == MascotConfirmationResult.Unavailable ||
            (result == MascotConfirmationResult.Cancelled && MascotToggle.IsChecked != true))
            _positionCloseReport ??= report;
        else
            TryShowDailyRiskAlert();
    }

    private static string DescribeBatchEntry(MarketCloseEntry entry)
    {
        if (entry.Result is not { IsPreviousOrder: false, Execution: var execution })
            return entry.Result is { } previous ? DescribeClose(previous) : DescribeTradeError(entry.Error!);

        return execution.Status switch
        {
            OrderExecutionStatus.Filled when execution.RequestedLots > 0 =>
                $"Исполнено: {execution.ExecutedLots}/{execution.RequestedLots} лот.",
            OrderExecutionStatus.PartiallyFilled =>
                $"Исполнено: {execution.ExecutedLots}/{execution.RequestedLots} лот. Остаток в работе.",
            _ => DescribeOrder(execution)
        };
    }

    private static string DescribeTradeError(Exception error) => error switch
    {
        MarketCloseException trade => trade.Message,
        OrderSubmissionUncertainException => "Нет подтверждения от API. Проверьте статус заявки у брокера.",
        BrokerRequestException broker => broker.Failure switch
        {
            BrokerFailure.Unauthorized => "API-токен не принят. Проверьте подключение к брокеру.",
            BrokerFailure.Forbidden => "Нет прав на торговлю. Проверьте доступ токена к счёту.",
            BrokerFailure.Unavailable => "API брокера недоступен или не ответил вовремя.",
            BrokerFailure.Throttled => "Брокер ограничил частоту запросов. Попробуйте позже.",
            _ => "Брокер вернул ошибку. Проверьте заявки в приложении брокера."
        },
        OperationCanceledException or ObjectDisposedException => "Заявка пропущена: счёт или подключение изменились.",
        _ => "Не удалось сохранить статус заявки. Проверьте заявки у брокера."
    };

    private static string DescribeClose(MarketCloseResult result) =>
        (result.IsPreviousOrder ? "Проверила ранее отправленную заявку. " : "") + DescribeOrder(result.Execution);

    private static string DescribeOrder(OrderExecution order)
    {
        var filled = $"Исполнено {order.ExecutedLots} из {order.RequestedLots} лотов.";
        return order.Status switch
        {
            OrderExecutionStatus.Filled when order.RequestedLots > 0 => $"Рыночная заявка исполнена. {filled}",
            OrderExecutionStatus.Filled => "Брокер подтвердил исполнение рыночной заявки.",
            OrderExecutionStatus.PartiallyFilled => $"{filled} Заявка ещё активна.",
            OrderExecutionStatus.Accepted => "Рыночная заявка принята. Исполнение ещё не подтверждено.",
            OrderExecutionStatus.Cancelled when order.ExecutedLots > 0 => $"{filled} Остаток отменён.",
            OrderExecutionStatus.Cancelled => "Брокер отменил заявку. Исполнения не было.",
            OrderExecutionStatus.Rejected => "Брокер отклонил рыночную заявку.",
            _ => "Статус заявки неизвестен. Проверьте заявки у брокера."
        };
    }
}
