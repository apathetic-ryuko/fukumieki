using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Fukumieki;

public sealed partial class PortfolioWindow
{
    private readonly record struct DailyLossAlert(int Version, DateOnly Day, DailyLossLevel Level);

    private readonly record struct RiskCloseAction(bool IsSingle, string? InstrumentId)
    {
        public string Label => IsSingle ? "Закрыть позицию" : "Закрыть все позиции";
    }

    private readonly IntradayValuationPeaks _intradayValuationPeaks = new();
    private int _dailyLossLimit;
    private int _fatalLossLimit;
    private string? _dailyLossAccountKey;
    private int _dailyLossAlertVersion;
    private DateOnly? _acknowledgedDailyLossDay;
    private DailyLossLevel _acknowledgedDailyLossLevel;
    private DailyLossAlert? _pendingDailyLossAlert;
    private DailyLossAlert? _openDailyLossAlert;
    private RiskCloseAction? _openRiskCloseAction;
    private int _riskLimitCommitsPending;

    private bool IsEditingRiskLimit => _riskLimitCommitsPending != 0 ||
        DailyLossLimitInput.IsKeyboardFocusWithin || FatalLossLimitInput.IsKeyboardFocusWithin;

    private void BindRiskLimitInput(NumericUpDown input, int initialValue, int maximum, Action commit)
    {
        input.Maximum = maximum;
        input.NumberFormat = PortfolioAmount.Russian.NumberFormat;
        input.Value = initialValue;
        input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && input.IsKeyboardFocusWithin &&
                IntradayContent.Focus(NavigationMethod.Unspecified))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
        input.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsKeyboardFocusWithinProperty || input.IsKeyboardFocusWithin) return;
            // Let the new focus and the numeric control's text settle before applying the value.
            _riskLimitCommitsPending++;
            Dispatcher.UIThread.Post(() =>
            {
                _riskLimitCommitsPending--;
                if (!input.IsKeyboardFocusWithin) commit();
            });
        };
    }

    private void EndRiskLimitEditOnOutsidePress(object? sender, PointerPressedEventArgs e)
    {
        var focusedLimit = DailyLossLimitInput.IsKeyboardFocusWithin ? DailyLossLimitInput : FatalLossLimitInput;
        if (focusedLimit.IsKeyboardFocusWithin && e.Source is Visual source &&
            source != focusedLimit && !focusedLimit.IsVisualAncestorOf(source))
            IntradayContent.Focus(NavigationMethod.Pointer);
    }

    private void CommitRiskLimit(NumericUpDown input, ref int currentLimit, Action<int> save, string failureMessage)
    {
        if (_closed) return;
        var limit = decimal.TryParse(input.Text, input.ParsingNumberStyle, input.NumberFormat, out var value)
            ? (int)Math.Clamp(value, input.Minimum, input.Maximum)
            : currentLimit;
        input.Value = limit;
        input.Text = limit.ToString(input.FormatString, input.NumberFormat);

        if (limit != currentLimit)
        {
            currentLimit = limit;
            RearmDailyLossAlert();
            try
            {
                save(limit);
            }
            catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
            {
                ShowAccountSettingsError(failureMessage);
            }
        }
        CheckDailyLossLimit();
    }

    private void SelectDailyLossAccount(PortfolioAccount? account)
    {
        var accountKey = account is null ? null : _provider.AccountKey(account.Id);
        if (_dailyLossAccountKey == accountKey) return;
        _dailyLossAccountKey = accountKey;
        RearmDailyLossAlert();
        _intraday?.TryDismissAlert();
    }

    private void RearmDailyLossAlert()
    {
        _dailyLossAlertVersion++;
        _acknowledgedDailyLossDay = null;
        _pendingDailyLossAlert = null;
    }

    private void CheckDailyLossLimit()
    {
        if (IsEditingRiskLimit || _polling is null || !_pollingTracksProfit || _brokerRequest is not null ||
            AccountPicker.SelectedItem is not PortfolioAccount account) return;

        SelectDailyLossAccount(account);
        var day = TradeCalendar.MoscowDate(DateTimeOffset.UtcNow);
        if (_pendingDailyLossAlert is { } pending && pending.Day != day)
            _pendingDailyLossAlert = null;
        if (_dailyProfitDay == day && _intradayEstimateDay == day && _dailyProfit is { } daily &&
            _intradayEstimate?.Unrealized is { } unrealized)
        {
            var peak = _intradayValuationPeaks.Get(_provider.AccountKey(account.Id), day);
            var level = IntradayRisk.GetDailyLossLevel(daily, unrealized,
                _dailyLossLimit, peak, _fatalLossLimit);
            var acknowledged = _acknowledgedDailyLossDay == day ? _acknowledgedDailyLossLevel : DailyLossLevel.None;
            if (level > acknowledged && (_pendingDailyLossAlert is null || level > _pendingDailyLossAlert.Value.Level))
                _pendingDailyLossAlert = new DailyLossAlert(_dailyLossAlertVersion, day, level);
            if (_pendingDailyLossAlert is null && _openDailyLossAlert is { } open &&
                (open.Version != _dailyLossAlertVersion || open.Day != day))
                _intraday?.TryDismissAlert();
        }
        TryShowDailyLossAlert();
    }

    private void TryShowDailyLossAlert()
    {
        if (_closed || IsEditingRiskLimit || MascotToggle.IsChecked != true || _intraday is not { } panel ||
            _pendingDailyLossAlert is not { } alert || AccountPicker.SelectedItem is not PortfolioAccount account ||
            _provider.AccountKey(account.Id) != _dailyLossAccountKey ||
            alert.Day != TradeCalendar.MoscowDate(DateTimeOffset.UtcNow)) return;

        var action = GetRiskCloseAction(alert);
        if (_openDailyLossAlert is { } open)
        {
            if (open != alert && panel.TryUpdateAlert(LossAlertText(alert.Level), LossAlertTone(alert.Level), action?.Label))
            {
                _openDailyLossAlert = alert;
                _openRiskCloseAction = action;
            }
            else if (open.Version == alert.Version && open.Day == alert.Day &&
                     _openRiskCloseAction != action && panel.TrySetAlertAction(action?.Label))
            {
                _openRiskCloseAction = action;
            }
            return;
        }

        _ = ShowDailyLossAlertAsync(panel, alert, action);
    }

    private async Task ShowDailyLossAlertAsync(IntradayPanel panel, DailyLossAlert alert, RiskCloseAction? action)
    {
        _openDailyLossAlert = alert;
        _openRiskCloseAction = action;
        var result = await panel.ShowAlertAsync(LossAlertText(alert.Level), LossAlertTone(alert.Level), action?.Label);
        var shown = _openDailyLossAlert;
        if (result == MascotConfirmationResult.AlertActionRequested && _openRiskCloseAction is { } requested &&
            !IsEditingRiskLimit && shown is { } current && current.Version == _dailyLossAlertVersion &&
            current.Day == TradeCalendar.MoscowDate(DateTimeOffset.UtcNow) && MascotToggle.IsChecked == true &&
            AccountPicker.SelectedItem is PortfolioAccount account && _provider.AccountKey(account.Id) == _dailyLossAccountKey)
            await ClosePositionsAsync(riskAction: requested);

        _openDailyLossAlert = null;
        _openRiskCloseAction = null;
        if (result == MascotConfirmationResult.Confirmed && shown is { } confirmed && _pendingDailyLossAlert == confirmed)
        {
            _pendingDailyLossAlert = null;
            _acknowledgedDailyLossDay = confirmed.Day;
            _acknowledgedDailyLossLevel = confirmed.Level;
        }
        if (result != MascotConfirmationResult.Unavailable)
        {
            TryShowPositionCloseResult();
            TryShowDailyLossAlert();
        }
    }

    private RiskCloseAction? GetRiskCloseAction(DailyLossAlert alert) =>
        _intradayEstimateDay != alert.Day ? null : _intradayEstimate switch
        {
            { OpenPositionCount: 1 } estimate => new(true, estimate.Position?.InstrumentId),
            { OpenPositionCount: > 1 } => new(false, null),
            _ => null
        };

    private string LossAlertText(DailyLossLevel level) => level switch
    {
        DailyLossLevel.Fatal => MascotPhrases.Pick(MascotScenario.FatalLossLimit)
            .Replace("{percent}", _fatalLossLimit.ToString(PortfolioAmount.Russian), StringComparison.Ordinal),
        DailyLossLevel.Warning => MascotPhrases.Pick(MascotScenario.DailyLossWarning),
        _ => MascotPhrases.Pick(MascotScenario.DailyLossLimit)
    };

    private static MascotAlertTone LossAlertTone(DailyLossLevel level) => level switch
    {
        DailyLossLevel.Fatal => MascotAlertTone.Fatal,
        DailyLossLevel.Warning => MascotAlertTone.Warning,
        _ => MascotAlertTone.Critical
    };
}
