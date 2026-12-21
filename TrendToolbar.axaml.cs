using System;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Fukumieki;

public sealed partial class TrendToolbar : UserControl
{
    internal static readonly string[] Names = ["Цена и EMA", "Две EMA", "ADX и DI", "Структура рынка"];
    private LocalSettingsStore? _store;
    internal TrendOptions Options { get; private set; } = new();
    internal event Action? Changed;
    internal event Action? CacheChanged;
    internal bool KeepHistory => Keep.IsChecked == true;

    public TrendToolbar() => InitializeComponent();

    internal void Initialize(LocalSettingsStore store)
    {
        _store = store;
        try
        {
            Options = store.ReadTrend();
            Keep.IsChecked = store.ReadKeepCandles();
        }
        catch (Exception e) when (LocalSettingsStore.IsStorageError(e)) { Warn(); }
        Methods.ItemsSource = Names;
        Methods.SelectedIndex = (int)Options.Method;
        Methods.SelectionChanged += (_, _) =>
        {
            if (Methods.SelectedIndex >= 0) Apply(Options with { Method = (TrendMethod)Methods.SelectedIndex });
        };
        Keep.IsCheckedChanged += (_, _) =>
        {
            try { store.SaveKeepCandles(KeepHistory); }
            catch (Exception e) when (LocalSettingsStore.IsStorageError(e)) { Warn(); }
            CacheChanged?.Invoke();
        };
    }

    private void Warn() => Details.Text = "Настройки недоступны на диске";

    private void Apply(TrendOptions options)
    {
        if (options == Options) return;
        Options = options;
        Changed?.Invoke();
        try { _store?.SaveTrend(options); }
        catch (Exception e) when (LocalSettingsStore.IsStorageError(e)) { Warn(); }
    }

    private async void Configure(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _store is null) return;
        var dialog = new TrendDialog(Options, _store);
        dialog.Cleared += () => CacheChanged?.Invoke();
        if (await dialog.ShowDialog<TrendOptions?>(owner) is { } updated) Apply(updated);
    }

    private async void Explain(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            await new TrendHelpDialog(Options).ShowDialog(owner);
    }

    internal void Display(TrendPoint? point, string detail)
    {
        Current.Text = point?.Label ?? "—";
        Badge.Classes.Set("rising", point?.Direction == 1);
        Badge.Classes.Set("falling", point?.Direction == -1);
        Details.Text = detail;
        ToolTip.SetTip(Details, detail.Length == 0 ? null : detail);
    }

}
