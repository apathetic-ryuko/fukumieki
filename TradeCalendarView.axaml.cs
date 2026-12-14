using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Fukumieki;

public sealed partial class TradeCalendarView : UserControl
{
    private static readonly string[] Weekdays = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];
    private const double WeekWidth = 120;
    private const double WeekInset = 8;
    private const double CellGap = 4;
    private const double WeekdayHeaderHeight = 24;
    private const double CompactWeekdayHeaderHeight = 18;
    private const double DetailsGap = 12;
    private const int MaxCalendarWeeks = 6;
    private const decimal ReferenceTaxRate = 0.13m;
    private const uint GetClientAreaAnimation = 0x1042;
    private const int HeatLevels = 5;
    private static readonly TimeSpan NavigationLoadingDelay = TimeSpan.FromMilliseconds(200);

    private IBrush Ink => ThemeBrush("TextBrush");
    private IBrush Muted => ThemeBrush("MutedBrush");
    private IBrush Negative => ThemeBrush("NegativeBrush");

    private IBrush ThemeBrush(string key)
    {
        var variant = ActualThemeVariant == ThemeVariant.Default
            ? Application.Current!.ActualThemeVariant
            : ActualThemeVariant;
        Application.Current!.TryGetResource(key, variant, out var resource);
        return (IBrush)resource!;
    }

    private readonly Dictionary<DateOnly, Button> _dayButtons = new();
    private readonly List<Grid> _weekRows = new();
    private readonly List<(TextBlock Date, TextBlock Value)> _tileLabels = new();
    private double _tileSize;
    private bool _compactLayout;
    private bool _compactNavigation;
    private IPortfolioBroker? _broker;
    private PortfolioAccount? _account;
    private CancellationToken _lifetime;
    private TradeMonth? _report;
    private DateOnly _month = TradeCalendar.MonthStart(Today);
    private DateOnly _selectedDay = Today;
    private bool _active;
    private bool _loadingUsd;
    private DateOnly _rateDay;
    private UsdRate? _usdRate;
    private int _revision;
    private int? _pendingRevision;
    private bool _showLoadingStatus = true;
    private string? _loadError;
    private string? _exchangeError;

    private static DateOnly Today => TradeCalendar.MoscowDate(DateTimeOffset.UtcNow);
    private DateOnly CurrentMonth => TradeCalendar.MonthStart(Today);
    private DateOnly FirstMonth => _account is { } account ? TradeCalendar.EarliestMonth(account) : CurrentMonth;
    private bool CanLoad => _broker is not null && _account is not null;
    private bool IsLoading => _pendingRevision == _revision;
    private bool ShowWeekly => Weekly.IsChecked == true;

    public TradeCalendarView()
    {
        InitializeComponent();
        PreviousMonth.Click += async (_, _) => await ChangeMonthAsync(-1);
        NextMonth.Click += async (_, _) => await ChangeMonthAsync(1);
        RefreshMonth.Click += async (_, _) => await LoadAsync(refresh: true);
        Weekly.Click += (_, _) => RenderCalendar();
        Usd.Click += async (_, _) => await ChangeCurrencyAsync();
        DayTradesScroll.ScrollChanged += (_, _) => UpdateDayTradesFade();
        SizeChanged += (_, e) => UpdateCompactLayout(e.NewSize.Height);
        LayoutUpdated += (_, _) => SizeTiles();
        ActualThemeVariantChanged += (_, _) => RenderCalendar();
        RenderCalendar();
    }

    internal void SetActive(bool active)
    {
        _active = active;
        if (active && _usdRate is not null && _rateDay != Today) _ = ChangeCurrencyAsync();
        if (active && _report is null && _loadError is null) _ = LoadAsync();
    }

    internal void SetAccount(IPortfolioBroker? broker, PortfolioAccount? account, CancellationToken lifetime)
    {
        if (ReferenceEquals(_broker, broker) && ReferenceEquals(_account, account)) return;
        if (!ReferenceEquals(_broker, broker))
        {
            _loadingUsd = false;
            _usdRate = null;
            _exchangeError = null;
            Usd.IsChecked = false;
        }
        _broker = broker;
        _account = account;
        _lifetime = lifetime;
        if (!CanLoad || _month < FirstMonth)
        {
            _month = CurrentMonth;
            _selectedDay = Today;
        }
        ResetReport();
        if (_active) _ = LoadAsync();
    }

    private async Task ChangeMonthAsync(int step)
    {
        var target = _month.AddMonths(step);
        if (!CanLoad || target < FirstMonth || target > CurrentMonth) return;

        var delayLoadingStatus = !CalendarSpinner.IsVisible;
        _month = target;
        _selectedDay = target == CurrentMonth ? Today : target;
        ResetReport();
        await LoadAsync(delayLoadingStatus: delayLoadingStatus);
    }

    private void ResetReport()
    {
        _revision++;
        _report = null;
        _loadError = null;
        RenderCalendar();
    }

    private async Task LoadAsync(bool refresh = false, bool delayLoadingStatus = false)
    {
        if (_broker is not { } broker || _account is not { } account || IsLoading) return;
        var revision = _revision;
        var lifetime = _lifetime;
        _pendingRevision = revision;
        _loadError = null;
        _showLoadingStatus = !delayLoadingStatus;
        UpdateStatus();
        try
        {
            var month = _month;
            var load = Task.Run(() => broker.GetTradeMonthAsync(account, month, refresh, lifetime), lifetime);
            if (delayLoadingStatus && !load.IsCompleted)
            {
                await Task.WhenAny(load, Task.Delay(NavigationLoadingDelay, lifetime));
                if (!load.IsCompleted && revision == _revision && !lifetime.IsCancellationRequested)
                {
                    _showLoadingStatus = true;
                    UpdateStatus();
                }
            }
            var report = await load;
            if (revision == _revision && !lifetime.IsCancellationRequested)
            {
                _report = report;
                if (!refresh && _month != CurrentMonth && !report.Totals.ContainsKey(_selectedDay) && report.Totals.Count > 0)
                {
                    _selectedDay = report.Totals.Keys.Max();
                }
            }
        }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
                                      error is OperationCanceledException or BrokerRequestException or TradeCalendarException or ObjectDisposedException)
        {
        }
        catch (TradeCalendarException error)
        {
            if (revision == _revision) _loadError = error.Message;
        }
        catch (BrokerRequestException error)
        {
            if (revision == _revision)
            {
                _loadError = error.Failure switch
                {
                    BrokerFailure.Unauthorized => "Брокер отклонил API-токен.",
                    BrokerFailure.Forbidden => "У токена нет прав на чтение истории сделок.",
                    BrokerFailure.Throttled => "Слишком много запросов. Попробуйте позже.",
                    _ => "Не удалось загрузить сделки. Попробуйте ещё раз."
                };
            }
        }
        finally
        {
            if (revision == _revision && !lifetime.IsCancellationRequested)
            {
                _pendingRevision = null;
                RenderCalendar();
            }
        }
    }

    private async Task ChangeCurrencyAsync()
    {
        if (_broker is not { } broker || !CanLoad || _loadingUsd) return;
        _exchangeError = null;
        if (Usd.IsChecked != true)
        {
            _usdRate = null;
            RenderCalendar();
            return;
        }

        var today = Today;
        var lifetime = _lifetime;
        _loadingUsd = true;
        UpdateStatus();
        try
        {
            var rate = await CalendarExchangeRates.GetCurrentUsdAsync(broker, today, lifetime);
            if (!lifetime.IsCancellationRequested)
            {
                _usdRate = rate;
                _rateDay = today;
            }
        }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
                                      error is OperationCanceledException or TradeCalendarException or ObjectDisposedException)
        {
        }
        catch (TradeCalendarException error)
        {
            if (!lifetime.IsCancellationRequested)
            {
                Usd.IsChecked = false;
                _usdRate = null;
                _exchangeError = error.Message;
            }
        }
        finally
        {
            if (!lifetime.IsCancellationRequested)
            {
                _loadingUsd = false;
                RenderCalendar();
            }
        }
    }

    private void UpdateStatus()
    {
        PreviousMonth.IsEnabled = CanLoad && _month > FirstMonth;
        NextMonth.IsEnabled = CanLoad && _month < CurrentMonth;
        RefreshMonth.IsEnabled = CanLoad && !IsLoading;
        UpdateRefreshLabel();
        Usd.IsEnabled = CanLoad && !_loadingUsd;
        var status = _loadError;
        if (status is null && !CanLoad)
        {
            status = _broker is null
                ? "Подключите счёт, чтобы загрузить сделки."
                : "Выберите брокерский счёт.";
        }
        var showLoading = IsLoading && _showLoadingStatus;
        if (status is null && showLoading) status = _report is null ? "Загружаем сделки…" : "Обновляем сделки…";
        if (status is null && _report is { Totals.Count: 0 }) status = "В этом месяце нет учтённых операций.";
        CalendarStatus.Text = status;
        CalendarStatusRow.IsVisible = status is not null;
        CalendarSpinner.IsVisible = showLoading && _report is null;
        CalendarSpinner.Classes.Set("spinning", CalendarSpinner.IsVisible && AnimationsEnabled());
        CalendarStatus.Foreground = _loadError is not null ? Negative : Muted;

        var exchange = _loadingUsd ? "Загружаем курс USD/RUB…" : _exchangeError ?? FormatUsdRate(_usdRate);
        ExchangeStatus.Text = exchange;
        ExchangeStatus.IsVisible = exchange is not null;
        ExchangeStatus.Foreground = _exchangeError is not null ? Negative : Muted;
        var showBoth = status is not null && exchange is not null;
        Grid.SetColumnSpan(CalendarStatusRow, showBoth ? 1 : 2);
        Grid.SetColumn(ExchangeStatus, showBoth ? 1 : 0);
        Grid.SetColumnSpan(ExchangeStatus, showBoth ? 1 : 2);
    }

    private static bool AnimationsEnabled() =>
        !OperatingSystem.IsWindows() ||
        SystemParametersInfo(GetClientAreaAnimation, 0, out var enabled, 0) == 0 || enabled != 0;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern int SystemParametersInfo(uint action, uint parameter, out int value, uint flags);

    private void UpdateRefreshLabel()
    {
        var label = _loadError is not null && _report is null ? "Повторить" : "Обновить месяц";
        RefreshMonth.Content = _compactNavigation ? "↻" : label;
        RefreshMonth.Width = _compactNavigation ? 36 : double.NaN;
        RefreshMonth.Padding = _compactNavigation ? new Thickness(0) : new Thickness(12, 0);
        AutomationProperties.SetName(RefreshMonth, label);
    }

    private static string? FormatUsdRate(UsdRate? rate)
    {
        if (rate is null) return null;
        var rubles = rate.Rubles.ToString("0.00##", PortfolioAmount.Russian);
        return rate.FuturesQuoteTime is { } quotedAt
            ? $"Т‑Инвестиции · фьючерс USDRUBF · 1 $ ≈ {rubles} ₽ · {TradeCalendar.MoscowTime(quotedAt):dd.MM.yyyy HH:mm} МСК"
            : $"Банк России · 1 $ = {rubles} ₽ · {rate.Day:dd.MM.yyyy}";
    }

    private void RenderCalendar()
    {
        var culture = PortfolioAmount.Russian;
        MonthLabel.Text = culture.TextInfo.ToTitleCase(_month.ToString("MMMM yyyy", culture));
        var totals = _report?.Totals;
        decimal? total = totals?.Values.Sum();
        MonthTotal.Text = Format(total);
        MonthTotal.Foreground = ResultBrush(total);
        var trades = _report?.Days.SelectMany(day => day);
        var tradeTotal = trades?.Sum(trade => trade.NetRubles);
        var tax = tradeTotal is { } result ? Math.Max(0m, result) * ReferenceTaxRate : (decimal?)null;
        MonthTax.Text = $"Налог 13%: {Format(tax).TrimStart('+')}";
        var commission = trades?.Sum(trade => trade.CommissionRubles);
        MonthCommission.Text = $"Комиссия: {Format(commission).TrimStart('+')}";
        ToolTip.SetTip(MonthCommission, $"{MonthCommission.Text}. За объём, закрытый в этом месяце.");
        UpdateStatus();

        _dayButtons.Clear();
        _weekRows.Clear();
        _tileLabels.Clear();
        _tileSize = 0;
        CalendarWeeks.Children.Clear();
        var header = CalendarRow();
        for (var index = 0; index < Weekdays.Length; index++)
        {
            var label = Text(Weekdays[index], Muted, 14, centered: true);
            label.FontWeight = FontWeight.SemiBold;
            AddCell(header, label, index);
        }
        if (ShowWeekly)
        {
            var caption = Text("За неделю", ThemeBrush("AccentBrush"), 12);
            caption.HorizontalAlignment = HorizontalAlignment.Right;
            caption.Margin = new Thickness(0, 0, 8, 0);
            caption.FontWeight = FontWeight.SemiBold;
            AddCell(header, caption, 7);
        }
        CalendarWeeks.Children.Add(header);

        var offset = ((int)_month.DayOfWeek + 6) % 7;
        var end = _month.AddMonths(1);
        for (var week = _month.AddDays(-offset); week < end; week = week.AddDays(7))
        {
            var row = CalendarRow();
            _weekRows.Add(row);
            decimal? weekTotal = null;
            for (var column = 0; column < 7; column++)
            {
                var day = week.AddDays(column);
                if (day < _month || day >= end) continue;

                decimal? amount = totals is not null && totals.TryGetValue(day, out var net) ? net : null;
                if (amount is { } value) weekTotal = (weekTotal ?? 0) + value;
                var button = CreateDay(day, amount);
                _dayButtons.Add(day, button);
                AddCell(row, button, column);
            }

            if (ShowWeekly)
            {
                var amount = Text(Format(weekTotal, CalendarAmountStyle.Week), ResultBrush(weekTotal), 15);
                amount.HorizontalAlignment = HorizontalAlignment.Right;
                amount.FontWeight = FontWeight.SemiBold;
                var summary = new Border
                {
                    Background = ThemeBrush("SelectionBrush"), BorderBrush = ThemeBrush("OutlineBrush"),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
                    Margin = new Thickness(WeekInset, 0, 0, 0), Padding = new Thickness(6, 0), Child = amount
                };
                ToolTip.SetTip(summary, $"За неделю · {Format(weekTotal)}");
                AddCell(row, summary, 7);
            }
            CalendarWeeks.Children.Add(row);
        }

        SizeTiles();
        RenderLegend();
        RenderDay();
    }

    private void UpdateCompactLayout(double height)
    {
        var compact = height is > 0 and < 420;
        if (_compactLayout == compact) return;
        _compactLayout = compact;
        CalendarBanner.Padding = new Thickness(24, compact ? 0 : 4);
        CalendarBody.Margin = new Thickness(24, compact ? 8 : 12);
        CalendarBody.RowSpacing = CalendarContent.RowSpacing = compact ? 4 : 8;
        CalendarSubtitle.IsVisible = !compact;
        MonthLabel.FontSize = compact ? 22 : 28;
        MonthLabel.LineHeight = compact ? 26 : 34;
        _tileSize = 0;
    }

    private Grid CalendarRow()
    {
        var row = new Grid { ColumnSpacing = CellGap };
        for (var column = 0; column < 7; column++) row.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        if (ShowWeekly) row.ColumnDefinitions.Add(new ColumnDefinition(WeekWidth + WeekInset, GridUnitType.Pixel));
        return row;
    }

    private Button CreateDay(DateOnly day, decimal? amount)
    {
        var date = Text(day.Day.ToString(PortfolioAmount.Russian), Ink, 12);
        date.Margin = new Thickness(8, 2, 4, 0);
        date.VerticalAlignment = VerticalAlignment.Top;
        var value = Text(amount is null ? "" : Format(amount, CalendarAmountStyle.Compact), ResultBrush(amount), 13, centered: true);
        value.FontWeight = FontWeight.SemiBold;
        var panel = new Panel();
        panel.Children.Add(date);
        panel.Children.Add(value);
        _tileLabels.Add((date, value));
        var button = new Button { Content = panel, Background = Fill(amount) };
        button.Classes.Add("calendarDay");
        button.Classes.Set("selected", day == _selectedDay);
        var label = $"{DayTitle(day)} · {(amount is null ? _report is null ? "—" : "без результата" : Format(amount))}";
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        button.Click += (_, _) =>
        {
            _dayButtons[_selectedDay].Classes.Set("selected", false);
            _selectedDay = day;
            button.Classes.Set("selected", true);
            RenderDay();
        };
        return button;
    }

    private void RenderDay()
    {
        DayLabel.Text = DayTitle(_selectedDay);
        DayTrades.Children.Clear();
        DayCashOperations.Children.Clear();
        var trades = _report?.Days[_selectedDay].ToArray() ?? [];
        var cashOperations = _report?.CashOperations[_selectedDay].ToArray() ?? [];
        var hasActivity = trades.Length > 0 || cashOperations.Length > 0;
        DayTradeCount.Text = $"Сделок за день: {trades.Length}";
        DayTradeCount.IsVisible = _report is not null;
        DayStatus.IsVisible = !hasActivity;
        DayStatus.Text = _report is null ? "Данные ещё не загружены" : "За этот день нет учтённых операций.";
        DayTotal.IsVisible = hasActivity;
        DayTrades.IsVisible = trades.Length > 0;
        DayCashOperationsSection.IsVisible = cashOperations.Length > 0;
        DayTradesScroll.IsVisible = hasActivity;
        DayTradesScroll.Offset = default;
        UpdateDayTradesFade();
        var total = _report?.Totals.GetValueOrDefault(_selectedDay);
        DayTotal.Text = Format(total);
        DayTotal.Foreground = ResultBrush(total);
        DayCommission.IsVisible = trades.Length > 0;
        DayCommission.Text = $"Комиссия: {Format(trades.Sum(trade => trade.CommissionRubles)).TrimStart('+')}";
        ToolTip.SetTip(DayCommission, $"{DayCommission.Text}. За объём, закрытый в этот день.");

        foreach (var trade in trades)
        {
            DayTrades.Children.Add(CreateDayResult(trade.Ticker, trade.NetRubles));
        }

        foreach (var operation in cashOperations)
        {
            DayCashOperations.Children.Add(CreateDayResult(operation.Label, operation.NetRubles));
        }
    }

    private Border CreateDayResult(string title, decimal rubles)
    {
        var name = Text(title, Ink, 14);
        name.FontWeight = FontWeight.SemiBold;
        ToolTip.SetTip(name, title);
        var value = Text(Format(rubles), ResultBrush(rubles), 12);
        value.TextWrapping = TextWrapping.Wrap;
        return new Border
        {
            Child = new StackPanel { Children = { name, value } },
            BorderBrush = ThemeBrush("LineBrush"), BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 4, 0, 0)
        };
    }

    private void UpdateDayTradesFade()
    {
        var viewport = DayTradesScroll.Viewport;
        DayTradesFade.IsVisible = DayTradesScroll.IsVisible && viewport.Height > 0 &&
            DayTradesScroll.Offset.Y + viewport.Height < DayTradesScroll.Extent.Height - 0.5;
        DayTradesFade.Margin = new Thickness(0, 0, Math.Max(0, DayTradesScroll.Bounds.Width - viewport.Width), 0);
    }

    private void RenderLegend()
    {
        HeatLegend.Children.Clear();
        HeatLegend.Children.Add(LegendScale("−", HeatShades("Loss").Reverse(), prefix: true));
        HeatLegend.Children.Add(Text("0 ₽", Muted, 12));
        HeatLegend.Children.Add(LegendScale("+", HeatShades("Gain"), prefix: false));
        HeatLegend.Children.Add(Text("Цвет по итогам в ₽", Muted, 12));
        ToolTip.SetTip(HeatLegend, "Чем насыщеннее цвет, тем больше сумма. Самый насыщенный оттенок — от 1 млн ₽ прибыли или убытка.");
    }

    private IEnumerable<IBrush> HeatShades(string sign) =>
        Enumerable.Range(1, HeatLevels).Select(level => ThemeBrush($"{sign}{level}Brush"));

    private StackPanel LegendScale(string sign, IEnumerable<IBrush> shades, bool prefix)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        if (prefix) group.Children.Add(Text(sign, Muted, 12));
        foreach (var shade in shades)
        {
            group.Children.Add(new Border
            {
                Width = 12, Height = 8, Background = shade, CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        if (!prefix) group.Children.Add(Text(sign, Muted, 12));
        return group;
    }

    private void SizeTiles()
    {
        var (width, height) = (CalendarLayout.Bounds.Width, CalendarLayout.Bounds.Height);
        if (width <= 0 || height <= 0 || _weekRows.Count == 0) return;

        MonthSummary.Width = DayCard.Width = Math.Clamp(width * 0.23, 148, 288);
        DayCard.MaxHeight = height;
        var fixedWidth = 6 * CellGap + (ShowWeekly ? WeekWidth + WeekInset + CellGap : 0);
        var byWidth = (width - DayCard.Width - DetailsGap - fixedWidth) / 7;
        var headerHeight = _compactLayout ? CompactWeekdayHeaderHeight : WeekdayHeaderHeight;
        var byHeight = (height - headerHeight - MaxCalendarWeeks * CellGap) / MaxCalendarWeeks;
        var cell = Math.Max(1, Math.Floor(Math.Min(byWidth, byHeight)));
        if (_tileSize == cell) return;
        _tileSize = cell;
        var header = (Grid)CalendarWeeks.Children[0];
        header.Height = headerHeight;
        foreach (var label in header.Children.OfType<TextBlock>())
        {
            label.FontSize = Grid.GetColumn(label) == 7 ? 12 : Math.Clamp(cell * 0.45, 9, 14);
            label.LineHeight = _compactLayout ? 14 : 20;
        }
        var calendarWidth = cell * 7 + fixedWidth;
        MonthOverview.ColumnDefinitions[0].Width = CalendarLayout.ColumnDefinitions[0].Width = new GridLength(calendarWidth);
        var compactNavigation = calendarWidth < 288;
        if (_compactNavigation != compactNavigation)
        {
            _compactNavigation = compactNavigation;
            UpdateRefreshLabel();
        }
        foreach (var row in _weekRows) row.Height = cell;
        foreach (var (date, value) in _tileLabels)
        {
            var compact = cell < 48;
            date.FontSize = cell < 36 ? 8 : compact ? 9 : 12;
            date.LineHeight = cell < 36 ? 9 : compact ? 11 : 16;
            date.Margin = compact ? new Thickness(3, 0, 0, 0) : new Thickness(8, 2, 0, 0);
            value.Margin = new Thickness(compact ? 1 : 4, 0);
            var characters = value.Text?.Length ?? 0;
            var fit = (cell - value.Margin.Left - value.Margin.Right - 2) / Math.Max(3, characters * 0.57);
            value.FontSize = Math.Clamp(Math.Min(fit, cell * 0.28), 7, 31);
            value.LineHeight = Math.Ceiling(value.FontSize * 1.25);
        }
    }

    private string Format(decimal? rubles, CalendarAmountStyle style = CalendarAmountStyle.Full)
    {
        if (rubles is not { } value) return "—";
        return _usdRate is { } rate ? TradeCalendar.Format(value / rate.Rubles, "$", style)
            : TradeCalendar.Format(value, "₽", style);
    }

    private static string DayTitle(DateOnly day) => day.ToString("d MMMM", PortfolioAmount.Russian);

    private IBrush ResultBrush(decimal? amount) => amount switch { > 0 => ThemeBrush("PositiveBrush"), < 0 => Negative, _ => Ink };

    private IBrush Fill(decimal? amount)
    {
        if (amount is null or 0) return ThemeBrush("SubtleBrush");
        var level = Math.Abs(amount.Value) switch
        {
            < 1_000m => 0,
            < 10_000m => 1,
            < 100_000m => 2,
            < 1_000_000m => 3,
            _ => 4
        };
        return ThemeBrush($"{(amount > 0 ? "Gain" : "Loss")}{level + 1}Brush");
    }

    private static TextBlock Text(string text, IBrush foreground, double size, bool centered = false) => new()
    {
        Text = text, Foreground = foreground, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis,
        TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left, VerticalAlignment = VerticalAlignment.Center
    };

    private static void AddCell(Grid row, Control child, int column)
    {
        Grid.SetColumn(child, column);
        row.Children.Add(child);
    }
}
