using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Fukumieki;

internal enum MascotConfirmationResult
{
    Confirmed,
    Cancelled,
    Unavailable,
    AlertActionRequested
}

internal enum MascotAlertTone
{
    Success,
    Warning,
    Critical,
    Fatal
}

internal enum MascotReportTone { Neutral, Profit, Loss }

internal sealed record MascotReport(string Text, string? Account = null, IReadOnlyList<MascotReportRow>? Rows = null,
    MascotReportTone Tone = MascotReportTone.Neutral);

internal sealed record MascotReportRow(string Ticker, string Status);

public sealed partial class MascotSpeechBubble : UserControl
{
    private const double DefaultWidth = 236;
    internal const double WideWidth = 292;
    private static readonly TimeSpan DefaultReadingTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(280);
    private readonly DispatcherTimer _readingTime = new();
    private readonly TranslateTransform _tailOffset = new();
    private CancellationTokenSource? _fadeOut;
    private TaskCompletionSource<MascotConfirmationResult>? _confirmation;
    private CancellationToken _confirmationToken;
    private CancellationTokenRegistration _confirmationCancellation;
    private Control? _returnFocus;

    internal event Action? PlacementChanged;

    public MascotSpeechBubble()
    {
        InitializeComponent();
        Width = DefaultWidth;
        BottomTail.RenderTransform = SideTail.RenderTransform = _tailOffset;
        _readingTime.Tick += (_, _) => Dismiss();
    }

    internal bool IsWide => Width == WideWidth;
    internal bool IsAlert => Classes.Contains("alert");

    internal void SetTailOffset(double offset) => _tailOffset.X = offset;

    internal void SetCompact(bool compact)
    {
        SpeechLayout.RowDefinitions[0].Height = SpeechChrome.RowDefinitions[0].Height = new GridLength(compact ? 36 : 0);
        SpeechLayout.RowDefinitions[2].Height = SpeechChrome.RowDefinitions[2].Height = new GridLength(compact ? 0 : 24);
        SideTail.IsVisible = compact;
        BottomTail.IsVisible = !compact;
    }

    internal bool TryShowMessage(string text, TimeSpan? duration = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var readingTime = duration ?? DefaultReadingTime;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(readingTime, TimeSpan.Zero, nameof(duration));
        if (_confirmation is not null || TopLevel.GetTopLevel(this) is null) return false;
        ShowSpeech(text, interactive: false);
        _readingTime.Interval = readingTime;
        _readingTime.Start();
        return true;
    }

