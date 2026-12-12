using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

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
    private static readonly IBrush Positive = Brush.Parse("#D5FFDF");
    private static readonly IBrush Negative = Brush.Parse("#FFDADD");
    private static readonly IBrush Quiet = Brush.Parse("#352B3C");
    private static readonly IBrush[] ProfitShades =
        [Brush.Parse("#2E343B"), Brush.Parse("#2E4141"), Brush.Parse("#2F5248"), Brush.Parse("#306450"), Brush.Parse("#27785A")];
    private static readonly IBrush[] LossShades =
        [Brush.Parse("#402A3A"), Brush.Parse("#52303F"), Brush.Parse("#673645"), Brush.Parse("#7E3D4B"), Brush.Parse("#A24658")];

    private IBrush Ink => CalendarBrush("CalendarText");
    private IBrush Muted => CalendarBrush("CalendarMuted");
    private IBrush CalendarBrush(string key) => (IBrush)Resources[key]!;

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
    private string? _loadError;
    private string? _exchangeError;

    private static DateOnly Today => TradeCalendar.MoscowDate(DateTimeOffset.UtcNow);
    private DateOnly CurrentMonth => TradeCalendar.MonthStart(Today);
    private DateOnly FirstMonth => _account?.OpenedDay is { } day
        ? TradeCalendar.MonthStart(day) : new DateOnly(2000, 1, 1);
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

        _month = target;
        _selectedDay = target == CurrentMonth ? Today : target;
        ResetReport();
        await LoadAsync();
    }

    private void ResetReport()
    {
        _revision++;
        _report = null;
        _loadError = null;
        RenderCalendar();
    }

    private async Task LoadAsync(bool refresh = false)
    {
        if (_broker is not { } broker || _account is not { } account || IsLoading) return;
        var revision = _revision;
        var lifetime = _lifetime;
        _pendingRevision = revision;
        _loadError = null;
        UpdateStatus();
        try
        {
            var month = _month;
            var report = await Task.Run(() => broker.GetTradeMonthAsync(account, month, refresh, lifetime), lifetime);
            if (revision == _revision && !lifetime.IsCancellationRequested)
            {
                _report = report;
                if (!refresh && _month != CurrentMonth && !report.Days.Contains(_selectedDay) && report.Days.Any())
                {
                    _selectedDay = report.Days.Max(day => day.Key);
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
        if (status is null && IsLoading) status = _report is null ? "Загружаем сделки…" : "Обновляем сделки…";
        if (status is null && _report is { Days.Count: 0 }) status = "В этом месяце нет закрытых сделок.";
        CalendarStatus.Text = status;
        CalendarStatus.IsVisible = status is not null;
        CalendarStatus.Foreground = _loadError is not null ? Negative : Muted;

        var exchange = _loadingUsd ? "Загружаем курс USD/RUB…" : _exchangeError ?? FormatUsdRate(_usdRate);
        ExchangeStatus.Text = exchange;
        ExchangeStatus.IsVisible = exchange is not null;
        ExchangeStatus.Foreground = _exchangeError is not null ? Negative : Muted;
        var showBoth = status is not null && exchange is not null;
        Grid.SetColumnSpan(CalendarStatus, showBoth ? 1 : 2);
        Grid.SetColumn(ExchangeStatus, showBoth ? 1 : 0);
        Grid.SetColumnSpan(ExchangeStatus, showBoth ? 1 : 2);
    }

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
        var totals = _report?.Days.ToDictionary(group => group.Key, group => group.Sum(trade => trade.NetRubles));
        decimal? total = totals?.Values.Sum();
        MonthTotal.Text = Format(total);
        MonthTotal.Foreground = ResultBrush(total);
        var tax = total is { } result ? Math.Max(0m, result) * ReferenceTaxRate : (decimal?)null;
        MonthTax.Text = $"Налог 13%: {Format(tax).TrimStart('+')}";
        var commission = _report?.Days.SelectMany(day => day).Sum(trade => trade.CommissionRubles);
        MonthCommission.Text = $"Комиссия: {Format(commission).TrimStart('+')}";
        ToolTip.SetTip(MonthCommission, $"{MonthCommission.Text}. За позиции, полностью закрытые в этом месяце.");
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
            var caption = Text("За неделю", CalendarBrush("CalendarAccent"), 12);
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
                    Background = CalendarBrush("CalendarSelection"), BorderBrush = CalendarBrush("CalendarOutline"),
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
        var date = Text(day.Day.ToString(PortfolioAmount.Russian), Muted, 12);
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
        var label = $"{DayTitle(day)} · {(amount is null ? _report is null ? "—" : "без закрытых сделок" : Format(amount))}";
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
        var trades = _report?.Days[_selectedDay].ToArray() ?? [];
        DayTradeCount.Text = $"Сделок за день: {trades.Length}";
        DayTradeCount.IsVisible = _report is not null;
        DayStatus.IsVisible = _report is null;
        DayStatus.Text = "Данные ещё не загружены";
        DayTotal.IsVisible = trades.Length > 0;
        DayTradesScroll.IsVisible = trades.Length > 0;
        DayTradesScroll.Offset = default;
        UpdateDayTradesFade();
        var total = trades.Sum(trade => trade.NetRubles);
        DayTotal.Text = Format(total);
        DayTotal.Foreground = ResultBrush(total);
        DayCommission.IsVisible = _report is not null;
        DayCommission.Text = $"Комиссия: {Format(trades.Sum(trade => trade.CommissionRubles)).TrimStart('+')}";
        ToolTip.SetTip(DayCommission, $"{DayCommission.Text}. За позиции, полностью закрытые в этот день.");

        foreach (var trade in trades)
        {
            var name = Text(trade.Ticker, Ink, 14);
            name.FontWeight = FontWeight.SemiBold;
            ToolTip.SetTip(name, trade.Ticker);
            var value = Text(Format(trade.NetRubles), ResultBrush(trade.NetRubles), 12);
            value.TextWrapping = TextWrapping.Wrap;
            var row = new StackPanel();
            row.Children.Add(name);
            row.Children.Add(value);
            DayTrades.Children.Add(new Border
            {
                Child = row, BorderBrush = CalendarBrush("CalendarLine"), BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 4, 0, 0)
            });
        }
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
        HeatLegend.Children.Add(LegendScale("−", LossShades.Reverse(), prefix: true));
        HeatLegend.Children.Add(Text("0 ₽", Muted, 12));
        HeatLegend.Children.Add(LegendScale("+", ProfitShades, prefix: false));
        HeatLegend.Children.Add(Text("Цвет по итогам в ₽", Muted, 12));
        ToolTip.SetTip(HeatLegend, "Чем насыщеннее цвет, тем больше сумма. Самый насыщенный оттенок — от 1 млн ₽ прибыли или убытка.");
    }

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

    private IBrush ResultBrush(decimal? amount) => amount switch { > 0 => Positive, < 0 => Negative, _ => Ink };

    private static IBrush Fill(decimal? amount)
    {
        if (amount is null or 0) return Quiet;
        var level = Math.Abs(amount.Value) switch
        {
            < 1_000m => 0,
            < 10_000m => 1,
            < 100_000m => 2,
            < 1_000_000m => 3,
            _ => 4
        };
        return (amount > 0 ? ProfitShades : LossShades)[level];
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
