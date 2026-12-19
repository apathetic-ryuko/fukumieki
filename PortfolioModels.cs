using System;
using System.ComponentModel;
using System.Globalization;

namespace Fukumieki;

public sealed class PortfolioAccount(string id, string name, PortfolioAmount? valuation = null) : INotifyPropertyChanged
{
    private PortfolioAmount? _valuation = valuation;

    public string Id { get; } = id;
    public string Name { get; } = name;
    internal DateOnly? OpenedDay { get; init; }
    internal PortfolioAmount? ValuationAmount => _valuation;
    public string Valuation => _valuation?.Format() ?? "—";
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void UpdateValuation(PortfolioAmount? value)
    {
        _valuation = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Valuation)));
    }

    public override string ToString() => $"{Name} · {Valuation}";
}

public readonly record struct PortfolioAmount(decimal Value, string Unit)
{
    internal static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public string Format()
    {
        var format = Math.Abs(Value) < 1 || Unit == "п." ? "#,0.00#######" : "N2";
        return $"{Value.ToString(format, Russian)}\u00A0{Unit}";
    }
}

public enum PortfolioAssetKind
{
    Unknown,
    Share,
    Fund,
    Bond,
    Future,
    NeoAsset,
    Currency,
    Option
}

public sealed record PortfolioPosition(string Ticker, string Name, PortfolioAssetKind Kind, decimal? Amount,
    PortfolioAmount? Average, PortfolioAmount? Last, PortfolioAmount? Result)
{
    internal ChartInstrument? ChartInstrument { get; init; }

    public string AssetType => Kind switch
    {
        PortfolioAssetKind.Share => "Акция",
        PortfolioAssetKind.Fund => "Фонд",
        PortfolioAssetKind.Bond => "Облигация",
        PortfolioAssetKind.Future => "Фьючерс",
        PortfolioAssetKind.NeoAsset => "Неоактив СПБ",
        PortfolioAssetKind.Currency => "Валюта",
        PortfolioAssetKind.Option => "Опцион",
        _ => "Инструмент"
    };

    public string Instrument => Name == Ticker ? AssetType : $"{AssetType} · {Name}";
    public string Quantity => Amount?.ToString("#,0.#########", PortfolioAmount.Russian) ?? "—";
    public string AveragePrice => Average?.Format() ?? "—";
    public string LastPrice => Last?.Format() ?? "—";
    public string Profit => Result is { } result
        ? (result.Value > 0 ? "+" : "") + result.Format()
        : "—";

    public bool IsProfit => Result?.Value > 0m;
    public bool IsLoss => Result?.Value < 0m;
}
