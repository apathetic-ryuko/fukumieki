using System;
using System.Collections.Generic;
using System.Linq;

namespace Fukumieki;

internal sealed class TrailingStopTracker(int trigger, int protection)
{
    private sealed record Peak(decimal Units, PortfolioAmount Entry, decimal Move);
    private readonly Dictionary<string, Peak> _peaks = new(StringComparer.Ordinal);

    internal bool Uses(int triggerPercent, int protectionPercent) =>
        trigger == triggerPercent && protection == protectionPercent;

    // Observe the entire portfolio even while another instrument's order is in flight.
    internal void Observe(ILookup<string?, PortfolioPosition> open)
    {
        foreach (var id in _peaks.Keys.ToArray())
            if (!open.Contains(id)) _peaks.Remove(id);

        foreach (var group in open)
        {
            if (group.Key is not { Length: > 0 } id) continue;
            if (group.Count() != 1)
            {
                _peaks.Remove(id);
                continue;
            }

            var position = group.First();
            if (position.Amount is not { } units || units == 0) continue;
            var average = position.Average;
            if (_peaks.TryGetValue(id, out var peak))
            {
                if (Math.Sign(peak.Units) != Math.Sign(units) || Math.Abs(units) > Math.Abs(peak.Units) ||
                    (average.HasValue && peak.Entry != average))
                {
                    _peaks.Remove(id);
                    peak = null;
                }
                else if (units != peak.Units)
                {
                    // A partial exit leaves the price extreme unchanged.
                    peak = _peaks[id] = peak with { Units = units };
                }
            }
            if (average is not { Value: > 0 } entry || Move(position, entry, units) is not (> 0 and var move)) continue;
            if (peak is null ? move * 100 >= entry.Value * trigger : move > peak.Move)
                _peaks[id] = new Peak(units, entry, move);
        }
    }

    private static decimal? Move(PortfolioPosition position, PortfolioAmount entry, decimal units) =>
        position.Last is { Value: > 0 } price && price.Unit == entry.Unit
            ? Math.Sign(units) * (price.Value - entry.Value) : null;

    internal bool? IsTriggered(PortfolioPosition position)
    {
        if (position.ChartInstrument?.Id is not { } id || !_peaks.TryGetValue(id, out var peak)) return false;
        if (position.Amount != peak.Units || position.Average != peak.Entry ||
            Move(position, peak.Entry, peak.Units) is not { } current) return null;

        // Even at 100% protection the price must retreat from the high first.
        return current < peak.Move && current * 100 <= peak.Move * protection;
    }
}
