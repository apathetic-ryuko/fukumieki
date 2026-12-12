using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Fukumieki;

internal sealed record TradeExecution(
    string Instrument, string OperationId, string TradeId, DateTimeOffset Time, int Side, decimal Quantity,
    PortfolioAmount Price, PortfolioAmount[] Fees, decimal? PaymentPointValue);

internal sealed record ClosedTrade(DateOnly Day, string Ticker, decimal NetRubles, decimal CommissionRubles);

internal sealed class TradeMonth(IEnumerable<ClosedTrade> trades)
{
    public ILookup<DateOnly, ClosedTrade> Days { get; } = trades.ToLookup(trade => trade.Day);
}

internal enum CalendarAmountStyle { Full, Compact, Week }

internal static class TradeCalendar
{
    private static readonly TimeSpan MoscowOffset = TimeSpan.FromHours(3);

    public static DateTimeOffset MoscowTime(DateTimeOffset time) => time.ToOffset(MoscowOffset);
    public static DateOnly MoscowDate(DateTimeOffset time) => DateOnly.FromDateTime(MoscowTime(time).DateTime);
    public static DateOnly MonthStart(DateOnly day) => new(day.Year, day.Month, 1);
    public static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), MoscowOffset);

    public static IEnumerable<List<TradeExecution>> ClosedCycles(IEnumerable<TradeExecution> executions)
    {
        var open = new Dictionary<string, (decimal Balance, List<TradeExecution> Rows)>(StringComparer.Ordinal);
        foreach (var execution in executions.OrderBy(row => row.Time)
                     .ThenBy(row => row.OperationId, StringComparer.Ordinal).ThenBy(row => row.TradeId, StringComparer.Ordinal))
        {
            if (!open.TryGetValue(execution.Instrument, out var cycle))
            {
                open.Add(execution.Instrument, (execution.Side * execution.Quantity, [execution]));
                continue;
            }

            var delta = execution.Side * execution.Quantity;
            var balance = cycle.Balance + delta;
            if (balance != 0 && Math.Sign(balance) == Math.Sign(cycle.Balance))
            {
                cycle.Rows.Add(execution);
                open[execution.Instrument] = (balance, cycle.Rows);
                continue;
            }

            var closing = balance == 0 ? execution : Portion(execution, Math.Abs(cycle.Balance));
            cycle.Rows.Add(closing);
            open.Remove(execution.Instrument);
            if (balance != 0)
            {
                var fees = execution.Fees.Select((fee, index) => fee with { Value = fee.Value - closing.Fees[index].Value });
                open.Add(execution.Instrument, (balance, [execution with { Quantity = Math.Abs(balance), Fees = fees.ToArray() }]));
            }

            yield return cycle.Rows;
        }
    }

    private static TradeExecution Portion(TradeExecution execution, decimal quantity) => execution with
    {
        Quantity = quantity,
        Fees = execution.Fees.Select(fee => fee with { Value = fee.Value * (quantity / execution.Quantity) }).ToArray()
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
