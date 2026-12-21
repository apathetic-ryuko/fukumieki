using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;

namespace Fukumieki;

public sealed partial class PortfolioWindow
{
    private int _tradeLossLimit;
    private int _trailingTrigger;
    private int _trailingProtection;
    private AutoCloseSession? _autoClose;
    private CancellationTokenSource? _autoCloseLifetime;
    private MascotWindow? _autoCloseWindow;
    private readonly Queue<MascotReport> _autoCloseReports = new();
    private bool _showingAutoCloseReport;

    private void StopAutoClose()
    {
        _autoClose = null;
        _autoCloseLifetime?.Cancel();
        _autoCloseLifetime?.Dispose();
        _autoCloseLifetime = null;
    }

    private void UpdateAutoClose()
    {
        var previous = _autoClose;
        StopAutoClose();
        var lossEnabled = AutoCloseToggle.IsChecked == true;
        var trailingEnabled = TrailingStopToggle.IsChecked == true;
        if (!_closed && _activeRiskAccepted && ActiveRiskToggle.IsChecked == true &&
            (lossEnabled || trailingEnabled) && _broker is ITradingBroker trading &&
            AccountPicker.SelectedItem is PortfolioAccount account)
        {
            _autoCloseLifetime = CancellationTokenSource.CreateLinkedTokenSource(_calendarLifetime.Token);
            // Editing the loss limit must not discard an already armed trailing stop.
            var tracker = previous?.Trailing;
            if (trailingEnabled && tracker?.Uses(_trailingTrigger, _trailingProtection) != true)
                tracker = new TrailingStopTracker(_trailingTrigger, _trailingProtection);
            _autoClose = new AutoCloseSession(_settings, _marketClose, _broker, trading,
                _provider.AccountKey(account.Id), account.Id, lossEnabled ? _tradeLossLimit : null,
                trailingEnabled ? tracker : null);
        }
        if (previous is not null || _autoClose is not null) StartIntraday();
    }

    private async Task CheckAutoCloseAsync(AutoCloseSession session, PortfolioAccount account,
        BrokerPortfolio portfolio, DateOnly day)
    {
        var token = _autoCloseLifetime!.Token;
        IReadOnlyList<MarketCloseEntry> entries;
        try
        {
            entries = await session.CheckAsync(portfolio, day, ShowAutoCloseProgress, token);
        }
        catch (Exception error) when (MarketCloseService.IsTradeError(error, token))
        {
            entries = [new MarketCloseEntry("—", Error: error)];
        }
        if (_closed || entries.Count == 0) return;
        var results = new List<(MarketCloseEntry Entry, decimal? Net)>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        foreach (var entry in entries)
        {
            decimal? net = null;
            if (IsFilledAutoClose(entry) && entry.Request is { } request &&
                !timeout.IsCancellationRequested && _broker is ICloseProfitReader reader)
            {
                try
                {
                    net = await reader.GetCloseProfitAsync(account, request, day, timeout.Token);
                    if (net is null)
                    {
                        // The operation may appear slightly later than the order status.
                        await Task.Delay(900, timeout.Token);
                        net = await reader.GetCloseProfitAsync(account, request, day, timeout.Token);
                    }
                }
                catch (Exception error) when (MarketCloseService.IsTradeError(error, timeout.Token) ||
                    error is TradeCalendarException or OverflowException)
                {
                    // A missing valuation must never mask the actual order status.
                }
            }
            results.Add((entry, net));
        }
        if (_closed) return;
        foreach (var group in results.GroupBy(row => (row.Entry.Reason, Tone: AutoCloseTone(row.Net))))
        {
            var title = group.Key.Reason switch
            {
                AutoCloseReason.Trailing => "Закрытие по трейлинг-стопу",
                AutoCloseReason.Loss => "Автозакрытие по стоп-лоссу",
                _ => "Автозакрытие позиций"
            };
            var rows = group.Select(row => AutoCloseRow(row.Entry, row.Net)).ToArray();
            _autoCloseReports.Enqueue(new MascotReport(title, $"Счёт «{account.Name}»", rows, group.Key.Tone));
        }
        if (!_showingAutoCloseReport) _ = ShowAutoCloseReportsAsync();
    }

    private static bool IsFilledAutoClose(MarketCloseEntry entry) =>
        entry is { Reason: AutoCloseReason.Loss or AutoCloseReason.Trailing,
            Result: { IsPreviousOrder: false, Execution.Status: OrderExecutionStatus.Filled } };

    internal static MascotReportTone AutoCloseTone(decimal? net) => net switch
    {
        > 0 => MascotReportTone.Profit,
        < 0 => MascotReportTone.Loss,
        _ => MascotReportTone.Neutral
    };

    internal static MascotReportRow AutoCloseRow(MarketCloseEntry entry, decimal? net)
    {
        var status = entry.Error is OperationCanceledException or ObjectDisposedException
            ? "Автозакрытие остановлено до отправки заявки."
            : DescribeBatchEntry(entry);
        if (IsFilledAutoClose(entry))
            status += net is { } amount
                ? $"\nP&L {(amount > 0 ? "+" : "")}{new PortfolioAmount(amount, "₽").Format()}"
                : "\nP&L пока недоступен";
        return new MascotReportRow(entry.Ticker, status);
    }

    private void ShowAutoCloseProgress(string ticker, AutoCloseReason reason)
    {
        var scenario = reason == AutoCloseReason.Trailing
            ? MascotScenario.TrailingStopPosition : MascotScenario.AutoClosePosition;
        var text = MascotPhrases.Pick(scenario)
            .Replace("{ticker}", ticker, StringComparison.Ordinal);
        if (_autoCloseWindow is null && TryShowMascotMessage(text)) return;
        if (!_showingAutoCloseReport) GetAutoCloseBubble().TryShowMessage(text);
    }

    private async Task ShowAutoCloseReportsAsync()
    {
        _showingAutoCloseReport = true;
        try
        {
            while (!_closed && _autoCloseReports.TryDequeue(out var report))
            {
                if (_autoCloseWindow is null && MascotToggle.IsChecked == true && _intraday is { } panel &&
                    await panel.ShowReportAsync(report) == MascotConfirmationResult.Confirmed) continue;
                if (_closed) return;
                var speech = GetAutoCloseBubble();
                await speech.ShowReportAsync(report, speech);
            }
        }
        finally
        {
            _showingAutoCloseReport = false;
            _autoCloseWindow?.Close();
            TryShowPositionCloseResult();
            TryShowDailyRiskAlert();
        }
    }

    // Keep an existing risk warning or confirmation intact, including when the mascot is hidden.
    private MascotSpeechBubble GetAutoCloseBubble()
    {
        if (_autoCloseWindow?.Content is MascotSpeechBubble current) return current;
        var speech = new MascotSpeechBubble
        {
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var window = new MascotWindow
        {
            Width = 320, Height = 272, Content = speech,
            Topmost = MascotTopmostToggle.IsChecked == true
        };
        var screen = Screens.ScreenFromWindow(this);
        if (screen is not null)
        {
            var area = screen.WorkingArea;
            var size = PixelSize.FromSize(new Size(window.Width + 16, window.Height + 16), screen.Scaling);
            window.Position = new PixelPoint(area.Right - size.Width, area.Bottom - size.Height);
        }
        _autoCloseWindow = window;
        window.Closed += (_, _) =>
        {
            _autoCloseWindow = null;
            speech.Reset();
        };
        window.Show();
        return speech;
    }
}
