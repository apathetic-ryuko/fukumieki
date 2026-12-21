using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Fukumieki;

public sealed partial class InstrumentChartView : UserControl
{
    private const string SearchPrompt = "Введите тикер или название инструмента.";
    private const string FavoritesHeading = "Избранное";

    private sealed record TimeframeOption(string Label, ChartTimeframe Value)
    {
        public override string ToString() => Label;
    }

    private static readonly TimeframeOption[] Options =
    [
        new("1m", ChartTimeframe.Minute), new("5m", ChartTimeframe.FiveMinutes),
        new("15m", ChartTimeframe.FifteenMinutes),
        new("1h", ChartTimeframe.Hour), new("4h", ChartTimeframe.FourHours),
        new("1d", ChartTimeframe.Day), new("1w", ChartTimeframe.Week)
    ];
    private static readonly JsonSerializerOptions ChartJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private TaskCompletionSource _webReady = NewReadySource();
    private IInstrumentChartData? _source;
    private LocalSettingsStore? _settings;
    private string? _favoriteGroupId;
    private CancellationTokenSource? _search;
    private CancellationTokenSource? _favorites;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _live;
    private int _revision;
    private bool _seeded;
    private bool _loaded;
    private bool _settingInstrumentText;
    private ChartInstrument[] _initialInstruments = [];
    private ChartInstrument[] _instrumentMatches = [];
    private ChartInstrument? _singlePosition;
    private (string Script, string Status)? _plot;
    private IReadOnlyList<PortfolioPosition> _portfolioPositions = [];
    private ChartPositionMarker? _shownPosition;
    private int _positionRevision;

