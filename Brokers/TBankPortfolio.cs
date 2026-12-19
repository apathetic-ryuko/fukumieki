using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Tinkoff.InvestApi;
using Tinkoff.InvestApi.V1;
using SdkPosition = Tinkoff.InvestApi.V1.PortfolioPosition;

namespace Fukumieki;

internal sealed partial class TBankPortfolio : IPortfolioBroker
{
    private readonly ServiceProvider _services;
    private readonly InvestApiClient _client;
    private readonly OperationsService.OperationsServiceClient _operations;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Instrument> _instruments = new(StringComparer.Ordinal);
    private long _intradayQuotesRetryAfter;

    public TBankPortfolio(string token, TBankTradeHistoryCache tradeHistoryCache)
        : this(token, tradeHistoryCache, TimeProvider.System, null)
    {
    }

    internal TBankPortfolio(string token, TBankTradeHistoryCache tradeHistoryCache, TimeProvider clock,
        OperationsService.OperationsServiceClient? operations)
    {
        _tradeHistoryCache = tradeHistoryCache;
        _clock = clock;
        _services = new ServiceCollection()
            .AddInvestApiClient((_, settings) =>
            {
                settings.AccessToken = token;
                settings.AppName = "Fukumieki";
            })
            .BuildServiceProvider();
        _client = _services.GetRequiredService<InvestApiClient>();
        _operations = operations ?? _client.Operations;
    }

    public void Dispose() => _services.Dispose();

    public async Task<PortfolioAccount[]> GetAccountsAsync(CancellationToken cancellation)
    {
        GetAccountsResponse response;
        try
        {
            response = await _client.Users.GetAccountsAsync(new GetAccountsRequest { Status = AccountStatus.Open },
                deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }

        var accounts = response.Accounts.Where(account =>
            account.Status == AccountStatus.Open &&
            account.Type is AccountType.Tinkoff or AccountType.TinkoffIis &&
            account.AccessLevel != AccessLevel.AccountAccessLevelNoAccess).ToArray();

        var result = new PortfolioAccount[accounts.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, accounts.Length),
            new ParallelOptions { CancellationToken = cancellation, MaxDegreeOfParallelism = 3 },
            async (index, token) =>
            {
                var account = accounts[index];
                PortfolioResponse? portfolio = null;
                try
                {
                    portfolio = await FetchPortfolioAsync(account.Id, token).ConfigureAwait(false);
                }
                catch (RpcException)
                {
                    token.ThrowIfCancellationRequested();
                    // This account remains selectable and will retry when opened.
                }

                var name = string.IsNullOrWhiteSpace(account.Name)
                    ? account.Type == AccountType.TinkoffIis ? $"ИИС · {account.Id}" : $"Брокерский счёт · {account.Id}"
                    : account.Name;
                result[index] = new PortfolioAccount(account.Id, name, Money(portfolio?.TotalAmountPortfolio))
                {
                    OpenedDay = account.OpenedDate is { Seconds: > 0 } opened
                        ? TradeCalendar.MoscowDate(opened.ToDateTimeOffset()) : null
                };
            }).ConfigureAwait(false);
        return result;
    }

    public Task<BrokerPortfolio> GetPortfolioAsync(string accountId, CancellationToken cancellation) =>
        LoadPortfolioAsync(accountId, intraday: false, cancellation);

    public Task<BrokerPortfolio> GetIntradayPortfolioAsync(string accountId, CancellationToken cancellation) =>
        LoadPortfolioAsync(accountId, intraday: true, cancellation);

