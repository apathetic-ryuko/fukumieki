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

    public static async Task<IntradayEstimate> FromPortfolioAsync(
        BrokerPortfolio portfolio, DateOnly day, CancellationToken cancellation)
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
            if (item.Result is not { } result || item.Amount is null) return estimate;
            try
            {
                total += result.Value * await CalendarExchangeRates.RublesPerUnitAsync(result.Unit, day, cancellation)
                    .ConfigureAwait(false);
            }
            catch (TradeCalendarException)
            {
                return estimate;
            }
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
    private DateOnly _day;
    private readonly Dictionary<string, decimal> _byAccount = new(StringComparer.Ordinal);

    internal void Observe(string accountKey, DateOnly day, PortfolioAmount? valuation)
    {
        if (day < _day || valuation is not { Value: > 0m } amount ||
            (amount.Unit != "₽" && !string.Equals(amount.Unit, "RUB", StringComparison.OrdinalIgnoreCase))) return;
        if (day != _day)
        {
            _day = day;
            _byAccount.Clear();
        }

        if (amount.Value > _byAccount.GetValueOrDefault(accountKey))
            _byAccount[accountKey] = amount.Value;
    }

    internal decimal? Get(string accountKey, DateOnly day) =>
        day == _day && _byAccount.TryGetValue(accountKey, out var peak) ? peak : null;
}

internal static class IntradayRisk
{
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
