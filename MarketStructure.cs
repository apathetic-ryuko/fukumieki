using System;

namespace Fukumieki;

internal sealed record Swing(int Index, decimal Price, string Label, string? Warning = null);

internal sealed class MarketStructure(TrendOptions options)
{
    private sealed record Extreme(int Index, decimal Price, decimal Threshold);
    private Extreme? _top, _bottom;
    private Swing? _high, _low;
    private int _leg, _side, _lastProgress, _lastBreak = -1;
    private decimal _progressPrice, _protected;
    private Swing? _failedLevel, _confirmLevel;
    private int _pending, _changedAt;
    private decimal _invalidation;

    private Extreme Candidate(int i, decimal price, decimal atr) =>
        new(i, price, options.Reversal * (options.Percent ? Math.Abs(price) / 100 : atr));

    private Swing? Advance(int i, ChartCandle bar, decimal atr)
    {
        if (_top is null || bar.High > _top.Price) _top = Candidate(i, bar.High, atr);
        if (_bottom is null || bar.Low < _bottom.Price) _bottom = Candidate(i, bar.Low, atr);

        // A new extreme and its rejection on the same OHLC bar have unknown ordering.
        if (_leg >= 0 && _top.Index < i && _top.Price > bar.Close && _top.Price - bar.Close >= _top.Threshold)
        {
            var label = Compare(_top.Price, _high, atr, "H");
            _leg = -1;
            _bottom = Candidate(i, bar.Low, atr);
            return _high = new(_top.Index, _top.Price, label);
        }
        if (_leg <= 0 && _bottom.Index < i && bar.Close > _bottom.Price && bar.Close - _bottom.Price >= _bottom.Threshold)
        {
            var label = Compare(_bottom.Price, _low, atr, "L");
            _leg = 1;
            _top = Candidate(i, bar.High, atr);
            return _low = new(_bottom.Index, _bottom.Price, label);
        }
        return null;
    }

    private static string Compare(decimal price, Swing? previous, decimal atr, string kind) =>
        previous is null ? kind : (Math.Abs(price - previous.Price) <= atr / 10 ? "E" :
            price > previous.Price ? "H" : "L") + kind;

    private void Start(int side, int i, ChartCandle bar, decimal protection)
    {
        _side = side;
        _failedLevel = null;
        _protected = protection;
        _progressPrice = side > 0 ? bar.High : bar.Low;
        _lastProgress = i;
        _lastBreak = -1;
    }

    internal TrendPoint Next(int i, ChartCandle bar, decimal atr, decimal priorAtr)
    {
        var previousLevel = _side > 0 ? _high : _low;
        var pivot = Advance(i, bar, atr);
        if (_high is null || _low is null || _high.Label.Length == 1 || _low.Label.Length == 1)
            return new(TrendState.Unknown, "Формируется структура", Pivot: pivot);

        // Mark the failed swing itself, even if its confirmation bar also breaks protection.
        if (pivot is not null && ((_side > 0 && pivot.Label is "LH" or "LL") ||
                                  (_side < 0 && pivot.Label is "HH" or "HL")))
            pivot = pivot with { Warning = _side > 0 ? "MSS ↓" : "MSS ↑" };

        var detail = $"{_high.Label} · {_low.Label}";
        var buffer = priorAtr / 10;
        bool Breaks(int side, Swing level) => side * (bar.Close - level.Price) > buffer;
        if (_pending != 0)
        {
            if (_pending * (bar.Close - _invalidation) < -buffer || i - _changedAt >= options.StaleBars)
            {
                _pending = 0;
                return new(TrendState.Transition, "Сценарий отменён", Pivot: pivot);
            }
            // A pullback inside the reversal impulse cannot bring the Confirm level closer.
            var impulse = _pending > 0 ? _high : _low;
            if (impulse.Index >= _changedAt &&
                (_confirmLevel is null || _pending * (impulse.Price - _confirmLevel.Price) > 0))
                _confirmLevel = impulse;
            if (_confirmLevel is not null && Breaks(_pending, _confirmLevel))
            {
                Start(_pending, i, bar, _pending > 0 ? _low.Price : _high.Price);
                _lastBreak = impulse.Index;
                _pending = 0;
                return new(Trend.State(_side, false), detail, Event: _side > 0 ? "Confirm ↑" : "Confirm ↓", Pivot: pivot);
            }
            return new(TrendState.Transition, "Ожидаем Confirm " + (_pending > 0 ? "↑" : "↓"), Pivot: pivot);
        }

        if (_side != 0 && _side * (bar.Close - _protected) < -buffer)
        {
            _pending = -_side;
            _confirmLevel = null;
            _changedAt = i;
            _invalidation = (_failedLevel ?? (_side > 0 ? _high : _low)).Price;
            _failedLevel = null;
            _side = 0;
            var change = _pending > 0 ? "CHoCH ↑" : "CHoCH ↓";
            return new(TrendState.Transition, change, Event: change, Pivot: pivot);
        }

        // Keep the original continuation and protection levels across repeated warnings.
        string? breakout = pivot?.Warning;
        if (breakout is not null && _failedLevel is null)
            _failedLevel = previousLevel;
        int direction = _failedLevel is not null ? _side : (_high.Label, _low.Label) switch
        {
            ("HH", "HL") => 1,
            ("LH", "LL") => -1,
            _ when _side == 1 && _lastBreak == _high.Index => 1,
            _ when _side == -1 && _lastBreak == _low.Index => -1,
            _ => 0
        };
        var protection = direction > 0 ? _low.Price : _high.Price;
        if (direction == 0 || (_failedLevel is null && direction * (bar.Close - protection) < -buffer))
        {
            _side = 0;
            return new(TrendState.Flat, detail, Pivot: pivot);
        }
        if (_side != direction) Start(direction, i, bar, protection);
        var extreme = _side > 0 ? bar.High : bar.Low;
        if (_side * (extreme - _progressPrice) > 0)
        {
            _lastProgress = i;
            _progressPrice = extreme;
        }
        var level = _failedLevel ?? (_side > 0 ? _high : _low);
        Swing? brokenLevel = null;
        if (_lastBreak != level.Index && Breaks(_side, level))
        {
            brokenLevel = level;
            _lastBreak = (_side > 0 ? _high : _low).Index;
            _failedLevel = null;
            _protected = protection;
            breakout = _side > 0 ? "BoS ↑" : "BoS ↓";
        }
        var stale = i - _lastProgress >= options.StaleBars;
        return new(stale ? TrendState.Flat : Trend.State(_side, false),
            stale ? "Нет новых экстремумов" : detail, Event: breakout, Pivot: pivot, BrokenLevel: brokenLevel);
    }
}
