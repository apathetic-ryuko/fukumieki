using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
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
    private readonly InstrumentsService.InstrumentsServiceClient _instrumentService;
    private readonly OrdersService.OrdersServiceClient _orders;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Instrument> _instruments = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _instrumentRetryAfter = new(StringComparer.Ordinal);
    private long _intradayQuotesRetryAfter;
    private const string UsdFutureId = "USDRUBF_SPBFUT";
    private readonly SemaphoreSlim _usdQuoteGate = new(1);
    private readonly ConcurrentDictionary<DateOnly, UsdRate> _historicalUsdRates = new();
    private DateTimeOffset _nextUsdQuote;
    private UsdRate? _cachedUsdQuote;

    public TBankPortfolio(string token, TBankTradeHistoryCache tradeHistoryCache)
        : this(token, tradeHistoryCache, TimeProvider.System, null)
    {
    }

    internal TBankPortfolio(string token, TBankTradeHistoryCache tradeHistoryCache, TimeProvider clock,
        OperationsService.OperationsServiceClient? operations,
        InstrumentsService.InstrumentsServiceClient? instruments = null, OrdersService.OrdersServiceClient? orders = null)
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
        _instrumentService = instruments ?? _client.Instruments;
        _orders = orders ?? _client.Orders;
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

    public Task<BrokerPortfolio> GetTrailingPortfolioAsync(string accountId, CancellationToken cancellation) =>
        LoadPortfolioAsync(accountId, intraday: true, cancellation, trailing: true);

    private async Task<BrokerPortfolio> LoadPortfolioAsync(string accountId, bool intraday, CancellationToken cancellation,
        bool trailing = false)
    {
        try
        {
            var portfolio = await FetchPortfolioAsync(accountId, cancellation).ConfigureAwait(false);
            var positions = portfolio.Positions.Where(position => Number(position.Quantity) != 0m).ToArray();
            var valuation = Money(portfolio.TotalAmountPortfolio);
            if (intraday)
            {
                var mapped = positions.Select(row => MapPosition(row, GetCachedInstrument(row), null)).ToArray();
                var missingCurrency = positions.Where((row, index) => row.ExpectedYield is not null &&
                    IntradayEstimate.IsOpenInstrument(mapped[index]) && mapped[index].Result is null).ToArray();
                if (missingCurrency.Length > 0)
                {
                    await LoadInstrumentMetadataAsync(missingCurrency, cancellation).ConfigureAwait(false);
                    for (var i = 0; i < mapped.Length; i++)
                    {
                        if (mapped[i].Result is null && GetCachedInstrument(positions[i]) is { } instrument)
                            mapped[i] = MapPosition(positions[i], instrument, null);
                    }
                }
                var open = mapped.Select((position, index) => (position, index))
                    .Where(row => IntradayEstimate.IsOpenInstrument(row.position)).Take(2).ToArray();
                var quote = open is [var single]
                    ? await GetIntradayQuoteAsync(positions[single.index], single.position, cancellation).ConfigureAwait(false)
                    : null;
                if (trailing && open is [var only] && quote is not null &&
                    only.position.Average?.Unit == quote.Price.Unit)
                    mapped[only.index] = only.position with { Last = quote.Price };
                else if (trailing && open.Length > 1)
                {
                    var quotes = await GetFuturesPricesAsync(positions, cancellation).ConfigureAwait(false);
                    for (var i = 0; i < mapped.Length; i++)
                    {
                        if (mapped[i].Kind is PortfolioAssetKind.Future or PortfolioAssetKind.NeoAsset &&
                            mapped[i].Average?.Unit == (mapped[i].Kind == PortfolioAssetKind.NeoAsset ? "USD" : "п.") &&
                            quotes.TryGetValue(InstrumentKey(positions[i]), out var last))
                            mapped[i] = MapPosition(positions[i], GetCachedInstrument(positions[i]), last);
                    }
                }
                return new BrokerPortfolio(valuation, mapped) { SinglePositionQuote = quote };
            }

            await LoadInstrumentMetadataAsync(positions, cancellation).ConfigureAwait(false);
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
        await _usdQuoteGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_clock.GetUtcNow() < _nextUsdQuote) return _cachedUsdQuote;

            var request = new GetLastPricesRequest { InstrumentStatus = InstrumentStatus.All };
            request.InstrumentId.Add(UsdFutureId);
            _cachedUsdQuote = null;
            try
            {
                var response = await _client.MarketData.GetLastPricesAsync(request, deadline: Deadline(),
                    cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
                return _cachedUsdQuote = ReadUsdFutureQuote(response.LastPrices, _clock.GetUtcNow());
            }
            finally
            {
                if (!cancellation.IsCancellationRequested) _nextUsdQuote = _clock.GetUtcNow().AddSeconds(15);
            }
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
        finally
        {
            _usdQuoteGate.Release();
        }
    }

    public async Task<UsdRate?> GetUsdRateForDayAsync(DateOnly day, CancellationToken cancellation)
    {
        var today = TradeCalendar.MoscowDate(_clock.GetUtcNow());
        if (day > today) return null;
        if (day == today) return await GetIndicativeUsdRateAsync(cancellation).ConfigureAwait(false);
        if (_historicalUsdRates.TryGetValue(day, out var cached)) return cached;

        var request = new GetCandlesRequest
        {
            InstrumentId = UsdFutureId,
            Interval = CandleInterval.Day,
            From = Timestamp.FromDateTimeOffset(TradeCalendar.Midnight(day.AddDays(-7))),
            To = Timestamp.FromDateTimeOffset(TradeCalendar.Midnight(day.AddDays(1)))
        };
        try
        {
            var response = await _client.MarketData.GetCandlesAsync(request, deadline: Deadline(),
                cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            var rate = ReadHistoricalUsdRate(response.Candles, day);
            if (rate is not null) _historicalUsdRates.TryAdd(day, rate);
            return rate;
        }
        catch (RpcException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw BrokerError(error);
        }
    }

    internal static UsdRate? ReadHistoricalUsdRate(IEnumerable<HistoricCandle> candles, DateOnly day)
    {
        var firstDay = day.AddDays(-7);
        foreach (var candle in candles.OrderByDescending(row => row.Time?.ToDateTimeOffset()))
        {
            if (!candle.IsComplete || candle.Time is not { Seconds: > 0 } time ||
                Number(candle.Close) is not (> 0m and var rubles)) continue;
            var at = time.ToDateTimeOffset();
            var quoteDay = TradeCalendar.MoscowDate(at);
            if (quoteDay >= firstDay && quoteDay <= day) return new UsdRate(rubles, quoteDay, at);
        }
        return null;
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

    private Task LoadInstrumentMetadataAsync(IEnumerable<SdkPosition> positions, CancellationToken cancellation) =>
        Parallel.ForEachAsync(positions.DistinctBy(InstrumentKey),
            new ParallelOptions { CancellationToken = cancellation, MaxDegreeOfParallelism = 4 }, CacheInstrumentAsync);

    private async ValueTask CacheInstrumentAsync(SdkPosition position, CancellationToken cancellation)
    {
        var id = InstrumentKey(position);
        if (id.Length == 0 || position.Figi == "RUB000UTSTOM" ||
            (GetCachedInstrument(position) is { } cached && CurrencyUnit(cached.Currency) is not null))
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var retryAfter = _instrumentRetryAfter.GetOrAdd(id, DateTimeOffset.MinValue);
        if (now < retryAfter || !_instrumentRetryAfter.TryUpdate(id, now.AddSeconds(15), retryAfter)) return;

        try
        {
            var response = await _instrumentService.GetInstrumentByAsync(new InstrumentRequest
            {
                Id = id,
                IdType = position.InstrumentUid.Length > 0 ? InstrumentIdType.Uid : InstrumentIdType.Figi
            }, deadline: Deadline(), cancellationToken: cancellation).ResponseAsync.ConfigureAwait(false);
            if (response.Instrument is { } instrument)
            {
                _instruments[id] = instrument;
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
            var request = new GetLastPricesRequest { InstrumentStatus = InstrumentStatus.All };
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
            if ((!isNeo || average?.Unit != "USD") && Number(position.AveragePositionPricePt) is > 0m and var averageQuote)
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