    internal Task<MascotConfirmationResult> ConfirmAsync(string text, string confirmLabel, string cancelLabel,
        Control returnFocus, CancellationToken cancellationToken, bool wide = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cancelLabel);
        return ShowPromptAsync(text, confirmLabel, cancelLabel, returnFocus, cancellationToken, wide: wide);
    }

    internal Task<MascotConfirmationResult> ShowAlertAsync(string text, Control returnFocus, MascotAlertTone tone,
        string? actionLabel = null) =>
        ShowPromptAsync(text, "Хорошо", null, returnFocus, CancellationToken.None, tone, actionLabel, wide: actionLabel is not null);

    internal Task<MascotConfirmationResult> ShowReportAsync(MascotReport report, Control returnFocus) =>
        ShowPromptAsync(report.Text, "Хорошо", null, returnFocus, CancellationToken.None, report: report, wide: true);

    internal bool TryUpdateAlert(string text, MascotAlertTone tone, string? actionLabel = null)
    {
        if (!TrySetAlertAction(actionLabel)) return false;

        SetAlertTone(tone);
        SpeechText.Text = text;
        SpeechScroll.Offset = default;
        return true;
    }

    internal bool TrySetAlertAction(string? actionLabel)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_confirmation is null || _fadeOut is not null || !IsAlert) return false;

        SetWidth(actionLabel is not null);
        SetAlertAction(actionLabel);
        return true;
    }

    internal bool TryDismissAlert() => IsAlert && Dismiss(MascotConfirmationResult.Cancelled);

    private Task<MascotConfirmationResult> ShowPromptAsync(string text, string confirmLabel, string? cancelLabel,
        Control returnFocus, CancellationToken cancellationToken, MascotAlertTone? tone = null,
        string? actionLabel = null, MascotReport? report = null, bool wide = false)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(confirmLabel);
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(MascotConfirmationResult.Cancelled);
        if (_confirmation is not null || TopLevel.GetTopLevel(this) is null)
            return Task.FromResult(MascotConfirmationResult.Unavailable);

        var confirmation = new TaskCompletionSource<MascotConfirmationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _confirmation = confirmation;
        _confirmationToken = cancellationToken;
        _confirmationCancellation = cancellationToken.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_confirmation, confirmation)) Dismiss(MascotConfirmationResult.Cancelled);
        }));
        _returnFocus = returnFocus;
        ConfirmButton.Content = confirmLabel;
        CancelButton.Content = cancelLabel;
        var isAlert = cancelLabel is null;
        CancelButton.IsVisible = !isAlert;
        ShowSpeech(text, interactive: true, tone, wide, report);
        SetAlertAction(actionLabel);
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_confirmation, confirmation) || cancellationToken.IsCancellationRequested ||
                TopLevel.GetTopLevel(this) is not Window window) return;
            if (!window.IsActive) window.Activate();
            (isAlert ? ConfirmButton : CancelButton).Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Background);
        return confirmation.Task;
    }

    private void SetAlertTone(MascotAlertTone? tone)
    {
        Classes.Set("alert", tone is not null);
        Classes.Set("success", tone == MascotAlertTone.Success);
        Classes.Set("warning", tone == MascotAlertTone.Warning);
        Classes.Set("fatal", tone == MascotAlertTone.Fatal);
    }

    private void SetAlertAction(string? actionLabel)
    {
        AlertActionButton.Content = actionLabel;
        AlertActionButton.IsVisible = actionLabel is not null;
        Classes.Set("withAction", actionLabel is not null);
    }

    private void ShowSpeech(string text, bool interactive, MascotAlertTone? tone = null, bool wide = false,
        MascotReport? report = null)
    {
        _readingTime.Stop();
        StopFade();
        SetAlertTone(tone);
        SetWidth(wide);
        SetAlertAction(null);
        var rows = report?.Rows;
        var showRows = rows is not null;
        Classes.Set("report", report is not null && !showRows);
        Classes.Set("positionReport", showRows);
        Classes.Set("profitable", report?.Tone == MascotReportTone.Profit);
        Classes.Set("lossReport", report?.Tone == MascotReportTone.Loss);
        ReportHeader.IsVisible = ReportRows.IsVisible = showRows;
        ReportTitle.Text = showRows ? text : null;
        ReportAccount.Text = report?.Account;
        ToolTip.SetTip(ReportAccount, report?.Account);
        ReportCount.Text = rows is null ? null : $"Позиций: {rows.Count}";
        ReportRows.ItemsSource = rows;
        SpeechText.IsVisible = !showRows;
        AutomationProperties.SetLiveSetting(SpeechText,
            tone is not null ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
        SpeechText.Text = text;
        SpeechText.MaxLines = interactive ? 0 : 4;
        SpeechText.TextTrimming = interactive ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        SpeechScroll.VerticalScrollBarVisibility = interactive ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        SpeechScroll.Focusable = interactive;
        SpeechScroll.Offset = default;
        Actions.IsVisible = Actions.IsEnabled = interactive;
        IsHitTestVisible = interactive;
        IsVisible = true;
        Opacity = 1;
    }

    private void SetWidth(bool wide)
    {
        Width = wide ? WideWidth : DefaultWidth;
        PlacementChanged?.Invoke();
    }

    internal bool Dismiss()
    {
        if (IsVisible && Classes.Contains("alert")) return true;
        return Dismiss(MascotConfirmationResult.Cancelled);
    }

    private bool Dismiss(MascotConfirmationResult result)
    {
        if (!IsVisible) return false;
        if (_fadeOut is not null) return true;
        var restoreFocus = IsKeyboardFocusWithin;
        _readingTime.Stop();
        Actions.IsEnabled = IsHitTestVisible = false;
        SpeechScroll.Focusable = false;
        _ = FadeOutAsync(result, restoreFocus);
        return true;
    }

    private async Task FadeOutAsync(MascotConfirmationResult result, bool restoreFocus)
    {
        using var fade = new CancellationTokenSource();
        _fadeOut = fade;
        var animation = new Animation
        {
            Duration = FadeDuration,
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 1d) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 0d) } }
            }
        };
        try
        {
            await animation.RunAsync(this, fade.Token);
        }
        catch (OperationCanceledException) when (fade.IsCancellationRequested)
        {
            return;
        }
        if (!ReferenceEquals(_fadeOut, fade)) return;
        _fadeOut = null;
        FinishDismissal(result, restoreFocus);
    }

    private void FinishDismissal(MascotConfirmationResult result, bool restoreFocus)
    {
        HideSpeech();
        CompleteConfirmation(result, restoreFocus);
    }

    private void StopFade()
    {
        var fade = _fadeOut;
        _fadeOut = null;
        fade?.Cancel();
    }

    internal void Reset()
    {
        HideSpeech();
        CompleteConfirmation(MascotConfirmationResult.Cancelled, restoreFocus: false);
    }

    private void HideSpeech()
    {
        _readingTime.Stop();
        StopFade();
        IsVisible = IsHitTestVisible = false;
        Opacity = 0;
    }

    private void CompleteConfirmation(MascotConfirmationResult result, bool restoreFocus)
    {
        var confirmation = _confirmation;
        _confirmation = null;
        _confirmationToken = default;
        _confirmationCancellation.Dispose();
        _confirmationCancellation = default;
        var returnFocus = _returnFocus;
        _returnFocus = null;
        if (restoreFocus) returnFocus?.Focus();
        confirmation?.SetResult(result);
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Dismiss();

    private void RequestAlertAction(object? sender, RoutedEventArgs e)
    {
        if (_confirmation is not null && AlertActionButton.IsVisible && Classes.Contains("alert"))
            Dismiss(MascotConfirmationResult.AlertActionRequested);
    }

    private void Confirm(object? sender, RoutedEventArgs e)
    {
        if (_confirmation is not null)
            Dismiss(_confirmationToken.IsCancellationRequested
                ? MascotConfirmationResult.Cancelled : MascotConfirmationResult.Confirmed);
    }

    private void KeepWindowInPlace(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) e.Handled = true;
    }

}
