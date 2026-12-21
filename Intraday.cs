using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Fukumieki;

internal sealed record IntradayPosition(string Ticker, decimal Quantity, PortfolioAmount? Last, PortfolioAmount? Average)
{
    public string? InstrumentId { get; init; }
    public DateTimeOffset? LastTradeTime { get; init; }

    public decimal? ChangePercent =>
        Average is { Value: > 0 } average && Last is { } current && average.Unit == current.Unit
            ? Math.Sign(Quantity) * (current.Value - average.Value) / average.Value * 100m
            : null;
}

internal sealed record IntradayEstimate(decimal? Unrealized, IntradayPosition? Position)
{
    public int OpenPositionCount { get; init; }

    internal static bool IsOpenInstrument(PortfolioPosition position) =>
        position.Kind != PortfolioAssetKind.Currency && position.Amount != 0m;

    internal static async Task<decimal?> ResultInRublesAsync(PortfolioPosition position, DateOnly day,
        CancellationToken cancellation, IPortfolioBroker? broker = null)
    {
        if (position.Result is not { } result || position.Amount is null) return null;
        try
        {
            return result.Value * await CalendarExchangeRates.RublesPerUnitAsync(broker, result.Unit, day, cancellation)
                .ConfigureAwait(false);
        }
        catch (TradeCalendarException)
        {
            return null;
        }
    }

    public static async Task<IntradayEstimate> FromPortfolioAsync(
        BrokerPortfolio portfolio, DateOnly day, CancellationToken cancellation, IPortfolioBroker? broker = null)
    {
        var positions = portfolio.Positions.Where(IsOpenInstrument).ToArray();
        IntradayPosition? single = null;
        if (positions is [var position] && position.Amount is { } quantity)
        {
            var quote = portfolio.SinglePositionQuote;
            single = new(position.Ticker, quantity, quote?.Price ?? position.Last, position.Average)
            {
                InstrumentId = position.ChartInstrument?.Id,
                LastTradeTime = quote?.Time
            };
        }

        var estimate = new IntradayEstimate(null, single) { OpenPositionCount = positions.Length };
        decimal total = 0;
        foreach (var item in positions)
        {
            var result = await ResultInRublesAsync(item, day, cancellation, broker).ConfigureAwait(false);
            if (result is null) return estimate;
            total += result.Value;
        }
        return estimate with { Unrealized = total };
    }
}

internal enum DailyLossLevel
{
    None,
    Warning,
    LimitReached,
    Fatal
}

internal sealed class IntradayValuationPeaks
{
    private readonly IntradayPeaks _peaks = new();

    internal void Observe(string accountKey, DateOnly day, PortfolioAmount? valuation)
    {
        if (valuation is { } amount &&
            (amount.Unit == "₽" || string.Equals(amount.Unit, "RUB", StringComparison.OrdinalIgnoreCase)))
            _peaks.Observe(accountKey, day, amount.Value);
    }

    internal decimal? Get(string accountKey, DateOnly day) => _peaks.Get(accountKey, day);
}

internal sealed class IntradayPeaks
{
    private DateOnly _day;
    private readonly Dictionary<string, decimal> _byAccount = new(StringComparer.Ordinal);

    internal void Observe(string accountKey, DateOnly day, decimal value)
    {
        if (day < _day || value <= 0m) return;
        if (day != _day)
        {
            _day = day;
            _byAccount.Clear();
        }

        if (value > _byAccount.GetValueOrDefault(accountKey))
            _byAccount[accountKey] = value;
    }

    internal decimal? Get(string accountKey, DateOnly day) =>
        day == _day && _byAccount.TryGetValue(accountKey, out var peak) ? peak : null;
}

internal enum DailyProfitLevel
{
    None,
    Target,
    Protection
}

internal readonly record struct DailyProfitAlert(DailyProfitLevel Level, decimal Percent);

internal static class IntradayRisk
{
    internal static DailyProfitAlert GetDailyProfitAlert(decimal? daily, decimal? unrealized, decimal? peak,
        int target, int protectionPercent)
    {
        if (daily is not { } realized) return default;
        if (peak is > 0m and var maximum && maximum >= target && unrealized is { } open)
        {
            var total = realized + open;
            if (total < maximum && total <= maximum * (protectionPercent / 100m))
            {
                var lost = (maximum - total) / maximum * 100m;
                return new(DailyProfitLevel.Protection, decimal.Round(lost, 2, MidpointRounding.AwayFromZero));
            }
        }

        return realized >= target ? new(DailyProfitLevel.Target, protectionPercent) : default;
    }

    internal static DailyLossLevel GetDailyLossLevel(decimal? daily, decimal? unrealized, int limit,
        decimal? peakValuation, int fatalLossPercent)
    {
        var total = daily + unrealized;
        if (total is not < 0) return DailyLossLevel.None;
        if (peakValuation is > 0m and var peak && total < -peak * (fatalLossPercent / 100m))
            return DailyLossLevel.Fatal;
        if (total <= -limit) return DailyLossLevel.LimitReached;
        return total <= -limit * 0.75m ? DailyLossLevel.Warning : DailyLossLevel.None;
    }
}

internal static class IntradayFormat
{
    public static string Money(decimal amount)
    {
        var whole = decimal.Round(amount, 0, MidpointRounding.AwayFromZero);
        var sign = whole > 0 ? "+" : whole < 0 ? "−" : "";
        var text = Math.Abs(whole) < 100_000_000m
            ? Math.Abs(whole).ToString("N0", PortfolioAmount.Russian)
            : decimal.Round(Math.Abs(amount) / 1_000_000m, 3, MidpointRounding.AwayFromZero)
                .ToString("F3", PortfolioAmount.Russian) + "М";
        return $"{sign}{text}\u00a0₽";
    }

    public static string Price(PortfolioAmount? amount) => amount is { } price
        ? $"{price.Value.ToString("#,0.00#######", PortfolioAmount.Russian)}\u00a0{price.Unit}"
        : "—";

    public static string Percent(decimal? value) => value is { } percent
        ? decimal.Round(percent, 2, MidpointRounding.AwayFromZero)
            .ToString("+0.00;−0.00;0.00", PortfolioAmount.Russian) + "%"
        : "—";
}
