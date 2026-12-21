using System;
using System.Collections.Generic;

namespace Fukumieki;

internal enum TrendMethod { Price, Cross, Adx, Structure }
internal enum TrendState { Unknown, Flat, Transition, Up, Down }

internal sealed record TrendOptions(TrendMethod Method = TrendMethod.Price, int Period = 200,
    int Fast = 20, int Slow = 50, int EfficiencyPeriod = 40, int Profile = 4,
    bool FilterJump = true, int AdxPeriod = 14, int AdxStart = 25, int AdxEnd = 20,
    decimal Reversal = 2, bool Percent = false, int StaleBars = 20, bool Lines = true,
    int PriceProfile = 0)
{
    internal bool Valid => Enum.IsDefined(Method) && Period is >= 2 and <= 500 &&
        Fast >= 2 && Fast < Slow && Slow <= 500 && EfficiencyPeriod is >= 2 and <= 100 &&
        Profile is >= 0 and <= 4 && PriceProfile is >= 0 and <= 4 && AdxPeriod is >= 2 and <= 100 &&
        AdxEnd >= 1 && AdxEnd < AdxStart && AdxStart <= 100 &&
        Reversal is >= 0.1m and <= 50 && StaleBars is >= 2 and <= 200;

    internal int ActiveProfile => Method == TrendMethod.Price ? PriceProfile : Profile;
    internal decimal Entry => ActiveProfile == 4 ? 0.40m : 0.25m + ActiveProfile * 0.10m;
    internal decimal Hold => ActiveProfile == 4 ? 0.15m : Entry - 0.15m;
    internal int Warmup => Method switch
    {
        TrendMethod.Price => Math.Max(4 * Period, ActiveProfile == 0 ? 15 : EfficiencyPeriod + 15),
        TrendMethod.Cross => Math.Max(4 * Slow, ActiveProfile == 0 ? 15 : EfficiencyPeriod + 15),
        TrendMethod.Adx => 11 * AdxPeriod,
        _ => 250
    };
}

internal sealed record TrendPoint(TrendState State, string Detail, decimal? First = null,
    decimal? Second = null, string? Event = null, Swing? Pivot = null, Swing? BrokenLevel = null)
{
    public int Direction => State == TrendState.Up ? 1 : State == TrendState.Down ? -1 : 0;
    public string Label => State switch
    {
        TrendState.Up => "↑ Растущий",
        TrendState.Down => "↓ Падающий",
        TrendState.Flat => "↔ Боковик",
        TrendState.Transition => "Переход",
        _ => "Мало данных"
    };
}

