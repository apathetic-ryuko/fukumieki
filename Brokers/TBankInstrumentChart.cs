using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Tinkoff.InvestApi.V1;

namespace Fukumieki;

internal sealed partial class TBankPortfolio : IInstrumentChartData, IChartFavoritesData
{
    public async Task<ChartFavoriteGroup[]> GetChartFavoriteGroupsAsync(CancellationToken cancellation)
    {
        try
        {
            var response = await _client.Instruments.GetFavoriteGroupsAsync(new GetFavoriteGroupsRequest(),
                deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            return response.Groups.Select(row => new ChartFavoriteGroup(row.GroupId,
                First(row.GroupName) ?? "Избранное")).ToArray();
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
    }

    public async Task<ChartInstrument[]> GetChartFavoritesAsync(string groupId, CancellationToken cancellation)
    {
        try
        {
            var response = await _client.Instruments.GetFavoritesAsync(new GetFavoritesRequest { GroupId = groupId },
                deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            return response.FavoriteInstruments
                .Select(row => new ChartInstrument(First(row.Uid, row.Figi) ?? "",
                    First(row.Ticker, row.Figi, row.Uid) ?? "", row.Name, row.ClassCode))
                .Where(row => row.Id.Length > 0)
                .DistinctBy(row => row.Id)
                .ToArray();
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
    }

    public async Task<ChartInstrument[]> FindChartInstrumentsAsync(string query, CancellationToken cancellation)
    {
        try
        {
            var response = await _client.Instruments.FindInstrumentAsync(new FindInstrumentRequest { Query = query },
                deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            return RankChartInstruments(response.Instruments
                .Select(row => new ChartInstrument(First(row.Uid, row.Figi) ?? "",
                    First(row.Ticker, row.Figi, row.Uid) ?? "", row.Name, row.ClassCode)), query);
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
    }

    internal static ChartInstrument[] RankChartInstruments(IEnumerable<ChartInstrument> instruments, string query) =>
        instruments.Where(row => row.Id.Length > 0)
            .OrderByDescending(row => string.Equals(row.Ticker, query, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(row => string.Equals(row.ClassCode, "TQBR", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(row => row.Id)
            .Take(40)
            .ToArray();

    public async Task<ChartCandle[]> GetChartCandlesAsync(string instrumentId, ChartTimeframe timeframe,
        CancellationToken cancellation)
    {
        var candles = new List<HistoricCandle>();
        try
        {
            foreach (var request in ChartCandleRequests(instrumentId, timeframe, _clock.GetUtcNow()))
            {
                var response = await _client.MarketData.GetCandlesAsync(request, deadline: Deadline(),
                    cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
                candles.AddRange(response.Candles);
            }
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
        return ReadChartCandles(candles);
    }

    internal static IEnumerable<GetCandlesRequest> ChartCandleRequests(string id, ChartTimeframe timeframe,
        DateTimeOffset now)
    {
        var (interval, days, batchDays) = timeframe switch
        {
            ChartTimeframe.Minute => (CandleInterval._1Min, 4, 1),
            ChartTimeframe.FiveMinutes => (CandleInterval._5Min, 7, 7),
            ChartTimeframe.Hour => (CandleInterval.Hour, 30, 30),
            ChartTimeframe.FourHours => (CandleInterval._4Hour, 60, 60),
            ChartTimeframe.Day => (CandleInterval.Day, 365, 365),
            ChartTimeframe.Week => (CandleInterval.Week, 365 * 3, 365 * 3),
            _ => throw new ArgumentOutOfRangeException(nameof(timeframe))
        };
        for (var daysLeft = days; daysLeft > 0; daysLeft -= batchDays)
        {
            yield return new GetCandlesRequest
            {
                InstrumentId = id,
                Interval = interval,
                From = Timestamp.FromDateTimeOffset(now.AddDays(-daysLeft)),
                To = Timestamp.FromDateTimeOffset(now.AddDays(batchDays - daysLeft))
            };
        }
    }

    internal static ChartCandle[] ReadChartCandles(IEnumerable<HistoricCandle> candles) =>
        candles.Where(row => row is { Time: not null, Open: not null, High: not null, Low: not null, Close: not null })
            .Select(row => new ChartCandle(row.Time.Seconds, Number(row.Open)!.Value, Number(row.High)!.Value,
                Number(row.Low)!.Value, Number(row.Close)!.Value))
            .GroupBy(row => row.Time)
            .Select(group => group.Last())
            .OrderBy(row => row.Time)
            .ToArray();

    public async IAsyncEnumerable<ChartCandle> WatchChartCandlesAsync(string instrumentId, ChartTimeframe timeframe,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        var request = ChartStreamRequest(instrumentId, timeframe);
        using var call = _client.MarketDataStream.MarketDataServerSideStream(request, cancellationToken: cancellation);
        while (true)
        {
            bool next;
            try
            {
                next = await call.ResponseStream.MoveNext(cancellation)
                    .WaitAsync(TimeSpan.FromSeconds(45), cancellation).ConfigureAwait(false);
            }
            catch (RpcException error)
            {
                cancellation.ThrowIfCancellationRequested();
                throw BrokerError(error);
            }
            catch (TimeoutException error)
            {
                throw new BrokerRequestException(BrokerFailure.Unavailable, error);
            }
            if (!next) yield break;

            var message = call.ResponseStream.Current;
            if (message.SubscribeCandlesResponse is { } subscription)
            {
                var failed = subscription.CandlesSubscriptions.FirstOrDefault(row => row.SubscriptionStatus != SubscriptionStatus.Success);
                if (failed is not null)
                {
                    var failure = failed.SubscriptionStatus switch
                    {
                        SubscriptionStatus.LimitIsExceeded or SubscriptionStatus.TooManyRequests => BrokerFailure.Throttled,
                        SubscriptionStatus.InternalError => BrokerFailure.Unavailable,
                        _ => BrokerFailure.Unknown
                    };
                    throw new BrokerRequestException(failure,
                        new InvalidOperationException($"Candle subscription: {failed.SubscriptionStatus}"));
                }
            }
            if (message.Candle is { Time: not null, Open: not null, High: not null, Low: not null, Close: not null } row)
                yield return new ChartCandle(row.Time.Seconds, Number(row.Open)!.Value, Number(row.High)!.Value,
                    Number(row.Low)!.Value, Number(row.Close)!.Value);
        }
    }

    internal static MarketDataServerSideStreamRequest ChartStreamRequest(string id, ChartTimeframe timeframe)
    {
        var interval = timeframe switch
        {
            ChartTimeframe.Minute => SubscriptionInterval.OneMinute,
            ChartTimeframe.FiveMinutes => SubscriptionInterval.FiveMinutes,
            ChartTimeframe.Hour => SubscriptionInterval.OneHour,
            ChartTimeframe.FourHours => SubscriptionInterval._4Hour,
            ChartTimeframe.Day => SubscriptionInterval.OneDay,
            ChartTimeframe.Week => SubscriptionInterval.Week,
            _ => throw new ArgumentOutOfRangeException(nameof(timeframe))
        };
        return new MarketDataServerSideStreamRequest
        {
            PingSettings = new PingDelaySettings { PingDelayMs = 15000 },
            SubscribeCandlesRequest = new SubscribeCandlesRequest
            {
                SubscriptionAction = SubscriptionAction.Subscribe,
                WaitingClose = false,
                Instruments = { new CandleInstrument { InstrumentId = id, Interval = interval } }
            }
        };
    }
}