    public InstrumentChartView()
    {
        InitializeComponent();
        Timeframes.ItemsSource = Options;
        Timeframes.SelectedIndex = 1;
        Instruments.IsEnabled = false;
        Instruments.AddHandler(KeyDownEvent, OnInstrumentKeyDown, RoutingStrategies.Tunnel);
        Instruments.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty && !_settingInstrumentText && _source is not null)
                _ = UpdateInstrumentListAsync();
        };
        ChartStatus.Text = "Подключите Т‑Инвестиции для поиска инструментов.";

        ChartView.EnvironmentRequested += (_, options) =>
        {
            if (options is WindowsWebView2EnvironmentRequestedEventArgs webView)
                webView.UserDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Fukumieki", "chart-webview");
        };
        ChartView.AdapterCreated += (_, _) =>
        {
            try
            {
                var html = ReadAsset("chart.html").Replace("/* LIGHTWEIGHT_CHARTS */",
                    ReadAsset("lightweight-charts-5.2.0.js"), StringComparison.Ordinal);
                ChartView.NavigateToString(html);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or NotSupportedException or COMException)
            {
                ChartStatus.Text = "Не удалось открыть область графика. Проверьте наличие WebView2.";
            }
        };
        ChartView.AdapterDestroyed += (_, _) =>
        {
            _webReady.TrySetCanceled();
            _webReady = NewReadySource();
            _shownPosition = null;
        };
        ChartView.NavigationCompleted += async (_, _) => await CheckChartReadyAsync();
        ActualThemeVariantChanged += async (_, _) => await ApplyChartThemeAsync();
        Loaded += (_, _) =>
        {
            _loaded = true;
            SyncFavoriteGroup();
            if (FavoriteGroups.SelectedItem is null) _ = LoadFavoritesAsync(showInstruments: false);
            if (SelectedInstrument is not null && _load is null) _ = LoadChartAsync(keepPlot: _plot is not null);
            else if (SelectedInstrument is null) _ = InitializeTrendInstrumentAsync();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _initialLookup?.Cancel();
            _search?.Cancel();
            _favorites?.Cancel();
            InstrumentPopup.IsOpen = FavoriteGroups.IsDropDownOpen = false;
            _load?.Cancel();
            _load = null;
            _live?.Cancel();
            StopTrend();
            SetChartLoading(false);
        };
    }

    private static TaskCompletionSource NewReadySource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void UseSettings(LocalSettingsStore settings)
    {
        _settings = settings;
        try { _favoriteGroupId = settings.ReadChartFavoriteGroup(); }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            ChartStatus.Text = "Не удалось прочитать выбранный список избранного.";
        }
    }

    internal void SetSource(IInstrumentChartData? source)
    {
        if (ReferenceEquals(_source, source)) return;
        _initialLookup?.Cancel();
        _search?.Cancel();
        _favorites?.Cancel();
        _load?.Cancel();
        _live?.Cancel();
        var clearChart = SelectedInstrument is not null;
        _source = source;
        StopTrend();
        _histories.Clear();
        if (_trend?.KeepHistory == true) _disk = _settings?.CreateCandleCache();
        _seeded = false;
        _initialInstruments = [];
        _plot = null;
        SelectedInstrument = null;
        SetPortfolioPositions([]);
        InstrumentPopup.IsOpen = FavoriteGroups.IsDropDownOpen = false;
        FavoriteGroups.ItemsSource = null;
        SetInstrumentText();
        ShowInstrumentOptions([]);
        Instruments.IsEnabled = source is not null;
        FavoriteGroups.IsEnabled = source is IChartFavoritesData;
        if (clearChart) _ = LoadChartAsync();
        ChartStatus.Text = source is null ? "Подключите Т‑Инвестиции для поиска инструментов." : SearchPrompt;
        if (_loaded) _ = LoadFavoritesAsync(showInstruments: false);
        if (_loaded) _ = InitializeTrendInstrumentAsync();
    }

    internal void SeedPositions(ChartInstrument[] instruments)
    {
        if (_source is null || _seeded) return;
        _seeded = true;
        if (instruments.Length == 0) return;
        _initialInstruments = instruments;
        SelectedInstrument = instruments[0];
        if (InstrumentPopup.IsOpen) UpdateInstrumentOptions();
        else SetInstrumentText();
        _ = LoadChartAsync();
    }

    internal ChartInstrument? SelectedInstrument { get; private set; }
    internal bool NeedsInitialInstrument => _source is not null && !_seeded;

    internal void SetPortfolioPositions(IReadOnlyList<PortfolioPosition> positions)
    {
        _portfolioPositions = positions;
        var single = ChartInstrument.SinglePosition(positions);
        if (single != _singlePosition)
        {
            _singlePosition = single;
            if (InstrumentPopup.IsOpen) UpdateInstrumentOptions();
        }
        _ = UpdatePositionMarkerAsync();
    }

    private async Task UpdatePositionMarkerAsync()
    {
        if (!_webReady.Task.IsCompletedSuccessfully) return;
        var marker = ChartPositionMarker.Find(SelectedInstrument?.Id, _portfolioPositions);
        if (marker == _shownPosition) return;
        _shownPosition = marker;
        var revision = ++_positionRevision;
        try
        {
            await ChartView.InvokeScript($"window.setPositionMarker({revision}, {JsonSerializer.Serialize(marker, ChartJson)})");
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or COMException)
        {
            if (_positionRevision == revision) _shownPosition = null;
        }
    }

    private async Task CheckChartReadyAsync()
    {
        var ready = _webReady;
        try
        {
            if (await ChartView.InvokeScript("typeof window.setCandles === 'function'") != "true") return;
            if (!ReferenceEquals(ready, _webReady)) return;
            await ApplyChartThemeAsync(force: true);
            ready.TrySetResult();
            await UpdateInstrumentTitleAsync(_revision, SelectedInstrument);
            await UpdatePositionMarkerAsync();
            if (_load is null && _plot is { } plot)
            {
                await DrawPlotAsync(plot.Script);
                if (_plot == plot) ChartStatus.Text = plot.Status;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or COMException)
        {
            if (_loaded) ChartStatus.Text = "Не удалось запустить отрисовку графика.";
        }
    }

    private static string ReadAsset(string file)
    {
        using var reader = new StreamReader(AssetLoader.Open(new Uri($"avares://fukumieki/Assets/Chart/{file}")));
        return reader.ReadToEnd();
    }

    private async Task ApplyChartThemeAsync(bool force = false)
    {
        if (!force && !_webReady.Task.IsCompletedSuccessfully) return;
        var dark = ActualThemeVariant == ThemeVariant.Dark ? "true" : "false";
        try { await ChartView.InvokeScript($"window.setTheme({dark})"); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or COMException)
        {
            if (_loaded) ChartStatus.Text = "Не удалось обновить тему графика.";
        }
    }

    private async void OpenInstrumentList(object? sender, TappedEventArgs e)
    {
        if (InstrumentPopup.IsOpen || _source is null) return;
        Instruments.Focus();
        Instruments.SelectAll();
        await UpdateInstrumentListAsync(browseFavorites: true);
    }

    private async void OnInstrumentKeyDown(object? sender, KeyEventArgs e)
    {
        if (!InstrumentPopup.IsOpen)
        {
            if (e.Key != Key.Down || _source is null) return;
            e.Handled = true;
            Instruments.SelectAll();
            await UpdateInstrumentListAsync(browseFavorites: true);
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                InstrumentPopup.IsOpen = false;
                e.Handled = true;
                break;
            case Key.Down:
            case Key.Up:
                if (InstrumentOptions.ItemCount > 0)
                {
                    var step = e.Key == Key.Down ? 1 : -1;
                    InstrumentOptions.SelectedIndex = Math.Clamp(InstrumentOptions.SelectedIndex + step,
                        0, InstrumentOptions.ItemCount - 1);
                    InstrumentOptions.ScrollIntoView(InstrumentOptions.SelectedIndex);
                }
                e.Handled = true;
                break;
            case Key.Enter:
                if (InstrumentOptions.SelectedItem is ChartInstrument instrument) await SelectInstrumentAsync(instrument);
                e.Handled = true;
                break;
        }
    }

    private void CloseInstrumentList(object? sender, EventArgs e)
    {
        _search?.Cancel();
        _favorites?.Cancel();
        SetInstrumentText();
        if (Instruments.IsFocused) ChartLayout.Focus();
        Instruments.ClearSelection();
    }

    private void EndInstrumentEdit(object? sender, RoutedEventArgs e)
    {
        Instruments.ClearSelection();
        InstrumentPopup.IsOpen = false;
    }

    private void SetInstrumentText()
    {
        _settingInstrumentText = true;
        try { Instruments.Text = SelectedInstrument?.ToString() ?? ""; }
        finally { _settingInstrumentText = false; }
    }

    private async void OpenFavoriteGroups(object? sender, EventArgs e)
    {
        InstrumentPopup.IsOpen = false;
        await LoadFavoritesAsync(showInstruments: false);
    }

    private void RememberFavoriteGroup(object? sender, SelectionChangedEventArgs e)
    {
        if (FavoriteGroups.SelectedItem is not ChartFavoriteGroup { Id.Length: > 0 } group ||
            group.Id == _favoriteGroupId) return;
        try
        {
            _settings?.SaveChartFavoriteGroup(group.Id);
            _favoriteGroupId = group.Id;
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            ChartStatus.Text = "Не удалось сохранить выбранный список избранного.";
        }
    }

    private async Task UpdateInstrumentListAsync(bool browseFavorites = false)
    {
        _search?.Cancel();
        _favorites?.Cancel();
        FavoriteGroups.IsDropDownOpen = false;
        var query = Instruments.Text?.Trim();
        InstrumentPopup.IsOpen = true;
        if (!browseFavorites && !string.IsNullOrEmpty(query))
            await SearchAsync(query);
        else if (_source is IChartFavoritesData)
            await LoadFavoritesAsync(showInstruments: true);
        else
            ShowInstrumentOptions(_initialInstruments);
    }

    private async Task LoadFavoritesAsync(bool showInstruments)
    {
        if (_source is not IChartFavoritesData source) return;
        _favorites?.Cancel();
        using var request = new CancellationTokenSource();
        _favorites = request;
        try
        {
            if (showInstruments) ShowInstrumentOptions([], "Загружаем избранное…");
            if (FavoriteGroups.SelectedItem is null) ShowFavoriteGroupOptions([], "Загружаем списки…");

            var defaultGroupId = "";
            if (!showInstruments || FavoriteGroups.SelectedItem is null)
            {
                var groups = await source.GetChartFavoriteGroupsAsync(request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (groups.FirstOrDefault() is { } first &&
                    string.Equals(first.Name.Trim(), FavoritesHeading, StringComparison.OrdinalIgnoreCase))
                {
                    defaultGroupId = first.Id;
                    groups = groups[1..];
                }
                groups = groups.Where(group => !string.IsNullOrWhiteSpace(group.Id)).ToArray();
                var selectedId = (FavoriteGroups.SelectedItem as ChartFavoriteGroup)?.Id ?? _favoriteGroupId;
                if (FavoriteGroups.SelectedItem is null || !FavoriteGroups.Items.OfType<ChartFavoriteGroup>().SequenceEqual(groups))
                {
                    ShowFavoriteGroupOptions(groups, groups.Length == 0 ? "Нет списков." : null);
                    FavoriteGroups.SelectedItem = groups.FirstOrDefault(group => group.Id == selectedId) ?? groups.FirstOrDefault();
                }
            }

            if (showInstruments)
            {
                var groupId = (FavoriteGroups.SelectedItem as ChartFavoriteGroup)?.Id ?? defaultGroupId;
                var favorites = await source.GetChartFavoritesAsync(groupId, request.Token);
                request.Token.ThrowIfCancellationRequested();
                ShowInstrumentOptions(favorites, favorites.Length == 0 ? "Список пуст." : null);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (BrokerRequestException error)
        {
            if (request.IsCancellationRequested) return;
            if (FavoriteGroups.SelectedItem is null)
                ShowFavoriteGroupOptions([], BrokerMessage(error, "Списки недоступны."));
            if (showInstruments)
                ShowInstrumentOptions([], BrokerMessage(error, "Не удалось загрузить избранное."));
        }
        finally
        {
            if (ReferenceEquals(_favorites, request)) _favorites = null;
        }
    }

    private void ShowFavoriteGroupOptions(ChartFavoriteGroup[] groups, string? status)
    {
        object[] items = status is null
            ? [FavoriteGroupCaption(FavoritesHeading), .. groups]
            : [FavoriteGroupCaption(FavoritesHeading), FavoriteGroupCaption(status)];
        FavoriteGroups.ItemsSource = items;
    }

    private static ComboBoxItem FavoriteGroupCaption(string text) => new()
    {
        Content = new TextBlock { Text = text, Classes = { "portfolioCaption" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
        IsEnabled = false,
        Focusable = false
    };

    private void ShowInstrumentOptions(ChartInstrument[] matches, string? status = null)
    {
        _instrumentMatches = matches;
        InstrumentStatus.Text = status;
        InstrumentStatus.IsVisible = status is not null;
        UpdateInstrumentOptions();
    }

    private void UpdateInstrumentOptions()
    {
        InstrumentOptions.ItemsSource = ChartInstrument.SearchRows(SelectedInstrument, _singlePosition, _instrumentMatches);
        InstrumentOptions.SelectedIndex = -1;
        if (InstrumentOptions.ItemCount > 0) InstrumentOptions.ScrollIntoView(0);
    }

    private async Task SearchAsync(string query)
    {
        if (_source is not { } source) return;
        using var search = new CancellationTokenSource();
        _search = search;
        ShowInstrumentOptions([], "Ищем инструменты…");
        try
        {
            await Task.Delay(160, search.Token);
            var matches = await source.FindChartInstrumentsAsync(query, search.Token);
            search.Token.ThrowIfCancellationRequested();
            ShowInstrumentOptions(matches, matches.Length == 0 ? "Инструменты не найдены." : null);
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        catch (BrokerRequestException error)
        {
            if (!search.IsCancellationRequested)
                ShowInstrumentOptions([], BrokerMessage(error, "Не удалось найти инструменты."));
        }
        finally
        {
            if (ReferenceEquals(_search, search)) _search = null;
        }
    }

    private async void PickInstrument(object? sender, TappedEventArgs e)
    {
        if (e.Source is Avalonia.Visual visual &&
            visual.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.Content is ChartInstrument instrument)
            await SelectInstrumentAsync(instrument);
    }

    private async Task SelectInstrumentAsync(ChartInstrument instrument)
    {
        _initialLookup?.Cancel();
        _seeded = true;
        var changed = SelectedInstrument?.Id != instrument.Id;
        SelectedInstrument = instrument;
        InstrumentPopup.IsOpen = false;
        if (_trend is not null)
        {
            try { _settings?.SaveTrendInstrument(instrument); }
            catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
            {
                if (changed) await LoadChartAsync();
                if (SelectedInstrument == instrument) ChartStatus.Text = "Не удалось сохранить выбранный инструмент.";
                return;
            }
        }
        if (changed) await LoadChartAsync();
    }

    private async void ChangeChart(object? sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, Timeframes)) await LoadChartAsync();
    }
    private async void Refresh(object? sender, RoutedEventArgs e) =>
        await LoadChartAsync(keepPlot: _trend is not null && _plot is not null, refresh: true);

    private Task UpdateInstrumentTitleAsync(int revision, ChartInstrument? instrument) =>
        ChartView.InvokeScript($"window.setInstrumentTitle({revision}, {JsonSerializer.Serialize(instrument?.DisplayName ?? "")})");

    private async Task LoadChartAsync(bool keepPlot = false, bool refresh = false)
    {
        _load?.Cancel();
        _live?.Cancel();
        StopTrend();
        using var load = new CancellationTokenSource();
        _load = load;
        var revision = ++_revision;
        if (!keepPlot) _plot = null;
        var instrument = SelectedInstrument;
        var option = Timeframes.SelectedItem as TimeframeOption;
        RefreshChart.IsEnabled = false;
        var loading = _source is not null && instrument is not null && option is not null;
        SetChartLoading(loading);
        if (loading) ChartStatus.Text = "Загружаем свечи…";
        try
        {
            if (_webReady.Task.IsCompletedSuccessfully)
            {
                if (!keepPlot) await ChartView.InvokeScript($"window.setCandles({revision}, [], false)");
                load.Token.ThrowIfCancellationRequested();
                await UpdateInstrumentTitleAsync(revision, instrument);
            }
            load.Token.ThrowIfCancellationRequested();
            await UpdatePositionMarkerAsync();
            load.Token.ThrowIfCancellationRequested();
            if (_source is null || instrument is null || option is null) return;

            var source = _source;
            var status = $"{instrument.Ticker} · {option.Label} · Т‑Инвестиции · МСК";
            if (_trend is not null)
            {
                await StartTrendAsync(source, instrument, option.Value, status, keepPlot, refresh, load.Token);
                load.Token.ThrowIfCancellationRequested();
                if (_loaded) _ = WatchCandlesAsync(source, instrument, option.Value, revision, status);
                return;
            }
            var rows = await source.GetChartCandlesAsync(instrument.Id, option.Value, load.Token);
            load.Token.ThrowIfCancellationRequested();
            await _webReady.Task.WaitAsync(TimeSpan.FromSeconds(8), load.Token);
            load.Token.ThrowIfCancellationRequested();
            await ShowSnapshotAsync(rows, option.Value, revision, keepPlot, status, load.Token);
            if (!load.IsCancellationRequested && _loaded)
                _ = WatchCandlesAsync(source, instrument, option.Value, revision, status);
        }
        catch (OperationCanceledException) { }
        catch (BrokerRequestException error)
        {
            if (!load.IsCancellationRequested) ChartStatus.Text = BrokerMessage(error, "Не удалось загрузить свечи.");
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or NotSupportedException or COMException)
        {
            if (!load.IsCancellationRequested) ChartStatus.Text = "Не удалось отобразить график. Проверьте наличие WebView2.";
        }
        finally
        {
            if (ReferenceEquals(_load, load))
            {
                _load = null;
                SetChartLoading(false);
                RefreshChart.IsEnabled = _source is not null && SelectedInstrument is not null;
            }
        }
    }

    private static bool IsIntraday(ChartTimeframe timeframe) => timeframe is not (ChartTimeframe.Day or ChartTimeframe.Week);

    private static object ToChartRow(ChartCandle row, ChartTimeframe timeframe) => new
    {
        Time = IsIntraday(timeframe) ? (object)row.Time : DateTimeOffset.FromUnixTimeSeconds(row.Time)
            .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        row.Open, row.High, row.Low, row.Close
    };

    private async Task ShowSnapshotAsync(ChartCandle[] rows, ChartTimeframe timeframe, int revision,
        bool preserveRange, string label, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(rows.Select(row => ToChartRow(row, timeframe)), ChartJson);
        var intraday = IsIntraday(timeframe) ? "true" : "false";
        var preserve = preserveRange ? "true" : "false";
        var plot = $"(window.setCandles({revision}, {json}, {intraday}, {preserve}), true)";
        var status = rows.Length == 0 ? "За этот период свечей нет." : label;
        _plot = (plot, status);
        await DrawPlotAsync(plot);
        cancellation.ThrowIfCancellationRequested();
        ChartStatus.Text = status;
    }

    private async Task WatchCandlesAsync(IInstrumentChartData source, ChartInstrument instrument,
        ChartTimeframe timeframe, int revision, string label)
    {
        using var live = new CancellationTokenSource();
        _live = live;
        var token = live.Token;
        var retry = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var throttled = false;
                try
                {
                    if (retry > 0 && _trend is not null)
                    {
                        await SyncTrendAsync();
                    }
                    else if (retry > 0)
                    {
                        var rows = await source.GetChartCandlesAsync(instrument.Id, timeframe, token);
                        await ShowSnapshotAsync(rows, timeframe, revision, preserveRange: true, label, token);
                    }

                    await foreach (var row in source.WatchChartCandlesAsync(instrument.Id, timeframe, token))
                    {
                        token.ThrowIfCancellationRequested();
                        if (_trend is not null && !ReceiveTick(row)) continue;
                        var json = JsonSerializer.Serialize(ToChartRow(row, timeframe), ChartJson);
                        await ChartView.InvokeScript($"window.updateCandle({revision}, {json})");
                        token.ThrowIfCancellationRequested();
                        retry = 0;
                        if (_trend is null) ChartStatus.Text = label;
                    }
                }
                catch (BrokerRequestException error)
                {
                    token.ThrowIfCancellationRequested();
                    throttled = error.Failure == BrokerFailure.Throttled;
                    if (!throttled && error.Failure != BrokerFailure.Unavailable)
                    {
                        ChartStatus.Text = BrokerMessage(error, "Поток свечей недоступен. История остаётся на графике.");
                        return;
                    }
                }
                token.ThrowIfCancellationRequested();
                ChartStatus.Text = $"{label} · переподключаем поток…";
                retry = Math.Min(5, retry + 1);
                await Task.Delay(TimeSpan.FromSeconds(throttled ? 60 : Math.Min(30, 1 << retry)), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or COMException)
        {
            if (!token.IsCancellationRequested) ChartStatus.Text = "Не удалось обновить свечу.";
        }
        finally
        {
            if (ReferenceEquals(_live, live)) _live = null;
        }
    }

    private void SetChartLoading(bool loading)
    {
        ChartSpinner.IsVisible = loading;
        ChartSpinner.Classes.Set("spinning", loading);
    }

    private async Task DrawPlotAsync(string script)
    {
        if (await ChartView.InvokeScript(script) != "true")
            throw new InvalidOperationException("The chart script could not render the candles.");
    }

    private static string BrokerMessage(BrokerRequestException error, string fallback) => error.Failure switch
    {
        BrokerFailure.Unauthorized or BrokerFailure.Forbidden => "Проверьте токен и права на чтение рыночных данных.",
        BrokerFailure.Throttled => "Брокер ограничил частоту запросов. Попробуйте позже.",
        _ => fallback
    };
}
