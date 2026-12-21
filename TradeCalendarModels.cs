using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Fukumieki;

internal sealed record TradeExecution(
    string Instrument, string OperationId, string TradeId, DateTimeOffset Time, int Side, decimal Quantity,
    PortfolioAmount Price, PortfolioAmount[] Fees, decimal? PaymentPointValue);

internal sealed record ClosedTrade(DateOnly Day, string Ticker, decimal NetRubles, decimal CommissionRubles);

internal sealed record TradeRealization(int CycleId, TradeExecution Closing, decimal Gross, PortfolioAmount[] Fees);

internal sealed record CalendarCashOperation(DateOnly Day, string Label, decimal NetRubles);

internal sealed class TradeMonth
{
    public TradeMonth(IEnumerable<ClosedTrade> trades, IEnumerable<CalendarCashOperation> cashOperations)
    {
        Days = trades.ToLookup(trade => trade.Day);
        CashOperations = cashOperations.ToLookup(operation => operation.Day);
        Totals = Days.Select(day => (Day: day.Key, Net: day.Sum(trade => trade.NetRubles)))
            .Concat(CashOperations.Select(day => (Day: day.Key, Net: day.Sum(operation => operation.NetRubles))))
            .GroupBy(entry => entry.Day)
            .ToDictionary(day => day.Key, day => day.Sum(entry => entry.Net));
    }

    internal IReadOnlyList<(TradeExecution Fill, decimal Net)> ClosedFills { get; init; } = [];

    internal decimal? CloseProfit(PendingMarketClose request, IReadOnlyCollection<string> tradeIds)
    {
        var ids = tradeIds.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0 || ids.Count != tradeIds.Count || ids.Any(string.IsNullOrWhiteSpace)) return null;
        var matched = ClosedFills.Where(row => row.Fill.Instrument == request.InstrumentId &&
            ids.Contains(row.Fill.TradeId)).ToArray();
        if (matched.Length != ids.Count || !ids.SetEquals(matched.Select(row => row.Fill.TradeId)) ||
            matched.Any(row => row.Fill.Side != -Math.Sign(request.StartingUnits)) ||
            matched.Sum(row => row.Fill.Quantity) != Math.Abs(request.StartingUnits)) return null;
        return matched.Sum(row => row.Net);
    }

    public ILookup<DateOnly, ClosedTrade> Days { get; }
    public ILookup<DateOnly, CalendarCashOperation> CashOperations { get; }
    public IReadOnlyDictionary<DateOnly, decimal> Totals { get; }
}

internal enum CalendarAmountStyle { Full, Compact, Week }

internal static class TradeCalendar
{
    private static readonly TimeSpan MoscowOffset = TimeSpan.FromHours(3);

