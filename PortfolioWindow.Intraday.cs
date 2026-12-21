using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Fukumieki;

public sealed partial class PortfolioWindow
{
    private IntradayPanel? _intraday;
    private MascotWindow? _floatingPanel;
    private CancellationTokenSource? _polling;
    private bool _pollingTracksProfit;
    private AutoCloseSession? _polledAutoClose;
    private bool _mascotReady;
    private bool _mascotGreetingReady;
    private bool _mascotGreeted;
    private PixelPoint? _lastDockedOrigin;
    private decimal? _dailyProfit;
    private DateOnly _dailyProfitDay;
    private IntradayEstimate? _intradayEstimate;
    private DateOnly _intradayEstimateDay;
    private bool _loadingDaily = true;

    private bool IsIntradayChartActive => AccountViews.SelectedIndex == 2 && IntradayViews.SelectedIndex == 0;

    private void UpdateIntraday()
    {
        var visible = !_closed && MascotToggle.IsChecked == true;
        MascotOptions.IsEnabled = visible;
        if (!_mascotReady) return;

        if (!visible)
        {
            StartIntraday();
            _intraday?.ResetSpeech();
            CloseFloatingPanel();
            ArrangeIntraday();
            return;
        }

        var panel = _intraday ??= CreateIntradayPanel();
        StartIntraday();

        var pinned = PinPanel.IsChecked == true && IsIntradayChartActive;
        if (pinned)
        {
            CloseFloatingPanel();
            ArrangeIntraday();
        }
        else
        {
            // Capture the docked location before removing the panel from the visual tree.
            var dockedOrigin = panel.Parent == IntradayDock
                ? (TopLevel.GetTopLevel(panel) is null ? _lastDockedOrigin : panel.GetVisibleOrigin()) : null;
            ArrangeIntraday();
            ShowFloatingPanel(panel, dockedOrigin);
        }
        TryShowPositionCloseResult();
        TryShowDailyRiskAlert();
    }

    private IntradayPanel CreateIntradayPanel()
    {
        var panel = new IntradayPanel();
        panel.HideRequested += () => MascotToggle.IsChecked = false;
        panel.CloseApplicationRequested += Close;
        panel.ClosePositionRequested += ClosePositionFromBoard;
        panel.Loaded += (_, _) => TryGreetMascot();
        return panel;
    }

    private void TryGreetMascot()
    {
        if (_mascotGreetingReady && !_mascotGreeted && _intraday is { IsLoaded: true })
            _mascotGreeted = TryShowMascotMessage(MascotPhrases.Pick(MascotScenario.Greeting));
    }

    private void TalkToMascot(object? sender, RoutedEventArgs e) => _intraday?.Talk();

    internal bool TryShowMascotMessage(string text, TimeSpan? duration = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        return MascotToggle.IsChecked == true && !_closed && _intraday?.TryShowMessage(text, duration) == true;
    }

