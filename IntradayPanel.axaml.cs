using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Styling;

namespace Fukumieki;

public sealed partial class IntradayPanel : UserControl
{
    public IntradayPanel()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) => UpdateFrame();
        UpdateFrame();
    }

    private void UpdateFrame()
    {
        DarkFrame.IsVisible = ActualThemeVariant == ThemeVariant.Dark;
        LightFrame.IsVisible = !DarkFrame.IsVisible;
    }

    internal void SetLayout(bool compact, double width, double height)
    {
        Pair.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        Bubble.Width = compact ? Math.Round(width * 0.69) : 320;
        Character.Margin = compact ? new Thickness(-12, 0, 0, 0) : new Thickness(0, -24, 0, 0);
        Character.Width = Character.Height = compact
            ? width - Bubble.Width + 12
            : Math.Min(width, Math.Max(0, height - Frame.Height - Character.Margin.Top));
    }

    internal void Display(decimal? daily, IntradayEstimate? estimate, string? status = null)
    {
        ShowMoney(Daily, daily);
        ShowMoney(Unrealized, estimate?.Unrealized);
        var position = estimate?.Position;
        Detail.IsVisible = position is not null || status is not null;
        Figures.Margin = new Thickness(46, Detail.IsVisible ? 57 : 80, 46, 0);
        Status.IsVisible = position is null;
        Status.Text = status;
        Instrument.IsVisible = position is not null;
        if (position is null) return;

        Ticker.Text = position.Ticker;
        Quantity.Text = position.Quantity.ToString("#,0.#########", PortfolioAmount.Russian) + " шт.";
        LastPrice.Text = IntradayFormat.Price(position.Last);
        AveragePrice.Text = IntradayFormat.Price(position.Average);
        ToolTip.SetTip(LastQuote, $"Текущая цена · {LastPrice.Text}");
        ToolTip.SetTip(AverageQuote, $"Средняя цена позиции · {AveragePrice.Text}");
        var change = position.ChangePercent;
        Percent.Text = IntradayFormat.Percent(change);
        SetSign(Percent, change, 2);
    }

    private static void ShowMoney(TextBlock block, decimal? amount)
    {
        block.Text = amount.HasValue ? IntradayFormat.Money(amount.Value) : "—";
        SetSign(block, amount, 0);
        ToolTip.SetTip(block, amount is { } value ? new PortfolioAmount(value, "₽").Format() : null);
    }

    private static void SetSign(TextBlock block, decimal? value, int precision)
    {
        var rounded = decimal.Round(value ?? 0, precision, MidpointRounding.AwayFromZero);
        block.Classes.Set("positive", rounded > 0);
        block.Classes.Set("negative", rounded < 0);
    }
}