    public static DateTimeOffset MoscowTime(DateTimeOffset time) => time.ToOffset(MoscowOffset);
    public static DateOnly MoscowDate(DateTimeOffset time) => DateOnly.FromDateTime(MoscowTime(time).DateTime);
    public static DateOnly MonthStart(DateOnly day) => new(day.Year, day.Month, 1);
    internal static DateOnly EarliestMonth(PortfolioAccount account) =>
        MonthStart(account.OpenedDay ?? new DateOnly(2000, 1, 1));
    public static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), MoscowOffset);

    public static IEnumerable<TradeRealization> Realizations(IEnumerable<TradeExecution> executions)
    {
        var open = new Dictionary<string, OpenPosition>(StringComparer.Ordinal);
        // A re-entry or the opening leg of a reversal starts a new cycle, even on the same day.
        var nextCycleId = 0;
        foreach (var execution in executions.OrderBy(row => row.Time)
                     .ThenBy(row => row.OperationId, StringComparer.Ordinal).ThenBy(row => row.TradeId, StringComparer.Ordinal))
        {
            if (!open.TryGetValue(execution.Instrument, out var position))
            {
                open.Add(execution.Instrument, new OpenPosition(nextCycleId++, execution));
                continue;
            }

            if (!string.Equals(position.Currency, execution.Price.Unit, StringComparison.OrdinalIgnoreCase))
            {
                throw new TradeCalendarException($"Валюта цены изменилась внутри позиции {execution.Instrument}.");
            }
            if (execution.Side == position.Side)
            {
                position.Add(execution);
                continue;
            }

            var closing = execution.Quantity <= position.Quantity ? execution : Portion(execution, position.Quantity);
            var result = position.Close(closing);
            if (position.Quantity == 0) open.Remove(execution.Instrument);
            if (closing.Quantity < execution.Quantity)
            {
                open.Add(execution.Instrument, new OpenPosition(nextCycleId++, Remainder(execution, closing)));
            }

            yield return result;
        }
    }

    private sealed class OpenPosition
    {
        private readonly LinkedList<TradeExecution> _lots = new();

        public OpenPosition(int cycleId, TradeExecution first)
        {
            CycleId = cycleId;
            Side = first.Side;
            Currency = first.Price.Unit;
            Add(first);
        }

        private int CycleId { get; }
        public int Side { get; }
        public string Currency { get; }
        public decimal Quantity { get; private set; }

        public void Add(TradeExecution execution)
        {
            _lots.AddLast(execution);
            Quantity += execution.Quantity;
        }

        public TradeRealization Close(TradeExecution closing)
        {
            var remainingQuantity = closing.Quantity;
            var openingValue = 0m;
            var fees = new List<PortfolioAmount>(closing.Fees);
            while (remainingQuantity > 0)
            {
                var first = _lots.First!;
                var lot = first.Value;
                var opened = remainingQuantity < lot.Quantity ? Portion(lot, remainingQuantity) : lot;
                openingValue += opened.Quantity * opened.Price.Value;
                fees.AddRange(opened.Fees);
                remainingQuantity -= opened.Quantity;
                if (opened.Quantity == lot.Quantity) _lots.RemoveFirst();
                else first.Value = Remainder(lot, opened);
            }

            Quantity -= closing.Quantity;
            var gross = Side * (closing.Quantity * closing.Price.Value - openingValue);
            return new TradeRealization(CycleId, closing, gross, fees.ToArray());
        }
    }

    private static TradeExecution Portion(TradeExecution execution, decimal quantity) => execution with
    {
        Quantity = quantity,
        Fees = execution.Fees.Select(fee => fee with { Value = fee.Value * (quantity / execution.Quantity) }).ToArray()
    };

    private static TradeExecution Remainder(TradeExecution execution, TradeExecution portion) => execution with
    {
        Quantity = execution.Quantity - portion.Quantity,
        Fees = execution.Fees.Select((fee, index) => fee with { Value = fee.Value - portion.Fees[index].Value }).ToArray()
    };

    public static string Format(decimal amount, string unit, CalendarAmountStyle style)
    {
        if (style == CalendarAmountStyle.Compact && unit == "$")
        {
            var wholeDollars = decimal.Round(amount, 0, MidpointRounding.AwayFromZero);
            return wholeDollars.ToString("+#,0;−#,0;0", PortfolioAmount.Russian) + unit;
        }

        var size = Math.Abs(amount);
        var (divisor, suffix) = (style, size) switch
        {
            (CalendarAmountStyle.Compact, >= 999_950_000_000m) => (1_000_000_000_000m, "T"),
            (CalendarAmountStyle.Compact, >= 999_950_000m) => (1_000_000_000m, "B"),
            (CalendarAmountStyle.Compact, >= 999_950m) => (1_000_000m, "М"),
            (CalendarAmountStyle.Compact, >= 1_000m) => (1_000m, "к"),
            (CalendarAmountStyle.Week, >= 1_000_000_000_000m) => (1_000_000_000_000m, "трлн"),
            (CalendarAmountStyle.Week, >= 1_000_000_000m) => (1_000_000_000m, "млрд"),
            (CalendarAmountStyle.Week, >= 1_000_000m) => (1_000_000m, "млн"),
            _ => (1m, "")
        };
        var rounded = decimal.Round(size / divisor, divisor == 1m ? 2 : 1, MidpointRounding.AwayFromZero);
        var sign = rounded == 0 ? "" : amount > 0 ? "+" : "−";
        var culture = style == CalendarAmountStyle.Compact && divisor > 1m ? CultureInfo.InvariantCulture : PortfolioAmount.Russian;
        var number = sign + rounded.ToString(divisor == 1m ? "#,0.##" : "0.#", culture);
        if (style == CalendarAmountStyle.Compact)
        {
            return number + suffix + (unit == "₽" && suffix.Length > 0 ? "" : unit);
        }

        return suffix.Length > 0 ? $"{number}\u00a0{suffix}\u00a0{unit}" : $"{number}\u00a0{unit}";
    }
}

internal sealed class TradeCalendarException(string message, Exception? inner = null) : Exception(message, inner);
