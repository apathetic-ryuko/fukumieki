using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Fukumieki;

public sealed partial class TrendDialog : Window
{
    private readonly List<Func<TrendOptions, TrendOptions>> _readers = [];
    private readonly TrendOptions _initial;
    private readonly CandleCache _disk;
    private bool _confirm;
    internal event Action? Cleared;

    public TrendDialog() : this(new(), new LocalSettingsStore()) { }

    internal TrendDialog(TrendOptions options, LocalSettingsStore store)
    {
        InitializeComponent();
        _disk = store.CreateCandleCache();
        _initial = options;
        Heading.Text = TrendToolbar.Names[(int)options.Method];
        Populate(options);
        Opened += async (_, _) => await ShowSizeAsync();
    }

    private async Task ShowSizeAsync()
    {
        try
        {
            long bytes = await Task.Run(() => _disk.Size);
            SizeLabel.Text = $"Все свечи на диске · {bytes / 1048576d:F2} МБ";
            ClearButton.IsEnabled = bytes > 0;
        }
        catch (Exception e) when (LocalSettingsStore.IsStorageError(e)) { Fail("Кэш недоступен."); }
    }

    private async void ClearCache(object? sender, RoutedEventArgs e)
    {
        if (!_confirm)
        {
            _confirm = true;
            SizeLabel.Text = "Удалить все сохранённые свечи?";
            ClearButton.Content = "Да, удалить";
            return;
        }
        ClearButton.IsEnabled = false;
        try
        {
            await Task.Run(_disk.Clear);
            Cleared?.Invoke();
            await ShowSizeAsync();
        }
        catch (Exception ex) when (LocalSettingsStore.IsStorageError(ex)) { Fail("Не удалось очистить кэш."); }
        _confirm = false;
        ClearButton.Content = "Очистить кэш…";
    }

    private void Populate(TrendOptions o)
    {
        _readers.Clear();
        Fields.Children.Clear();
        Error.IsVisible = false;
        if (o.Method == TrendMethod.Price)
            Number("Период EMA", o.Period, 2, 500, (s, n) => s with { Period = (int)n });
        if (o.Method == TrendMethod.Cross)
        {
            Number("Быстрая EMA", o.Fast, 2, 499, (s, n) => s with { Fast = (int)n });
            Number("Медленная EMA", o.Slow, 3, 500, (s, n) => s with { Slow = (int)n });
        }
        if (o.Method is TrendMethod.Price or TrendMethod.Cross)
        {
            var profile = new ComboBox
            {
                Classes = { "portfolioField" }, ItemsSource = new[] { "Без фильтра ER", "Чувствительный · 0,35 / 0,20",
                    "Базовый · 0,45 / 0,30", "Строгий · 0,55 / 0,40", "Устойчивый · 0,40 / 0,15" }, SelectedIndex = o.ActiveProfile
            };
            Row("Фильтр ER", profile);
            _readers.Add(s => s.Method == TrendMethod.Price
                ? s with { PriceProfile = profile.SelectedIndex } : s with { Profile = profile.SelectedIndex });
            Number("Период ER", o.EfficiencyPeriod, 2, 100, (s, n) => s with { EfficiencyPeriod = (int)n });
            var periodRow = Fields.Children[^1];
            Toggle("Исключать одиночные скачки при фильтре ER", o.FilterJump, (s, b) => s with { FilterJump = b });
            var jump = Fields.Children[^1];
            void UpdateFilter() => periodRow.IsEnabled = jump.IsEnabled = profile.SelectedIndex > 0;
            profile.SelectionChanged += (_, _) => UpdateFilter();
            UpdateFilter();
        }
        if (o.Method == TrendMethod.Adx)
        {
            Number("Период ADX и DI", o.AdxPeriod, 2, 100, (s, n) => s with { AdxPeriod = (int)n });
            Number("Начало тренда", o.AdxStart, 2, 100, (s, n) => s with { AdxStart = (int)n });
            Number("Конец тренда", o.AdxEnd, 1, 99, (s, n) => s with { AdxEnd = (int)n });
        }
        else
        {
            if (o.Method == TrendMethod.Structure)
            {
                Toggle("Откат в процентах вместо ATR", o.Percent, (s, b) => s with { Percent = b });
                Number("Откат ZigZag", o.Reversal, 0.1m, 50, (s, n) => s with { Reversal = n });
                Number("Свечей без прогресса", o.StaleBars, 2, 200, (s, n) => s with { StaleBars = (int)n });
            }
            Toggle("Показывать линии и отметки на графике", o.Lines, (s, b) => s with { Lines = b });
        }
    }

    private void Row(string title, Control field)
    {
        AutomationProperties.SetName(field, title);
        var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        row.Children.Add(new TextBlock { Text = title, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        Fields.Children.Add(row);
    }

    private void Number(string title, decimal value, decimal min, decimal max, Func<TrendOptions, decimal, TrendOptions> set)
    {
        var input = new TextBox { Classes = { "portfolioField" }, Text = value.ToString("G"), Width = 104 };
        Row(title, input);
        _readers.Add(s =>
        {
            if (!input.IsEffectivelyEnabled) return s;
            bool ok = decimal.TryParse(input.Text?.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var n) && n >= min && n <= max && (min < 1 || n == decimal.Truncate(n));
            input.Classes.Set("invalid", !ok);
            if (!ok) throw new FormatException($"{title} — {(min >= 1 ? "целое " : "")}от {min} до {max}.");
            return set(s, n);
        });
    }

    private void Toggle(string title, bool value, Func<TrendOptions, bool, TrendOptions> set)
    {
        var field = new CheckBox { Classes = { "portfolioCheckBox" }, Content = title, IsChecked = value };
        Fields.Children.Add(field);
        _readers.Add(s => field.IsEnabled ? set(s, field.IsChecked == true) : s);
    }

    private void Reset(object? sender, RoutedEventArgs e) => Populate(new(Method: _initial.Method));
    private void Cancel(object? sender, RoutedEventArgs e) => Close();
    private void Fail(string message) { Error.IsVisible = true; Error.Text = message; }

    private void Apply(object? sender, RoutedEventArgs e)
    {
        var next = _initial;
        try { foreach (var read in _readers) next = read(next); }
        catch (FormatException error) { Fail(error.Message); return; }
        if (next.Fast >= next.Slow) Fail("Период быстрой EMA должен быть меньше медленной.");
        else if (next.AdxEnd >= next.AdxStart) Fail("Нижний порог ADX должен быть меньше верхнего.");
        else if (next.Valid) Close(next);
    }
}
