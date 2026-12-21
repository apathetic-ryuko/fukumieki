using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fukumieki;

// Each page covers a continuous prefix [Start, Through), including periods without trades.
// Fixed UTC boundaries let different sessions share even empty pages.
internal sealed record CandlePage(long Start, long Through, ChartCandle[] Rows);

internal sealed class CandleCache(string directory)
{
    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private readonly string _generationFile = directory + ".generation";
    private readonly string? _generation = ReadGeneration(directory + ".generation");
    private static string? ReadGeneration(string path)
    {
        try { return File.Exists(path) ? Convert.ToHexString(File.ReadAllBytes(path)) : ""; }
        catch (Exception e) when (LocalSettingsStore.IsStorageError(e)) { return null; }
    }

    private string FileName(string id, ChartTimeframe frame, long start) =>
        Path.Combine(directory, $"{Hash($"v1/tbank/{id}/{frame}/{start}")}.candles");

    private void Locked(Action action)
    {
        using var mutex = new Mutex(false, $"Fukumieki.Candles.{Hash(Path.GetFullPath(directory))}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("Candle cache busy.");
        }
        catch (AbandonedMutexException) { }
        try { action(); }
        finally { mutex.ReleaseMutex(); }
    }

    internal long Size => Directory.Exists(directory)
        ? new DirectoryInfo(directory).EnumerateFiles("*.candles").Sum(f => f.Length) : 0;

    private static CandlePage? ReadPage(string path, long start, long end)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var page = JsonSerializer.Deserialize<CandlePage>(stream);
            if (page?.Start != start || page.Through < start || page.Through > end || page.Rows is null) return null;
            long previous = start - 1;
            foreach (var row in page.Rows)
            {
                if (row is null || row.Time <= previous || row.Time >= page.Through || !row.Complete) return null;
                previous = row.Time;
            }
            return page;
        }
        catch (JsonException) { return null; }
    }

    internal CandlePage? Read(string id, ChartTimeframe frame, long start, long end)
    {
        return _generation is not null && _generation == ReadGeneration(_generationFile)
            ? ReadPage(FileName(id, frame, start), start, end) : null;
    }

    internal void Save(string id, ChartTimeframe frame, CandlePage page, long end)
    {
        Locked(() =>
        {
            if (_generation is null || _generation != ReadGeneration(_generationFile)) return;
            var path = FileName(id, frame, page.Start);
            if (ReadPage(path, page.Start, end)?.Through > page.Through) return;
            LocalSettingsStore.WriteAtomically(path, file => JsonSerializer.Serialize(file, page));
        });
    }

    internal void Clear() => Locked(() =>
    {
        LocalSettingsStore.WriteAtomically(_generationFile, file => file.Write(Guid.NewGuid().ToByteArray()));
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*.candles"))
            if (Path.GetFileNameWithoutExtension(path) is { Length: 64 } name && name.All(Uri.IsHexDigit))
                File.Delete(path);
    });
}

internal sealed class TrendHistory(ITrendCandleSource source, string id, ChartTimeframe frame)
{
    private readonly Dictionary<long, CandlePage> _pages = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _oldest = long.MaxValue;
    internal bool StorageError { get; private set; }
    internal bool Limited { get; private set; }
    internal static long Interval(ChartTimeframe frame) => frame switch
    {
        ChartTimeframe.Minute => 60, ChartTimeframe.FiveMinutes => 300, ChartTimeframe.FifteenMinutes => 900,
        ChartTimeframe.Hour => 3600,
        ChartTimeframe.FourHours => 14400, ChartTimeframe.Day => 86400, _ => 604800
    };

    internal static long Align(long time, ChartTimeframe frame)
    {
        long offset = frame == ChartTimeframe.Week ? 4 * 86400 : 0;
        return time - (time - offset) % Interval(frame);
    }

    private long PageLength => 86400L * (frame switch
    {
        ChartTimeframe.Minute => 1, ChartTimeframe.FiveMinutes => 7, ChartTimeframe.FifteenMinutes => 21,
        ChartTimeframe.Hour => 28,
        ChartTimeframe.FourHours => 56, ChartTimeframe.Day => 364, _ => 1092
    });

    internal async Task<ChartCandle[]> LoadAsync(long now, int target, CandleCache? disk,
        bool refresh, CancellationToken token, long? correction = null, bool cachedOnly = false,
        bool extend = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            StorageError = false;
            long length = PageLength;
            long start = now - (now - 4 * 86400) % length;
            var pages = new List<CandlePage>();
            int closed = 0, requests = 0;
            while (start >= 0)
            {
                token.ThrowIfCancellationRequested();
                long end = start + length;
                long until = Math.Min(now, end);
                bool persist = false;
                if (!_pages.TryGetValue(start, out var page) && disk is not null)
                {
                    try { page = disk.Read(id, frame, start, end); }
                    catch (Exception e) when (LocalSettingsStore.IsStorageError(e)) { StorageError = true; }
                }
                if (cachedOnly && page is null && pages.Count > 0) break;
                page ??= new(start, start, []);
                var from = refresh ? start : page.Through;
                if (correction >= start && correction < end) from = Math.Min(from, correction.Value);
                if (!cachedOnly && from < until && !(extend && start >= _oldest))
                {
                    var incoming = await source.GetRangeAsync(id, frame, from, until, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var rows = page.Rows.Where(c => c.Time < from).Concat(incoming.Where(c => c.Time >= from && c.Time < until))
                        .GroupBy(c => c.Time).Select(group => group.Last()).OrderBy(c => c.Time).ToArray();
                    long through = rows.FirstOrDefault(c => !c.Complete)?.Time ?? Align(until, frame);
                    page = new(start, through, rows);
                    persist = true;
                    requests++;
                }
                if (!cachedOnly || page.Through > start) _pages[start] = page;
                if (persist && disk is not null)
                {
                    try { SavePage(disk, page); }
                    catch (Exception e) when (LocalSettingsStore.IsStorageError(e)) { StorageError = true; }
                }
                pages.Add(page);
                closed += page.Rows.Count(c => c.Complete);
                if (start <= _oldest && (closed >= target || requests >= 8)) break;
                start -= length;
            }
            if (!cachedOnly)
            {
                _oldest = Math.Min(_oldest, start);
                if (target > 0) Limited = closed < target;
            }
            pages.Reverse();
            return pages.SelectMany(p => p.Rows).ToArray();
        }
        finally { _gate.Release(); }
    }

    private void SavePage(CandleCache disk, CandlePage page)
    {
        if (page.Through <= page.Start) return;
        disk.Save(id, frame, page with { Rows = page.Rows.Where(c => c.Complete && c.Time < page.Through).ToArray() },
            page.Start + PageLength);
    }

    internal async Task PersistAsync(CandleCache disk, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (var page in _pages.Values)
            {
                token.ThrowIfCancellationRequested();
                SavePage(disk, page);
            }
        }
        finally { _gate.Release(); }
    }
}
