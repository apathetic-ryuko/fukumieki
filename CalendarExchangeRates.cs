using System;
using System.Threading;
using System.Threading.Tasks;

namespace Fukumieki;

internal sealed record UsdRate(decimal Rubles, DateOnly Day, DateTimeOffset FuturesQuoteTime);

internal static class CalendarExchangeRates
{
    internal static async Task<UsdRate> GetCurrentUsdAsync(IPortfolioBroker broker, CancellationToken cancellation)
    {
        try
        {
            if (await broker.GetIndicativeUsdRateAsync(cancellation).ConfigureAwait(false) is { Rubles: > 0 } quote) return quote;
        }
        catch (BrokerRequestException error)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new TradeCalendarException("Не удалось получить котировку USDRUBF из Т‑API.", error);
        }

        cancellation.ThrowIfCancellationRequested();
        throw new TradeCalendarException("Котировка USDRUBF в Т‑API недоступна.");
    }

    internal static async Task<decimal> RublesPerUnitAsync(IPortfolioBroker? broker, string currency,
        DateOnly day, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (currency.Equals("rub", StringComparison.OrdinalIgnoreCase) || currency == "₽") return 1m;

        if (broker is not null && currency.Equals("USD", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var quote = await broker.GetUsdRateForDayAsync(day, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (quote is { Rubles: > 0 } && quote.Day <= day) return quote.Rubles;
            }
            catch (BrokerRequestException error)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new TradeCalendarException($"Не удалось получить курс USD/RUB из Т‑API за {day:dd.MM.yyyy}.", error);
            }
        }
        throw new TradeCalendarException($"Курс {currency.ToUpperInvariant()} к рублю из Т‑API за {day:dd.MM.yyyy} недоступен.");
    }
}
