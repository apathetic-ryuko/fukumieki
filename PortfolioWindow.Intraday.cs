using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Fukumieki;

public sealed partial class PortfolioWindow
{
    private IntradayPanel? _intraday;
    private Window? _floatingPanel;
    private CancellationTokenSource? _polling;

    private void UpdateIntraday()
    {
        var visible = !_closed && (AccountViews.SelectedIndex == 2 || UnpinPanel.IsChecked == true);
        MascotToggle.IsEnabled = !visible;
        if (visible && _intraday is null)
        {
            _mascot?.Hide();
            _intraday = new IntradayPanel();
            StartIntraday();
        }
        else if (!visible && _intraday is not null)
        {
            StopIntraday();
            _intraday = null;
            CloseFloatingPanel();
            if (!_closed && MascotToggle.IsChecked == true) _mascot?.Show();
        }
        ArrangeIntraday();
    }

    private void ArrangeIntraday()
    {
        var pinned = _intraday is not null && UnpinPanel.IsChecked != true;
        var compact = pinned && ClientSize.Width < 980;
        var portfolio = AccountViews.SelectedIndex == 0;
        var width = compact ? Math.Clamp(Math.Round(ClientSize.Width * 0.525), 336, 448)
            : Math.Clamp(ClientSize.Width - 660, 320, 400);
        IntradayDock.IsVisible = pinned;
        IntradayDock.VerticalAlignment = compact ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        if (pinned)
        {
            IntradayDock.Width = width;
            _intraday!.SetLayout(compact, width, ClientSize.Height - 56);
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
        _viewScroll.Margin = new Thickness(0, 0, pinned ? width + 12 : 0, 0);
        _viewScroll.VerticalScrollBarVisibility = AccountViews.SelectedIndex == 1
            ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _viewBody.Margin = portfolio ? new Thickness(24, 16, 24, 24) : new Thickness(24, 8, 24, 12);
        _viewBody.RowSpacing = portfolio ? 16 : 8;
        var available = ClientSize.Deflate(_viewScroll.Margin).Deflate(_viewBody.Margin)
            .Deflate(AccountHeader.BorderThickness).Deflate(AccountPanel.Margin);
        AccountPicker.MinWidth = compact ? Math.Min(312, available.Width) : 312;
    }

    private void ToggleUnpin(object? sender, RoutedEventArgs e)
    {
        if (_intraday is not { } panel) return;
        if (UnpinPanel.IsChecked != true)
        {
            CloseFloatingPanel();
            UpdateIntraday();
            return;
        }

        var origin = panel.PointToScreen(default);
        ArrangeIntraday();
        var window = new Window
        {
            Title = "Fukumieki · Daily P&L", Width = 320, Height = 542,
            CanResize = false, ShowActivated = false, ShowInTaskbar = false, Topmost = true,
            WindowDecorations = WindowDecorations.None, Background = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Content = panel
        };
        panel.SetLayout(false, window.Width, window.Height);
        if (Screens.ScreenFromWindow(this) is { } screen)
        {
            var area = screen.WorkingArea;
            var size = PixelSize.FromSize(new Size(window.Width, window.Height), screen.Scaling);
            origin = new PixelPoint(Math.Clamp(origin.X, area.X, Math.Max(area.X, area.Right - size.Width)),
                Math.Clamp(origin.Y, area.Y, Math.Max(area.Y, area.Bottom - size.Height)));
        }
        window.Position = origin;
        window.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(window).Properties.IsLeftButtonPressed) window.BeginMoveDrag(args);
        };
        window.Closed += (_, _) =>
        {
            if (_floatingPanel != window) return;
            window.Content = null;
            _floatingPanel = null;
            UnpinPanel.IsChecked = false;
        };
        _floatingPanel = window;
        window.Show();
    }

    private void CloseFloatingPanel()
    {
        if (_floatingPanel is not { } window) return;
        _floatingPanel = null;
        window.Content = null;
        window.Close();
    }

    private void StopIntraday()
    {
        _polling?.Cancel();
        _polling?.Dispose();
        _polling = null;
        _intraday?.Display(null, null, "Загрузка…");
    }

    private void StartIntraday(BrokerPortfolio? initial = null)
    {
        if (_intraday is not { } panel || _polling is not null || _closed) return;
        if (_brokerRequest is not null)
        {
            panel.Display(null, null, "Загрузка…");
            return;
        }
        if (_broker is not { } broker || AccountPicker.SelectedItem is not PortfolioAccount account)
        {
            panel.Display(null, null, "Нет подключения");
            return;
        }

        _polling = new CancellationTokenSource();
        var token = _polling.Token;
        decimal? daily = null;
        IntradayEstimate? estimate = null;
        var loading = true;
        var retryAfter = DateTimeOffset.MinValue;

        void Render() => panel.Display(daily, estimate, loading ? "Загрузка…" :
            daily is null || estimate?.Unrealized is null ? "Нет данных" : null);

        Render();
        // Keep portfolio prices live even while loading several years of executions for the first time.
        _ = PollAsync(async day =>
        {
            var value = await Task.Run(() => broker.GetDailyProfitAsync(account, day, token), token);
            token.ThrowIfCancellationRequested();
            daily = day == TradeCalendar.MoscowDate(DateTimeOffset.UtcNow) ? value : null;
            loading = false;
        }, () => { daily = null; loading = false; });

        _ = PollAsync(async day =>
        {
            var portfolio = initial ?? await broker.GetPortfolioAsync(account.Id, token);
            initial = null;
            var result = await IntradayEstimate.FromPortfolioAsync(portfolio, day, token);
            token.ThrowIfCancellationRequested();
            estimate = result;
            account.UpdateValuation(portfolio.Valuation);
            ShowPositions(portfolio.Positions);
        }, () => estimate = null);

        async Task PollAsync(Func<DateOnly, Task> update, Action clear)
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
                        clear();
                        if (error is BrokerRequestException { Failure: BrokerFailure.Throttled })
                            retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
                    }
                    token.ThrowIfCancellationRequested();
                    Render();
                    var delay = TimeSpan.FromSeconds(10) - Stopwatch.GetElapsedTime(started);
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
