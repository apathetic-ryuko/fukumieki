using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace Fukumieki;

public sealed partial class InstrumentChartView
{
    private const int InitialTrendBars = 300;
    private sealed class TrendSession(TrendHistory? history, ChartTimeframe frame, string label, int revision)
    {
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly TrendHistory? History = history;
        internal readonly ChartTimeframe Frame = frame;
        internal readonly string Label = label;
        internal readonly int Revision = revision;
        internal ChartCandle[] Rows = [];
        internal ChartCandle? Tick;
        internal long? Correction;
        internal int Generation;
        internal bool Busy;
        internal bool Drawn;
        internal long NextSync;
    }

    private readonly Dictionary<(string, ChartTimeframe), TrendHistory> _histories = [];
    private TrendToolbar? _trend;
    private TrendSession? _session;
    private CandleCache? _disk;
    private CancellationTokenSource? _initialLookup;

    private async Task InitializeTrendInstrumentAsync()
    {
        if (_trend is null || _source is not { } source || _seeded || _initialLookup is { IsCancellationRequested: false }) return;
        using var request = new CancellationTokenSource();
        _initialLookup = request;
        try
        {
            ChartInstrument? instrument = null;
            try { instrument = _settings?.ReadTrendInstrument(); }
            catch (Exception error) when (LocalSettingsStore.IsStorageError(error)) { }
            if (instrument is null)
            {
                ChartStatus.Text = "Ищем BTC — Bitcoin…";
                var matches = await source.FindChartInstrumentsAsync("BTC", request.Token);
                request.Token.ThrowIfCancellationRequested();
                instrument = ChartInstrument.Bitcoin(matches);
            }
            if (instrument is not null) SeedPositions([instrument]);
            else ChartStatus.Text = "BTC — Bitcoin не найден. Выберите инструмент в поиске.";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (BrokerRequestException error)
        {
            if (!request.IsCancellationRequested)
                ChartStatus.Text = BrokerMessage(error, "Не удалось найти BTC — Bitcoin. Выберите инструмент в поиске.");
        }
        finally
        {
            if (ReferenceEquals(_initialLookup, request)) _initialLookup = null;
        }
    }

    private void SyncFavoriteGroup()
    {
        try
        {
            var id = _settings?.ReadChartFavoriteGroup();
            if (id is null || _favoriteGroupId == id) return;
            _favoriteGroupId = id;
            FavoriteGroups.SelectedItem = FavoriteGroups.Items.OfType<ChartFavoriteGroup>().FirstOrDefault(g => g.Id == id);
        }
        catch (Exception e) when (LocalSettingsStore.IsStorageError(e)) { }
    }

    internal void EnableTrend(LocalSettingsStore settings)
    {
        Timeframes.SelectedItem = Options.First(option => option.Value == ChartTimeframe.Day);
        _trend = new TrendToolbar();
        _trend.Initialize(settings);
        ChartToolbar.Children.Add(_trend);
        if (_trend.KeepHistory) _disk = settings.CreateCandleCache();
        _trend.Changed += () =>
        {
            if (_session is null) return;
            _trend.Display(null, "Пересчёт…");
            _ = SyncTrendAsync(recalculate: true);
        };
        _trend.CacheChanged += async () =>
        {
            var enabling = _disk is null && _trend.KeepHistory;
            _disk = _trend.KeepHistory ? settings.CreateCandleCache() : null;
            if (!enabling || _session is not { History: { } history } session) return;
            var disk = _disk!;
            var token = session.Lifetime.Token;
            try { await Task.Run(() => history.PersistAsync(disk, token), token); }
            catch (OperationCanceledException) { }
            catch (Exception e) when (LocalSettingsStore.IsStorageError(e))
            {
                if (!token.IsCancellationRequested) ChartStatus.Text = "Не удалось записать кэш свечей.";
            }
        };
        ChartView.WebMessageReceived += (_, e) =>
        {
            if (_session is { Busy: false, Drawn: true } current && e.Body == $"older:{current.Revision}")
                _ = SyncTrendAsync(older: true);
        };
    }

    private void StopTrend()
    {
        _session?.Lifetime.Cancel();
        _session = null;
        _trend?.Display(null, "");
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private async Task StartTrendAsync(IInstrumentChartData source, ChartInstrument instrument, ChartTimeframe frame,
        string label, bool keepPlot, bool refresh, CancellationToken token)
    {
        TrendHistory? history = null;
        if (source is ITrendCandleSource ranged)
        {
            var key = (instrument.Id, frame);
            if (!_histories.TryGetValue(key, out history))
                _histories[key] = history = new TrendHistory(ranged, instrument.Id, frame);
        }
        var session = _session = new(history, frame, label, _revision) { Drawn = keepPlot };
        if (history is null) session.Rows = await source.GetChartCandlesAsync(instrument.Id, frame, token);
        else if (!refresh && _trend is not null)
        {
            var target = _trend.Options.Warmup + InitialTrendBars;
            var disk = _disk;
            var cached = await Task.Run(() => history.LoadAsync(Now, target, disk, false, token, cachedOnly: true), token);
            token.ThrowIfCancellationRequested();
            if (cached.Length > 0 && session.Generation == 0)
            {
                session.Rows = cached;
                await SyncTrendAsync(preview: true);
                token.ThrowIfCancellationRequested();
            }
        }
        token.ThrowIfCancellationRequested();
        await SyncTrendAsync(refresh: refresh);
        token.ThrowIfCancellationRequested();
        if (history is not null) _ = CheckClosuresAsync(session, session.Lifetime.Token);
    }

    private async Task CheckClosuresAsync(TrendSession session, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(token))
                if (!session.Busy && (session.Correction.HasValue || Now >= session.NextSync))
                    await SyncTrendAsync();
        }
        catch (OperationCanceledException) { }
    }

