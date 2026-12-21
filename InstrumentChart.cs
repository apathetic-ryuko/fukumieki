using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Fukumieki;

internal enum ChartTimeframe { Minute, FiveMinutes, FifteenMinutes, Hour, FourHours, Day, Week }

internal sealed record ChartInstrument(string Id, string Ticker, string Name, string ClassCode)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name) || Name == Ticker ? Ticker : $"{Ticker} - {Name}";

    internal static ChartInstrument? Bitcoin(IEnumerable<ChartInstrument> matches) =>
        matches.FirstOrDefault(row => row.ClassCode.Length == 0 &&
            row.Ticker.Equals("BTC", StringComparison.OrdinalIgnoreCase) &&
            row.Name.Trim().Equals("Bitcoin", StringComparison.OrdinalIgnoreCase));

    internal static ChartInstrument? SinglePosition(IEnumerable<PortfolioPosition> positions) =>
        positions.Where(IntradayEstimate.IsOpenInstrument).Take(2).ToArray() is [var position]
            ? position.ChartInstrument : null;

    internal static ChartInstrument[] SearchRows(ChartInstrument? current, ChartInstrument? position,
        ChartInstrument[] matches) => new[] { current, position }.OfType<ChartInstrument>()
            .Concat(matches).DistinctBy(row => row.Id).ToArray();

    public override string ToString()
    {
        var symbol = ClassCode.Length == 0 ? Ticker : $"{Ticker} · {ClassCode}";
        return Name == Ticker ? symbol : $"{symbol} — {Name}";
    }
}

internal sealed record ChartCandle(long Time, decimal Open, decimal High, decimal Low, decimal Close,
    bool Complete = true, long Volume = 0);

internal interface ITrendCandleSource
{
    Task<ChartCandle[]> GetRangeAsync(string id, ChartTimeframe frame, long from, long to, CancellationToken token);
}

internal sealed record ChartPositionMarker(decimal Price, bool IsShort, string Quantity)
{
    internal static ChartPositionMarker? Find(string? instrumentId, IEnumerable<PortfolioPosition> positions)
    {
        if (instrumentId is null) return null;

        foreach (var position in positions.Where(row => row.ChartInstrument?.Id == instrumentId))
        {
            if (position.Amount is not { } amount || amount == 0 || position.Average is not { Value: > 0 } average)
                continue;

            var matchesUnits = position.Kind switch
            {
                PortfolioAssetKind.Bond or PortfolioAssetKind.Future => average.Unit == "п.",
                PortfolioAssetKind.NeoAsset => average.Unit == "USD",
                PortfolioAssetKind.Share or PortfolioAssetKind.Fund or PortfolioAssetKind.Option => average.Unit != "п.",
                _ => false
            };
            if (matchesUnits)
                return new(average.Value, amount < 0, Math.Abs(amount).ToString("#,0.#########", PortfolioAmount.Russian));
        }

        return null;
    }
}

internal interface IInstrumentChartData
{
    Task<ChartInstrument[]> FindChartInstrumentsAsync(string query, CancellationToken cancellation);
    Task<ChartCandle[]> GetChartCandlesAsync(string instrumentId, ChartTimeframe timeframe, CancellationToken cancellation);
    IAsyncEnumerable<ChartCandle> WatchChartCandlesAsync(string instrumentId, ChartTimeframe timeframe, CancellationToken cancellation);
}

internal sealed record ChartFavoriteGroup(string Id, string Name);

internal interface IChartFavoritesData
{
    Task<ChartFavoriteGroup[]> GetChartFavoriteGroupsAsync(CancellationToken cancellation);
    Task<ChartInstrument[]> GetChartFavoritesAsync(string groupId, CancellationToken cancellation);
}
