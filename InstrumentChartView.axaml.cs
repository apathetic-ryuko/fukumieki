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

namespace Fukumieki;

public sealed partial class InstrumentChartView : UserControl
{
    private sealed record TimeframeOption(string Label, ChartTimeframe Value)
    {
        public override string ToString() => Label;
    }

    private static readonly TimeframeOption[] Options =
    [
        new("1m", ChartTimeframe.Minute), new("5m", ChartTimeframe.FiveMinutes),
        new("1h", ChartTimeframe.Hour), new("4h", ChartTimeframe.FourHours),
        new("1d", ChartTimeframe.Day), new("1w", ChartTimeframe.Week)
    ];
    private static readonly JsonSerializerOptions ChartJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private TaskCompletionSource _webReady = NewReadySource();
    private IInstrumentChartData? _source;
    private CancellationTokenSource? _search;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _live;
    private int _revision;
    private bool _seeded;
    private bool _loaded;
    private (string Script, string Status)? _plot;
    private IReadOnlyList<PortfolioPosition> _portfolioPositions = [];
    private ChartPositionMarker? _shownPosition;
    private int _positionRevision;

    public InstrumentChartView()
    {
        InitializeComponent();
        Timeframes.ItemsSource = Options;
        Timeframes.SelectedIndex = 1;
        SearchButton.IsEnabled = Instruments.IsEnabled = false;
        Instruments.AddHandler(KeyDownEvent, SearchOnEnter, RoutingStrategies.Tunnel);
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
            if (Instruments.SelectedItem is not null && _load is null) _ = LoadChartAsync(keepPlot: _plot is not null);
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _search?.Cancel();
            _load?.Cancel();
            _load = null;
            _live?.Cancel();
            SetChartLoading(false);
        };
    }

    private static TaskCompletionSource NewReadySource() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void SetSource(IInstrumentChartData? source)
    {
        if (ReferenceEquals(_source, source)) return;
        _search?.Cancel();
        _load?.Cancel();
        _live?.Cancel();
        _source = source;
        _seeded = false;
        _plot = null;
        SetPortfolioPositions([]);
        Instruments.ItemsSource = null;
        Instruments.Text = "";
        SearchButton.IsEnabled = Instruments.IsEnabled = source is not null;
        ChartStatus.Text = source is null ? "Подключите Т‑Инвестиции для поиска инструментов."
            : "Введите тикер или название инструмента.";
    }

    internal void SeedPositions(ChartInstrument[] instruments)
    {
        if (_source is null || _seeded) return;
        _seeded = true;
        if (instruments.Length == 0) return;
        Instruments.ItemsSource = instruments;
        Instruments.SelectedIndex = 0;
    }

    internal ChartInstrument? SelectedInstrument => Instruments.SelectedItem as ChartInstrument;
    internal bool NeedsInitialInstrument => _source is not null && !_seeded;

    internal void SetPortfolioPositions(IReadOnlyList<PortfolioPosition> positions)
    {
        _portfolioPositions = positions;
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

    private async void Search(object? sender, RoutedEventArgs e) => await SearchAsync();

    private async void SearchOnEnter(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Instruments.IsDropDownOpen) return;
        e.Handled = true;
        await SearchAsync();
    }

    private async Task SearchAsync()
    {
        var query = Instruments.Text?.Trim();
        if (SelectedInstrument is { } selected && query == selected.ToString()) query = selected.Ticker;
        if (_source is null || string.IsNullOrEmpty(query)) return;
        _seeded = true;
        _search?.Cancel();
        using var search = new CancellationTokenSource();
        _search = search;
        ChartStatus.Text = "Ищем инструменты…";
        try
        {
            var matches = await _source.FindChartInstrumentsAsync(query, search.Token);
            search.Token.ThrowIfCancellationRequested();
            if (matches.Length > 0)
            {
                Instruments.ItemsSource = matches;
                Instruments.SelectedIndex = 0;
            }
            else ChartStatus.Text = "Инструменты не найдены.";
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        catch (BrokerRequestException error)
        {
            if (!search.IsCancellationRequested) ChartStatus.Text = BrokerMessage(error, "Не удалось найти инструменты.");
        }
        finally
        {
            if (ReferenceEquals(_search, search)) _search = null;
        }
    }

    private async void ChangeChart(object? sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, Instruments) || ReferenceEquals(e.Source, Timeframes))
            await LoadChartAsync();
    }

    private async void Refresh(object? sender, RoutedEventArgs e) => await LoadChartAsync();

    private Task UpdateInstrumentTitleAsync(int revision, ChartInstrument? instrument) =>
        ChartView.InvokeScript($"window.setInstrumentTitle({revision}, {JsonSerializer.Serialize(instrument?.DisplayName ?? "")})");

    private async Task LoadChartAsync(bool keepPlot = false)
    {
        _load?.Cancel();
        _live?.Cancel();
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
            var rows = await source.GetChartCandlesAsync(instrument.Id, option.Value, load.Token);
            load.Token.ThrowIfCancellationRequested();
            await _webReady.Task.WaitAsync(TimeSpan.FromSeconds(8), load.Token);
            load.Token.ThrowIfCancellationRequested();
            var status = $"{instrument.Ticker} · {option.Label} · Т‑Инвестиции · МСК";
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
                RefreshChart.IsEnabled = _source is not null && Instruments.SelectedItem is not null;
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
                    if (retry > 0)
                    {
                        var rows = await source.GetChartCandlesAsync(instrument.Id, timeframe, token);
                        await ShowSnapshotAsync(rows, timeframe, revision, preserveRange: true, label, token);
                    }

                    await foreach (var row in source.WatchChartCandlesAsync(instrument.Id, timeframe, token))
                    {
                        token.ThrowIfCancellationRequested();
                        var json = JsonSerializer.Serialize(ToChartRow(row, timeframe), ChartJson);
                        await ChartView.InvokeScript($"window.updateCandle({revision}, {json})");
                        token.ThrowIfCancellationRequested();
                        retry = 0;
                        ChartStatus.Text = label;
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
