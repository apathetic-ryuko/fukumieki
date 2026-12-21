using System;
using System.Threading;
using System.Threading.Tasks;

namespace Fukumieki;

internal interface IPortfolioBroker : IDisposable
{
    Task<PortfolioAccount[]> GetAccountsAsync(CancellationToken cancellation);
    Task<BrokerPortfolio> GetPortfolioAsync(string accountId, CancellationToken cancellation);
    Task<BrokerPortfolio> GetIntradayPortfolioAsync(string accountId, CancellationToken cancellation) =>
        GetPortfolioAsync(accountId, cancellation);
    Task<BrokerPortfolio> GetTrailingPortfolioAsync(string accountId, CancellationToken cancellation) =>
        GetIntradayPortfolioAsync(accountId, cancellation);
    Task<decimal> GetDailyProfitAsync(PortfolioAccount account, DateOnly day, CancellationToken cancellation);
    Task<TradeMonth> GetTradeMonthAsync(PortfolioAccount account, DateOnly month, bool refresh, CancellationToken cancellation);
    Task<UsdRate?> GetIndicativeUsdRateAsync(CancellationToken cancellation);
    Task<UsdRate?> GetUsdRateForDayAsync(DateOnly day, CancellationToken cancellation) =>
        Task.FromResult<UsdRate?>(null);
}

internal sealed record BrokerPortfolio(PortfolioAmount? Valuation, PortfolioPosition[] Positions)
{
    public PositionQuote? SinglePositionQuote { get; init; }
}

internal sealed record PositionQuote(PortfolioAmount Price, DateTimeOffset Time);

internal sealed class BrokerCredentials(string? providerId, string token)
{
    public string? ProviderId { get; } = providerId;
    public string Token { get; } = token;
}

internal sealed record BrokerProvider(string Id, string Name, Func<string, LocalSettingsStore, IPortfolioBroker> Connect)
{
    public string AccountKey(string accountId) => $"{Id}:{accountId}";
}

internal static class BrokerProviders
{
    public static readonly BrokerProvider Default = new("tbank", "Т‑Инвестиции",
        (token, settings) => new TBankPortfolio(token, settings.CreateTradeHistoryCache()));
    private static readonly BrokerProvider[] Providers = [Default];

    public static BrokerProvider? Find(string? providerId) =>
        providerId is null ? Default : Array.Find(Providers, provider => provider.Id == providerId);
}

internal enum BrokerFailure
{
    Unknown,
    Unauthorized,
    Forbidden,
    Unavailable,
    Throttled
}

internal sealed class BrokerRequestException(BrokerFailure failure, Exception cause) :
    Exception("The brokerage request failed.", cause)
{
    public BrokerFailure Failure { get; } = failure;
}