    private async Task<BrokerPortfolio> LoadPortfolioAsync(string accountId, bool intraday, CancellationToken cancellation)
    {
        try
        {
            var portfolio = await FetchPortfolioAsync(accountId, cancellation).ConfigureAwait(false);
            var positions = portfolio.Positions.Where(position => Number(position.Quantity) != 0m).ToArray();
            var valuation = Money(portfolio.TotalAmountPortfolio);
            if (intraday)
            {
                var mapped = positions.Select(row => MapPosition(row, GetCachedInstrument(row), null)).ToArray();
                var open = mapped.Select((position, index) => (position, index))
                    .Where(row => IntradayEstimate.IsOpenInstrument(row.position)).Take(2).ToArray();
                var quote = open is [var single]
                    ? await GetIntradayQuoteAsync(positions[single.index], single.position, cancellation).ConfigureAwait(false)
                    : null;
                return new BrokerPortfolio(valuation, mapped) { SinglePositionQuote = quote };
            }

            await Parallel.ForEachAsync(positions.DistinctBy(InstrumentKey),
                new ParallelOptions { CancellationToken = cancellation, MaxDegreeOfParallelism = 4 },
                async (position, token) => await CacheInstrumentAsync(position, token).ConfigureAwait(false)).ConfigureAwait(false);
            var prices = await GetFuturesPricesAsync(positions, cancellation).ConfigureAwait(false);
            return new BrokerPortfolio(valuation, positions.Select(position =>
                MapPosition(position, GetCachedInstrument(position), prices.GetValueOrDefault(InstrumentKey(position)))).ToArray());
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
    }

    public async Task<UsdRate?> GetIndicativeUsdRateAsync(CancellationToken cancellation)
    {
        var request = new GetLastPricesRequest { InstrumentStatus = InstrumentStatus.All };
        request.InstrumentId.Add("USDRUBF_SPBFUT");
        try
        {
            var response = await _client.MarketData.GetLastPricesAsync(request, deadline: Deadline(),
                cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            return ReadUsdFutureQuote(response.LastPrices, DateTimeOffset.UtcNow);
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
    }

    internal static UsdRate? ReadUsdFutureQuote(IEnumerable<LastPrice> quotes, DateTimeOffset now)
    {
        var earliest = now.AddDays(-7);
        foreach (var quote in quotes.OrderByDescending(quote => quote.Time?.ToDateTimeOffset()))
        {
            if (quote.Time?.ToDateTimeOffset() is { } time && time >= earliest && time <= now &&
                Number(quote.Price) is > 0m and var rubles)
            {
                // USDRUBF is quoted in RUB per USD. The 1000 USD contract size only affects the contract value.
                return new UsdRate(rubles, TradeCalendar.MoscowDate(time), time);
            }
        }

        return null;
    }

    private Task<PortfolioResponse> FetchPortfolioAsync(string accountId, CancellationToken cancellation) =>
        _operations.GetPortfolioAsync(new PortfolioRequest
        {
            AccountId = accountId,
            Currency = PortfolioRequest.Types.CurrencyRequest.Rub
        }, deadline: Deadline(), cancellationToken: cancellation).ResponseAsync;

    private async Task<PositionQuote?> GetIntradayQuoteAsync(SdkPosition source, PortfolioPosition position,
        CancellationToken cancellation)
    {
        var id = InstrumentKey(source);
        var unit = position.Kind switch
        {
            PortfolioAssetKind.Future => "п.",
            PortfolioAssetKind.NeoAsset => "USD",
            PortfolioAssetKind.Bond => position.Average?.Unit == "п." ? "п." : "% номинала",
            PortfolioAssetKind.Share or PortfolioAssetKind.Fund or PortfolioAssetKind.Option =>
                CurrencyUnit(GetCachedInstrument(source)?.Currency) ?? position.Last?.Unit ?? position.Average?.Unit,
            _ => null
        };
        if (id.Length == 0 || unit is null ||
            _clock.GetUtcNow().UtcTicks < Interlocked.Read(ref _intradayQuotesRetryAfter)) return null;

        var request = new GetLastPricesRequest
        {
            InstrumentStatus = InstrumentStatus.All,
            LastPriceType = position.Kind == PortfolioAssetKind.NeoAsset
                ? LastPriceType.LastPriceUnspecified : LastPriceType.LastPriceExchange
        };
        request.InstrumentId.Add(id);
        try
        {
            var response = await _client.MarketData.GetLastPricesAsync(request, deadline: DateTime.UtcNow.AddSeconds(1),
                cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            return ReadIntradayQuote(response.LastPrices, id, source.Figi, unit);
        }
        catch (RpcException error) when (!cancellation.IsCancellationRequested)
        {
            if (BrokerError(error).Failure == BrokerFailure.Throttled)
                Interlocked.Exchange(ref _intradayQuotesRetryAfter, _clock.GetUtcNow().AddMinutes(1).UtcTicks);
            return null;
        }
    }

    internal static PositionQuote? ReadIntradayQuote(IEnumerable<LastPrice> quotes, string id, string figi, string unit) =>
        quotes.Where(quote => quote.InstrumentUid == id || quote.Figi == id || (figi.Length > 0 && quote.Figi == figi))
            .Where(quote => quote.Time is { Seconds: > 0 } && quote.Price is not null)
            .Select(quote => new PositionQuote(new PortfolioAmount(Number(quote.Price)!.Value, unit), quote.Time.ToDateTimeOffset()))
            .OrderByDescending(quote => quote.Time)
            .FirstOrDefault();

    private async Task CacheInstrumentAsync(SdkPosition position, CancellationToken cancellation)
    {
        var id = InstrumentKey(position);
        if (id.Length == 0 || position.Figi == "RUB000UTSTOM" || _instruments.ContainsKey(id))
        {
            return;
        }

        try
        {
            var response = await _client.Instruments.GetInstrumentByAsync(new InstrumentRequest
            {
                Id = id,
                IdType = position.InstrumentUid.Length > 0 ? InstrumentIdType.Uid : InstrumentIdType.Figi
            }, deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            if (response.Instrument is { } instrument)
            {
                _instruments.TryAdd(id, instrument);
            }
        }
        catch (RpcException) when (!cancellation.IsCancellationRequested)
        {
            // The portfolio still provides identifiers, quantities and prices.
        }
    }

    private async Task<Dictionary<string, Quotation>> GetFuturesPricesAsync(
        IEnumerable<SdkPosition> positions, CancellationToken cancellation)
    {
        var result = new Dictionary<string, Quotation>(StringComparer.Ordinal);
        var ids = positions.Where(position => IsFuture(position, GetCachedInstrument(position)))
            .Select(InstrumentKey).Where(id => id.Length > 0).Distinct().ToArray();
        foreach (var batch in ids.Chunk(100))
        {
            var request = new GetLastPricesRequest();
            request.InstrumentId.AddRange(batch);
            try
            {
                var response = await _client.MarketData.GetLastPricesAsync(request, deadline: Deadline(),
                    cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
                foreach (var price in response.LastPrices.Where(price => price.Price is not null))
                {
                    if (price.InstrumentUid.Length > 0) result[price.InstrumentUid] = price.Price;
                    if (price.Figi.Length > 0) result[price.Figi] = price.Price;
                }
            }
            catch (RpcException) when (!cancellation.IsCancellationRequested)
            {
                // Use the original portfolio prices if market data is unavailable.
            }
        }

        return result;
    }

    private Instrument? GetCachedInstrument(SdkPosition position) =>
        _instruments.GetValueOrDefault(InstrumentKey(position));

    internal static PortfolioPosition MapPosition(SdkPosition position, Instrument? instrument, Quotation? marketPrice)
    {
        var ticker = First(position.Ticker, instrument?.Ticker, position.Figi, position.InstrumentUid) ?? "—";
        var name = First(instrument?.Name, position.Figi == "RUB000UTSTOM" ? "Российский рубль" : null, ticker)!;
        var type = position.Figi == "RUB000UTSTOM"
            ? "currency" : First(position.InstrumentType, instrument?.InstrumentType)?.ToLowerInvariant();
        var isNeo = IsNeo(position, instrument);
        var kind = isNeo ? PortfolioAssetKind.NeoAsset : type switch
        {
            "share" => PortfolioAssetKind.Share,
            "etf" => PortfolioAssetKind.Fund,
            "bond" => PortfolioAssetKind.Bond,
            "future" or "futures" => PortfolioAssetKind.Future,
            "currency" => PortfolioAssetKind.Currency,
            "option" => PortfolioAssetKind.Option,
            _ => PortfolioAssetKind.Unknown
        };

        var average = Money(position.AveragePositionPrice);
        var current = Money(position.CurrentPrice);
        if (kind is PortfolioAssetKind.Future or PortfolioAssetKind.NeoAsset)
        {
            var quoteUnit = isNeo ? "USD" : "п.";
#pragma warning disable CS0612, CS0618 // The portfolio contract still exposes the average entry quote in points here.
            if ((!isNeo || average?.Unit != "USD") && Number(position.AveragePositionPricePt) is { } averageQuote)
            {
                average = new PortfolioAmount(averageQuote, quoteUnit);
            }
#pragma warning restore CS0612, CS0618
            if (Number(marketPrice) is { } lastQuote)
            {
                current = new PortfolioAmount(lastQuote, quoteUnit);
            }
            else if (isNeo && current is { Unit: "п." } pointQuote)
            {
                current = pointQuote with { Unit = "USD" };
            }
        }

        var resultCurrency = CurrencyUnit(instrument?.Currency) ??
            CurrencyUnit(position.CurrentPrice?.Currency) ?? CurrencyUnit(position.AveragePositionPrice?.Currency);
        var profit = Number(position.ExpectedYield) is { } result && resultCurrency is not null
            ? new PortfolioAmount(result, resultCurrency)
            : (PortfolioAmount?)null;

        var id = InstrumentKey(position);
        return new PortfolioPosition(ticker, name, kind, Number(position.Quantity), average, current, profit)
        {
            ChartInstrument = id.Length == 0 ? null
                : new ChartInstrument(id, ticker, name, First(position.ClassCode, instrument?.ClassCode) ?? "")
        };
    }

    private static bool IsFuture(SdkPosition position, Instrument? instrument) =>
        IsNeo(position, instrument) ||
        First(position.InstrumentType, instrument?.InstrumentType)?.ToLowerInvariant() is "future" or "futures";

    private static bool IsNeo(SdkPosition position, Instrument? instrument) =>
        string.Equals(position.ClassCode, "SPBDMFUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(instrument?.ClassCode, "SPBDMFUT", StringComparison.OrdinalIgnoreCase);

    private static string InstrumentKey(SdkPosition position) =>
        position.InstrumentUid.Length > 0 ? position.InstrumentUid : position.Figi;

    private static PortfolioAmount? Money(MoneyValue? money)
    {
        var unit = money?.Currency.ToLowerInvariant() == "pt." ? "п." : CurrencyUnit(money?.Currency);
        return money is not null && unit is not null ? new PortfolioAmount(money.Units + money.Nano / 1_000_000_000m, unit) : null;
    }

    private static string? CurrencyUnit(string? currency) =>
        currency?.Length == 3 && currency.All(char.IsAsciiLetter)
            ? currency.Equals("rub", StringComparison.OrdinalIgnoreCase) ? "₽" : currency.ToUpperInvariant()
            : null;

    private static decimal? Number(Quotation? value) => value is null ? null : value.Units + value.Nano / 1_000_000_000m;
    private static string? First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    private static DateTime Deadline() => DateTime.UtcNow.AddSeconds(8);

    private static BrokerRequestException BrokerError(RpcException error) => new(error.StatusCode switch
    {
        StatusCode.Unauthenticated => BrokerFailure.Unauthorized,
        StatusCode.PermissionDenied => BrokerFailure.Forbidden,
        StatusCode.DeadlineExceeded or StatusCode.Unavailable => BrokerFailure.Unavailable,
        StatusCode.ResourceExhausted => BrokerFailure.Throttled,
        _ => BrokerFailure.Unknown
    }, error);
}
