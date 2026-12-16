using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Fukumieki;

internal sealed record IntradayPosition(string Ticker, decimal Quantity, PortfolioAmount? Last, PortfolioAmount? Average)
{
    public decimal? ChangePercent =>
        Average is { Value: > 0 } average && Last is { } current && average.Unit == current.Unit
            ? Math.Sign(Quantity) * (current.Value - average.Value) / average.Value * 100m
            : null;
}

internal sealed record IntradayEstimate(decimal? Unrealized, IntradayPosition? Position)
{
    public static async Task<IntradayEstimate> FromPortfolioAsync(
        BrokerPortfolio portfolio, DateOnly day, CancellationToken cancellation)
    {
        var positions = portfolio.Positions.Where(p => p.Kind != PortfolioAssetKind.Currency && p.Amount != 0m).ToArray();
        IntradayPosition? single = null;
        if (positions is [var position] && position.Amount is { } quantity)
        {
            single = new(position.Ticker, quantity, position.Last, position.Average);
        }

        decimal total = 0;
        foreach (var item in positions)
        {
            if (item.Result is not { } result || item.Amount is null) return new(null, single);
            try
            {
                total += result.Value * await CalendarExchangeRates.RublesPerUnitAsync(result.Unit, day, cancellation)
                    .ConfigureAwait(false);
            }
            catch (TradeCalendarException)
            {
                return new(null, single);
            }
        }
        return new(total, single);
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