    private bool ReceiveTick(ChartCandle row)
    {
        if (_session is not { } session) return false;
        var last = session.Tick ?? session.Rows.LastOrDefault();
        if (last is not null && (last.Time > row.Time || last.Time == row.Time && last.Complete))
        {
            session.Correction = Math.Min(session.Correction ?? row.Time, row.Time);
            return false;
        }
        if (last is not null && last.Time < row.Time) session.NextSync = Now;
        session.Tick = row;
        return true;
    }

    private async Task SyncTrendAsync(bool recalculate = false, bool older = false, bool refresh = false,
        bool preview = false)
    {
        if (_session is not { } session || _trend is null || session.Busy && !recalculate) return;
        var options = _trend.Options;
        var token = session.Lifetime.Token;
        int generation = ++session.Generation;
        bool Current() => !token.IsCancellationRequested && generation == session.Generation;
        session.Busy = true;
        var frame = session.Frame;
        var disk = _disk;
        var now = Now;
        var target = older ? session.Rows.Length + 250 : InitialTrendBars + options.Warmup;
        var previousStart = session.Rows.FirstOrDefault()?.Time ?? long.MaxValue;
        var correction = older || recalculate ? null : session.Correction;
        session.NextSync = now + 60;
        try
        {
            if (!preview && session.History is { } history &&
                (!recalculate || session.Rows.Count(c => c.Complete) < target))
            {
                if (older) ChartStatus.Text = "Загружаем более ранние свечи…";
                if (history.Limited && session.Drawn && !older && !recalculate && !refresh)
                    target = 0;
                try
                {
                    var rows = await Task.Run(() => history.LoadAsync(now, target, disk, refresh, token, correction,
                        extend: older || recalculate), token);
                    if (!Current()) return;
                    if (session.Correction == correction) session.Correction = null;
                    session.Rows = rows;
                    if (session.Tick is { } tick && rows.LastOrDefault() is { } latest &&
                        (latest.Time > tick.Time || latest.Time == tick.Time && latest.Complete)) session.Tick = null;
                }
                catch (BrokerRequestException) when (recalculate && session.Rows.Length > 0)
                {
                    // A deeper warmup failed. Still render the newly selected method on the available bars.
                }
            }

            var snapshot = session.Rows;
            var completed = snapshot.TakeWhile(c => c.Complete).ToArray();
            var points = await Task.Run(() => Trend.Evaluate(completed, options), token);
            if (!Current()) return;
            await _webReady.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            if (!Current()) return;
            var payload = await Task.Run(() => JsonSerializer.Serialize(
                new { rows = snapshot.Select(c => ToChartRow(c, frame)), points, options.Lines, initialBars = InitialTrendBars }, ChartJson), token);
            if (!Current()) return;
            var preserve = session.Drawn ? "true" : "false";
            var intraday = IsIntraday(frame) ? "true" : "false";
            var script = $"(window.setTrend({session.Revision}, {payload}, {intraday}, {preserve}), true)";
            var label = session.Label;
            if (preview) label += " · Локальные данные, обновляем…";
            if (session.History?.StorageError == true) label += " · Кэш недоступен";
            if (snapshot.Length == 0) label += " · Нет свечей";
            else if (completed.Length < options.Warmup) label += " · Короткая история";
            if (older)
            {
                var added = snapshot.TakeWhile(c => c.Time < previousStart).Count();
                label += added == 0 ? " · В запрошенном периоде нет более ранних свечей"
                    : $" · Добавлено свечей слева: {added}";
            }
            _plot = (script, label);
            await DrawPlotAsync(script);
            if (!Current()) return;
            session.Drawn = !preview || snapshot.Length >= InitialTrendBars;
            if (session.Tick is { } live)
                await ChartView.InvokeScript($"window.updateCandle({session.Revision}, {JsonSerializer.Serialize(ToChartRow(live, frame), ChartJson)})");
            if (!Current()) return;
            ChartStatus.Text = label;
            var point = points.LastOrDefault();
            var detail = "Нет закрытых свечей";
            if (point is not null)
            {
                var time = DateTimeOffset.FromUnixTimeSeconds(completed[^1].Time).ToOffset(TimeSpan.FromHours(3));
                int count = points.Reverse().TakeWhile(p => p.State == point.State).Count();
                var duration = point.Direction == 0 ? "" : $" · {count} св.";
                detail = $"{point.Detail}{duration} · {time:dd.MM HH:mm} МСК";
            }
            _trend.Display(point, detail);
            if (snapshot.LastOrDefault() is { Complete: false } open && open.Time < TrendHistory.Align(now, frame))
                session.NextSync = now + 30;
            else if (session.NextSync > Now)
                session.NextSync = TrendHistory.Align(now, frame) + TrendHistory.Interval(frame) + 2;
        }
        catch (OperationCanceledException) { }
        catch (BrokerRequestException error)
        {
            if (Current()) ChartStatus.Text = BrokerMessage(error, "Не удалось обновить историю. Данные могут устареть.");
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or NotSupportedException or COMException)
        {
            if (Current()) ChartStatus.Text = "Не удалось обновить график. Проверьте WebView2.";
        }
        finally
        {
            if (Current()) session.Busy = false;
        }
    }
}