    internal Task<MascotConfirmationResult> ConfirmWithMascotAsync(string text, string confirmLabel,
        string cancelLabel = "Отмена", CancellationToken cancellationToken = default, bool wide = false)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(MascotConfirmationResult.Cancelled);
        return MascotToggle.IsChecked == true && !_closed && _intraday is { } panel
            ? panel.ConfirmAsync(text, confirmLabel, cancelLabel, cancellationToken, wide)
            : Task.FromResult(MascotConfirmationResult.Unavailable);
    }

    private void ArrangeIntraday()
    {
        var pinned = !_closed && MascotToggle.IsChecked == true && _intraday is not null &&
            PinPanel.IsChecked == true && IsIntradayChartActive;
        var portfolio = AccountViews.SelectedIndex == 0;
        IntradayDock.IsVisible = pinned;
        if (pinned)
        {
            const double preferredChartHeight = 280;
            var availableWidth = IntradayContent.Bounds.Width > 0
                ? Math.Max(1, IntradayContent.Bounds.Width - MascotOptions.Bounds.Width - IntradayContent.ColumnSpacing)
                : MascotSpeechBubble.WideWidth;
            var rowBudget = IntradayScroll.Viewport.Height - IntradayContent.RowSpacing;
            var availableHeight = Math.Max(1, Math.Max(MascotOptions.Bounds.Height, rowBudget - preferredChartHeight));
            var scale = Math.Min(IntradayScale.Value / 100, Math.Min(
                availableWidth / IntradayPanel.DockedPairWidth, availableHeight / IntradayPanel.DockedBoardHeight));
            var pairWidth = IntradayPanel.DockedPairWidth * scale;
            var width = Math.Min(availableWidth, Math.Ceiling(Math.Max(pairWidth, MascotSpeechBubble.WideWidth)));
            IntradayDock.Width = width;
            _intraday!.SetLayout(true, scale, ShowDailyPanel.IsChecked == true, width);
            if (_intraday.Parent != IntradayDock) IntradayDock.Children.Add(_intraday);
        }
        else
        {
            IntradayDock.Children.Clear();
        }

        PortfolioActions.IsVisible = PortfolioHeading.IsVisible = portfolio;
        AccountCaption.IsVisible = PortfolioArtwork.IsVisible = portfolio;
        AccountHeader.HorizontalAlignment = portfolio ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        AccountPanel.Margin = portfolio ? new Thickness(24, 16) : new Thickness(8, 4);
        if (_viewScroll is null || _viewBody is null) return;
        _viewScroll.VerticalScrollBarVisibility = portfolio ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        _viewBody.Margin = portfolio ? new Thickness(24, 16, 24, 24) : new Thickness(24, 8, 24, 12);
        _viewBody.RowSpacing = portfolio ? 16 : 8;
    }

    private void ShowFloatingPanel(IntradayPanel panel, PixelPoint? dockedOrigin)
    {
        var showBubble = ShowDailyPanel.IsChecked == true;
        var right = this.PointToScreen(new Point(ClientSize.Width + 8, ClientSize.Height / 2));
        var existing = _floatingPanel;
        var screen = (existing is not null ? Screens.ScreenFromWindow(existing) : Screens.ScreenFromPoint(dockedOrigin ?? right))
            ?? Screens.ScreenFromWindow(this);
        var scale = IntradayScale.Value / 100;
        if (screen is not null)
            scale = Math.Min(scale, Math.Min(
                screen.WorkingArea.Width / (screen.Scaling * IntradayPanel.MascotSize),
                screen.WorkingArea.Height / (screen.Scaling * IntradayPanel.FloatingHeight)));

        panel.SetLayout(false, scale, showBubble);
        var width = IntradayPanel.MascotSize * scale;
        var height = IntradayPanel.FloatingHeight * scale;
        if (existing is not null)
        {
            // Toggling the bubble alone leaves the native window bounds fixed.
            if (Math.Abs(existing.Width - width) > 0.5 || Math.Abs(existing.Height - height) > 0.5)
            {
                existing.Width = width;
                existing.Height = height;
                existing.Position = FitInWorkingArea(existing, existing.Position, screen);
            }
            return;
        }

        var window = new MascotWindow
        {
            Width = width,
            Height = height,
            Topmost = MascotTopmostToggle.IsChecked == true,
            Content = panel
        };
        var screenScale = screen?.Scaling ?? RenderScaling;
        var originBesideWindow = new PixelPoint(right.X, right.Y - (int)Math.Round(height * screenScale / 2));
        var originOnScreen = dockedOrigin is { } docked && !showBubble
            ? new PixelPoint(docked.X, docked.Y - (int)Math.Round(IntradayPanel.BubbleHeight * scale * screenScale))
            : dockedOrigin ?? originBesideWindow;
        window.Position = FitInWorkingArea(window, originOnScreen, screen);
        window.Closed += (_, _) =>
        {
            if (_floatingPanel != window) return;
            window.Content = null;
            _floatingPanel = null;
            MascotToggle.IsChecked = false;
        };
        _floatingPanel = window;
        window.Show();
    }

    private static PixelPoint FitInWorkingArea(Window window, PixelPoint origin, Screen? screen)
    {
        if (screen is null) return origin;
        var area = screen.WorkingArea;
        var size = PixelSize.FromSize(new Size(window.Width, window.Height), screen.Scaling);
        return new PixelPoint(
            Math.Clamp(origin.X, area.X, Math.Max(area.X, area.Right - size.Width)),
            Math.Clamp(origin.Y, area.Y, Math.Max(area.Y, area.Bottom - size.Height)));
    }

    private void CloseFloatingPanel()
    {
        if (_floatingPanel is not { } window) return;
        _floatingPanel = null;
        window.Content = null;
        window.Close();
    }

    private void StopIntraday(bool resetDisplay = true)
    {
        _polling?.Cancel();
        _polling?.Dispose();
        _polling = null;
        _polledAutoClose = null;
        if (!resetDisplay) return;
        _dailyProfit = null;
        _intradayEstimate = null;
        _loadingDaily = true;
        _intraday?.Display(null, null, "Загрузка…");
    }

    private void StartIntraday(BrokerPortfolio? initial = null, DateOnly? initialDay = null)
    {
        var panel = _intraday;
        var trackProfit = panel is not null && MascotToggle.IsChecked == true;
        var autoClose = _autoClose;
        var fastPolling = trackProfit || autoClose is not null;
        if (_closed || (!fastPolling && !IsIntradayChartActive))
        {
            StopIntraday(resetDisplay: false);
            return;
        }
        if (_polling is not null && _pollingTracksProfit == trackProfit && _polledAutoClose == autoClose) return;
        StopIntraday(resetDisplay: false);
        if (_brokerRequest is not null)
        {
            if (trackProfit) panel!.Display(null, null, "Загрузка…");
            return;
        }
        if (_broker is not { } broker || AccountPicker.SelectedItem is not PortfolioAccount account)
        {
            if (trackProfit) panel!.Display(null, null, "Нет подключения");
            return;
        }

        _polling = new CancellationTokenSource();
        _pollingTracksProfit = trackProfit;
        _polledAutoClose = autoClose;
        var token = _polling.Token;
        var retryAfter = DateTimeOffset.MinValue;

        void Render()
        {
            if (!trackProfit) return;
            var daily = _dailyProfitDay == TradeCalendar.MoscowDate(DateTimeOffset.UtcNow) ? _dailyProfit : null;
            panel!.Display(daily, _intradayEstimate, _loadingDaily ? "Загрузка…" :
                daily is null || _intradayEstimate?.Unrealized is null ? "Нет данных" : null);
            CheckDailyRisk();
            TryShowPositionCloseResult();
        }

        Render();
        // Keep portfolio prices live even while loading several years of executions for the first time.
        if (trackProfit) _ = PollAsync(async day =>
        {
            var value = await Task.Run(() => broker.GetDailyProfitAsync(account, day, token), token);
            token.ThrowIfCancellationRequested();
            _dailyProfitDay = day;
            _dailyProfit = value;
            _loadingDaily = false;
        }, () => { _dailyProfit = null; _loadingDaily = false; }, TimeSpan.FromSeconds(10));

        _ = PollAsync(async day =>
        {
            var portfolio = autoClose is null && initialDay == day ? initial : null;
            portfolio ??= autoClose?.Trailing is not null
                ? await broker.GetTrailingPortfolioAsync(account.Id, token)
                : fastPolling ? await broker.GetIntradayPortfolioAsync(account.Id, token)
                              : await broker.GetPortfolioAsync(account.Id, token);
            initial = null;
            token.ThrowIfCancellationRequested();
            if (autoClose is not null && autoClose == _autoClose && ReferenceEquals(account, AccountPicker.SelectedItem))
                _ = CheckAutoCloseAsync(autoClose, account, portfolio, day);
            var result = trackProfit ? await IntradayEstimate.FromPortfolioAsync(portfolio, day, token, broker) : null;
            token.ThrowIfCancellationRequested();
            _intradayEstimate = result;
            _intradayEstimateDay = day;
            ApplyPortfolio(account, portfolio, day);
        }, () => _intradayEstimate = null, TimeSpan.FromSeconds(fastPolling ? 1 : 5));

        async Task PollAsync(Func<DateOnly, Task> update, Action clear, TimeSpan interval)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var remaining = retryAfter - DateTimeOffset.UtcNow;
                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(remaining, token);
                        continue;
                    }
                    var started = Stopwatch.GetTimestamp();
                    try
                    {
                        await update(TradeCalendar.MoscowDate(DateTimeOffset.UtcNow));
                    }
                    catch (Exception error) when (error is BrokerRequestException or TradeCalendarException or OverflowException)
                    {
                        token.ThrowIfCancellationRequested();
                        clear();
                        if (error is BrokerRequestException { Failure: BrokerFailure.Throttled })
                            retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
                    }
                    token.ThrowIfCancellationRequested();
                    Render();
                    var delay = interval - Stopwatch.GetElapsedTime(started);
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
                }
            }
            catch (Exception error) when (token.IsCancellationRequested &&
                error is OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }
}
