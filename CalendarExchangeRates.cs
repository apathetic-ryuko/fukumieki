using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Fukumieki;

internal sealed record UsdRate(decimal Rubles, DateOnly Day, DateTimeOffset? FuturesQuoteTime = null);

internal static class CalendarExchangeRates
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly ConcurrentDictionary<DateOnly, Dictionary<string, decimal>> Rates = new();

    static CalendarExchangeRates() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static async Task<UsdRate> GetCurrentUsdAsync(IPortfolioBroker broker, DateOnly day, CancellationToken cancellation)
    {
        try
        {
            if (await broker.GetIndicativeUsdRateAsync(cancellation).ConfigureAwait(false) is { } quote) return quote;
        }
        catch (BrokerRequestException)
        {
            // The official rate is a fallback when the broker quote is unavailable.
        }

        cancellation.ThrowIfCancellationRequested();
        try
        {
            return new UsdRate(await RublesPerUnitAsync("USD", day, cancellation).ConfigureAwait(false), day);
        }
        catch (TradeCalendarException error)
        {
            throw new TradeCalendarException("Не удалось получить котировку USDRUBF или курс Банка России.", error);
        }
    }

    public static async Task<decimal> RublesPerUnitAsync(string currency, DateOnly day, CancellationToken cancellation)
    {
        if (currency.Equals("rub", StringComparison.OrdinalIgnoreCase) || currency == "₽")
        {
            return 1m;
        }

        if (!Rates.TryGetValue(day, out var rates))
        {
            try
            {
                var date = day.ToString("dd'/'MM'/'yyyy", CultureInfo.InvariantCulture);
                using var response = await Client.GetAsync(
                    $"https://www.cbr.ru/scripts/XML_daily.asp?date_req={date}", cancellation).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                var document = await XDocument.LoadAsync(stream, LoadOptions.None, cancellation).ConfigureAwait(false);
                rates = Parse(document);
                if (rates.Count > 0) Rates.TryAdd(day, rates);
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested &&
                                          error is HttpRequestException or IOException or OperationCanceledException or XmlException)
            {
                throw new TradeCalendarException("Не удалось получить курс Банка России. Попробуйте ещё раз.", error);
            }
        }

        if (rates.TryGetValue(currency, out var rate)) return rate;
        throw new TradeCalendarException($"Курс {currency.ToUpperInvariant()} Банка России за {day:dd.MM.yyyy} недоступен.");
    }

    internal static Dictionary<string, decimal> Parse(XDocument document)
    {
        var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in document.Root?.Elements("Valute") ?? [])
        {
            var code = (string?)item.Element("CharCode");
            if (!string.IsNullOrEmpty(code) &&
                decimal.TryParse((string?)item.Element("Nominal"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var nominal) &&
                decimal.TryParse((string?)item.Element("Value"), NumberStyles.Number, PortfolioAmount.Russian, out var value) &&
                nominal > 0 && value > 0)
            {
                rates[code] = value / nominal;
            }
        }

        return rates;
    }
}