internal static class Trend
{
    // One forward pass over closed bars. A pivot lives on its confirmation bar.
    internal static TrendPoint[] Evaluate(IReadOnlyList<ChartCandle> bars, TrendOptions options)
    {
        if (!options.Valid) throw new ArgumentOutOfRangeException(nameof(options));
        var result = new TrendPoint[bars.Count];
        var structure = new MarketStructure(options);
        var adxMode = options.Method == TrendMethod.Adx;
        var cross = options.Method == TrendMethod.Cross;
        int n = adxMode ? options.AdxPeriod : 14;
        int period = cross ? options.Slow : options.Period;
        int window = options.EfficiencyPeriod;
        decimal atr = 0, plus = 0, minus = 0, adx = 0, slow = 0, fast = 0, path = 0;
        int side = 0, previous = 0;

        for (int i = 0; i < bars.Count; ++i)
        {
            var bar = bars[i];
            var prior = bars[Math.Max(0, i - 1)];
            var lastAtr = atr;
            if (i > 0)
            {
                var range = Math.Max(bar.High, prior.Close) - Math.Min(bar.Low, prior.Close);
                atr = Wilder(atr, range, i, n);
                if (adxMode)
                {
                    var up = bar.High - prior.High;
                    var down = prior.Low - bar.Low;
                    plus = Wilder(plus, up > down && up > 0 ? up : 0, i, n);
                    minus = Wilder(minus, down > up && down > 0 ? down : 0, i, n);
                    if (i >= n)
                    {
                        var dx = plus + minus == 0 ? 0 : 100 * Math.Abs(plus - minus) / (plus + minus);
                        adx = Wilder(adx, dx, i - n + 1, n);
                    }
                }
            }

            if (options.Method == TrendMethod.Structure)
            {
                result[i] = i < n ? Waiting(i, n + 1) : structure.Next(i, bar, atr, lastAtr);
                continue;
            }

            if (adxMode)
            {
                if (i < 2 * n - 1) { result[i] = Waiting(i, 2 * n); continue; }
                int leader = Math.Sign(plus - minus);
                bool flat = adx < options.AdxEnd || atr == 0;
                if (flat || leader != side) side = 0;
                var signal = !flat && adx >= options.AdxStart ? leader : 0;
                if (signal != 0 && signal == previous) side = signal;
                previous = signal;
                decimal diPlus = atr == 0 ? 0 : 100 * plus / atr;
                decimal diMinus = atr == 0 ? 0 : 100 * minus / atr;
                result[i] = new(State(side, flat), $"ADX {adx:F1} · +DI {diPlus:F1} · −DI {diMinus:F1}");
                continue;
            }

            slow = Ema(slow, bar.Close, i, period);
            if (cross) fast = Ema(fast, bar.Close, i, options.Fast);
            path += Math.Abs(bar.Close - prior.Close);
            if (i > window) path -= Math.Abs(bars[i - window].Close - bars[i - window - 1].Close);
            int required = Math.Max(period, Math.Max(n + 1, options.ActiveProfile == 0 ? 0 : window + 1));
            decimal? line = i + 1 >= period ? slow : null;
            decimal? second = cross && i + 1 >= options.Fast ? fast : null;
            if (i + 1 < required)
            {
                result[i] = Waiting(i, required) with { First = line, Second = second };
                continue;
            }

            var distance = atr == 0 ? 0 : ((cross ? fast : bar.Close) - slow) / atr;
            var move = i >= window ? bar.Close - bars[i - window].Close : 0;
            var efficiency = path == 0 ? 0 : move / path;
            var net = atr == 0 ? 0 : move / atr;
            var filter = options.ActiveProfile != 0;
            bool jump = false;
            if (filter && options.FilterJump)
                for (int j = i - window + 1; j <= i && !jump; j++)
                {
                    var step = bars[j].Close - bars[j - 1].Close;
                    // A long sideways tail can dilute a gap's share of the total path.
                    jump = Math.Abs(step) > path / 2 ||
                        (options.ActiveProfile == 4 && Math.Abs(step) > path / 3 && Math.Abs(move - step) <= atr);
                }

            if (side * distance < (cross ? 0.10m : 0.20m) ||
                filter && (jump || side * efficiency < options.Hold || side * net < 0.5m)) side = 0;
            int candidate = Math.Abs(distance) >= (cross ? 0.25m : 0.50m) ? Math.Sign(distance) : 0;
            if (filter && (jump || candidate * efficiency < options.Entry || candidate * net < 1)) candidate = 0;
            if (candidate != 0 && candidate == previous) side = candidate;
            previous = candidate;
            bool weak = filter ? Math.Abs(efficiency) < options.Hold || Math.Abs(net) < 0.5m
                               : Math.Abs(distance) < (cross ? 0.10m : 0.20m);
            var reason = jump ? "Скачок · " : side == 0 && candidate != 0 ? "1 из 2 · " : "";
            if (filter) reason += $"ER {Math.Abs(efficiency):F2} · ";
            result[i] = new(State(side, weak), $"{reason}{distance:+0.00;-0.00;0} ATR", line, second);
        }
        return result;
    }

    private static decimal Wilder(decimal value, decimal sample, int count, int n) =>
        count <= n ? value + sample / n : value + (sample - value) / n;

    private static decimal Ema(decimal value, decimal close, int index, int n) =>
        index < n ? value + close / n : value + (close - value) * 2 / (n + 1);

    internal static TrendState State(int side, bool flat) => side > 0 ? TrendState.Up :
        side < 0 ? TrendState.Down : flat ? TrendState.Flat : TrendState.Transition;

    private static TrendPoint Waiting(int i, int count) => new(TrendState.Unknown, $"Свечей {i + 1} из {count}");
}
