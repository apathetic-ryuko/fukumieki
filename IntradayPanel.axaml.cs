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
    internal const double DockedBoardWidth = 232;
    internal const double DockedBoardHeight = DockedBoardWidth * 246 / MascotSize;
    private const double DockedOverlap = 12;
    internal const double DockedPairWidth = DockedBoardWidth + DockedBoardHeight - DockedOverlap;
    internal const double BubbleHeight = 222;
    internal const double FloatingHeight = MascotSize + BubbleHeight;
    private const double SpeechBelowFigures = 156;
    private const double SpeechAnchor = BubbleHeight + 82;
    private const double WideSpeechShift = 8;
    private const double SpeechEdgeInset = 4;
    internal event Action? HideRequested;
    internal event Action? CloseApplicationRequested;
    internal event Action<IntradayPosition>? ClosePositionRequested;
    private readonly ScaleTransform _scale = new();
    private string? _lastIdlePhrase;
    private IntradayPosition? _displayedPosition;
    private bool _compact;
    private double _dockedWidth;
    internal PixelPoint GetVisibleOrigin() => (Bubble.IsVisible ? (Control)Bubble : Character).PointToScreen(default);

    public IntradayPanel()
    {
        InitializeComponent();
        ScaledContent.LayoutTransform = _scale;
        Speech.PlacementChanged += ArrangeSpeech;
        ActualThemeVariantChanged += (_, _) => UpdateFrame();
        UpdateFrame();
    }

    private void UpdateFrame()
    {
        DarkFrame.IsVisible = ActualThemeVariant == ThemeVariant.Dark;
        LightFrame.IsVisible = !DarkFrame.IsVisible;
    }

    internal void SetLayout(bool compact, double scale, bool showBubble, double dockedWidth = 0)
    {
        _compact = compact;
        _dockedWidth = dockedWidth;
        _scale.ScaleX = _scale.ScaleY = compact ? 1 : scale;
        HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        Bubble.IsVisible = showBubble;
        Pair.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        Pair.HorizontalAlignment = compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        Bubble.Width = compact ? DockedBoardWidth * scale : MascotSize;
        if (showBubble)
        {
            Character.Margin = compact ? new Thickness(-DockedOverlap * scale, 0, 0, 0) : new Thickness(0, -24, 0, 0);
        }
        else
        {
            Character.Margin = compact
                ? new Thickness((DockedBoardWidth - DockedOverlap) * scale, 0, 0, 0)
                : new Thickness(0, BubbleHeight, 0, 0);
        }
        Character.Width = Character.Height = compact ? DockedBoardHeight * scale : MascotSize;

        Speech.SetCompact(compact);
        ArrangeSpeech();
    }

    private void ArrangeSpeech()
    {
        // A wide prompt starts below the figures in the vertical layout.
        var left = _compact ? Math.Max(0, _dockedWidth - Speech.Width - 36) : 12;
        var top = _compact ? 94 : Speech.IsWide ? SpeechBelowFigures : 0;
        var shift = Speech.IsWide ? Math.Clamp(left - SpeechEdgeInset, 0, WideSpeechShift) : 0;
        SpeechPlacement.Margin = new Thickness(left - shift, top, 0, 0);
        SpeechPlacement.Height = _compact || (Speech.IsWide && !Speech.IsAlert)
            ? double.NaN : SpeechAnchor - top;
        Speech.SetTailOffset(shift);
    }

    internal void Talk()
    {
        var phrase = MascotPhrases.Pick(MascotScenario.Idle, _lastIdlePhrase);
        if (TryShowMessage(phrase)) _lastIdlePhrase = phrase;
    }

    internal bool TryShowMessage(string text, TimeSpan? duration = null) => Speech.TryShowMessage(text, duration);

    internal Task<MascotConfirmationResult> ConfirmAsync(string text, string confirmLabel, string cancelLabel,
        CancellationToken cancellationToken = default, bool wide = false) =>
        Speech.ConfirmAsync(text, confirmLabel, cancelLabel, Character, cancellationToken, wide);

    internal Task<MascotConfirmationResult> ShowAlertAsync(string text, MascotAlertTone tone, string? actionLabel = null) =>
        Speech.ShowAlertAsync(text, Character, tone, actionLabel);

    internal Task<MascotConfirmationResult> ShowReportAsync(MascotReport report) => Speech.ShowReportAsync(report, Character);

    internal bool TryUpdateAlert(string text, MascotAlertTone tone, string? actionLabel = null) =>
        Speech.TryUpdateAlert(text, tone, actionLabel);

    internal bool TrySetAlertAction(string? actionLabel) => Speech.TrySetAlertAction(actionLabel);

    internal bool TryDismissAlert() => Speech.TryDismissAlert();

    internal bool DismissSpeech() => Speech.Dismiss();

    internal void ResetSpeech() => Speech.Reset();

    private void TalkFromMenu(object? sender, RoutedEventArgs e) => Talk();

    private void CloseApplication(object? sender, RoutedEventArgs e) => CloseApplicationRequested?.Invoke();

    private void ClosePositionFromBoard(object? sender, RoutedEventArgs e)
    {
        if (_displayedPosition is { InstrumentId.Length: > 0 } position)
            ClosePositionRequested?.Invoke(position);
    }

    internal void SetClosePositionBusy(bool busy) => ClosePositionButton.IsEnabled = !busy;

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
        var position = _displayedPosition = estimate?.Position;
        // Center the two rows in the body of the bubble, above its tail.
        Detail.IsVisible = position is not null;
        ClosePositionButton.IsVisible = ClosePositionRequested is not null &&
            position is { InstrumentId.Length: > 0, Quantity: not 0m };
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
