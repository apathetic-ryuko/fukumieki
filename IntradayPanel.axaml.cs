using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Fukumieki;

public sealed partial class IntradayPanel : UserControl
{
    internal const double MascotSize = 320;
    internal const double CompactWidth = 336;
    internal const double CompactHeight = 180;
    internal const double BubbleHeight = 222;
    internal const double FloatingHeight = MascotSize + BubbleHeight;
    internal event Action? HideRequested;
    private readonly ScaleTransform _scale = new();
    private string? _lastIdlePhrase;
    internal PixelPoint GetVisibleOrigin() => (Bubble.IsVisible ? (Control)Bubble : Character).PointToScreen(default);

    public IntradayPanel()
    {
        InitializeComponent();
        ScaledContent.LayoutTransform = _scale;
        ActualThemeVariantChanged += (_, _) => UpdateFrame();
        Loaded += GreetOnFirstShow;
        UpdateFrame();
    }

    private void UpdateFrame()
    {
        DarkFrame.IsVisible = ActualThemeVariant == ThemeVariant.Dark;
        LightFrame.IsVisible = !DarkFrame.IsVisible;
    }

    internal void SetLayout(bool compact, double scale, bool showBubble)
    {
        _scale.ScaleX = _scale.ScaleY = scale;
        Bubble.IsVisible = showBubble;
        Pair.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        Bubble.Width = compact ? Math.Round(CompactWidth * 0.69) : MascotSize;
        Pair.MinHeight = compact ? Bubble.Width * Frame.Height / Frame.Width : 0;
        if (showBubble)
        {
            Character.Margin = compact ? new Thickness(-12, 0, 0, 0) : new Thickness(0, -24, 0, 0);
        }
        else
        {
            // Reserve the bubble's space so toggling it keeps the character in place.
            Character.Margin = compact
                ? new Thickness(Bubble.Width - 12, 0, 0, 0) : new Thickness(0, BubbleHeight, 0, 0);
        }
        Character.Width = Character.Height = compact
            ? CompactWidth - Bubble.Width + 12
            : MascotSize;

        // The compact tail reaches up beside the display, while the vertical tail points at the crown.
        SpeechPlacement.Margin = compact
            ? new Thickness(CompactWidth - Speech.Width - 36, 94, 0, 0)
            : new Thickness(12, 0, 0, 0);
        SpeechPlacement.Height = compact ? double.NaN : BubbleHeight + 82;
        Speech.SetCompact(compact);
    }

    private void GreetOnFirstShow(object? sender, RoutedEventArgs e)
    {
        if (TryShowMessage(MascotPhrases.Pick(MascotScenario.Greeting)))
            Loaded -= GreetOnFirstShow;
    }

    internal void Talk()
    {
        var phrase = MascotPhrases.Pick(MascotScenario.Idle, _lastIdlePhrase);
        if (TryShowMessage(phrase)) _lastIdlePhrase = phrase;
    }

    internal bool TryShowMessage(string text, TimeSpan? duration = null) => Speech.TryShowMessage(text, duration);

    internal Task<MascotConfirmationResult> ConfirmAsync(string text, string confirmLabel, string cancelLabel,
        CancellationToken cancellationToken = default) =>
        Speech.ConfirmAsync(text, confirmLabel, cancelLabel, Character, cancellationToken);

    internal Task<MascotConfirmationResult> ShowAlertAsync(string text, MascotAlertTone tone) =>
        Speech.ShowAlertAsync(text, Character, tone);

    internal bool TryEscalateAlert(string text, MascotAlertTone tone) => Speech.TryEscalateAlert(text, tone);

    internal bool DismissSpeech() => Speech.Dismiss();

    internal void ResetSpeech() => Speech.Reset();

    private void TalkFromMenu(object? sender, RoutedEventArgs e) => Talk();

    private async void AskToHide(object? sender, RoutedEventArgs e)
    {
        var question = MascotPhrases.Pick(MascotScenario.HideConfirmation);
        if (await ConfirmAsync(question, "Да", "Отмена") == MascotConfirmationResult.Confirmed)
            HideRequested?.Invoke();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DismissSpeech()) e.Handled = true;
        base.OnKeyDown(e);
    }

    internal void Display(decimal? daily, IntradayEstimate? estimate, string? status = null)
    {
        ShowMoney(Daily, daily);
        ShowMoney(Unrealized, estimate?.Unrealized);
        var position = estimate?.Position;
        // Center the two rows in the body of the bubble, above its tail.
        Detail.IsVisible = position is not null;
        Figures.Margin = Detail.IsVisible ? new Thickness(46, 57, 46, 0) : new Thickness(46, 0, 46, 22);
        Figures.VerticalAlignment = Detail.IsVisible ? VerticalAlignment.Top : VerticalAlignment.Center;
        Status.IsVisible = position is null && status is not null;
        Status.Text = status;
        if (position is null) return;

        Ticker.Text = position.Ticker;
        Quantity.Text = position.Quantity.ToString("#,0.#########", PortfolioAmount.Russian) + " шт.";
        LastPrice.Text = IntradayFormat.Price(position.Last);
        AveragePrice.Text = IntradayFormat.Price(position.Average);
        ToolTip.SetTip(LastQuote, position.LastTradeTime is { } time
            ? $"Последняя сделка · {LastPrice.Text}\n{TradeCalendar.MoscowTime(time):dd.MM.yyyy HH:mm:ss} МСК"
            : $"Цена из портфеля · {LastPrice.Text}");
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
