using System;
using System.Collections.Generic;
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
    private readonly record struct DailyRiskAlert(int Version, DateOnly Day, DailyLossLevel Loss, DailyProfitAlert Profit = default)
    {
        public bool IsProfit => Profit.Level != DailyProfitLevel.None;
    }

    private readonly record struct RiskCloseAction(bool IsSingle, string? InstrumentId)
    {
        public string Label => IsSingle ? "Закрыть позицию" : "Закрыть все позиции";
    }

    private readonly IntradayValuationPeaks _intradayValuationPeaks = new();
    private int _dailyLossLimit;
    private int _fatalLossLimit;
    private string? _dailyRiskAccountKey;
    private int _dailyRiskAlertVersion;
    private IntradayPeaks _dailyProfitPeaks = new();
    private int _dailyProfitTarget;
    private int _dailyProfitProtectionLevel;
    private DateOnly _riskDay;
    private DailyProfitLevel _acknowledgedDailyProfitLevel;
    private DailyLossLevel _acknowledgedDailyLossLevel;
    private DailyRiskAlert? _pendingDailyRiskAlert;
    private DailyRiskAlert? _openDailyRiskAlert;
    private RiskCloseAction? _openRiskCloseAction;
    private int _riskLimitCommitsPending;
    private RiskAcceptanceDialog? _riskDialog;
    private bool _activeRiskAccepted;
    private readonly List<NumericUpDown> _riskInputs = [];

    private void InitializeRiskManagement(int dailyLossLimit, int fatalLossLimit)
    {
        RiskParameters parameters;
        try
        {
            parameters = _settings.ReadRiskParameters();
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            parameters = new();
            ShowAccountSettingsError("Не удалось прочитать параметры риск-менеджмента.");
        }

        _tradeLossLimit = parameters.TradeLossLimit;
        _trailingTrigger = parameters.TrailingStopTriggerLevel;
        _trailingProtection = parameters.ProfitProtectionLevel;
        _dailyProfitTarget = parameters.DailyProfitTarget;
        _dailyProfitProtectionLevel = parameters.DailyProfitProtectionLevel;
        _dailyLossLimit = dailyLossLimit;
        _fatalLossLimit = fatalLossLimit;
        BindRiskLimitInput(DailyLossLimitInput, dailyLossLimit, LocalSettingsStore.MaxDailyLossLimit,
            _settings.SaveDailyLossLimit, value => _dailyLossLimit = value);
        BindRiskLimitInput(FatalLossLimitInput, fatalLossLimit, LocalSettingsStore.MaxFatalLossLimit,
            _settings.SaveFatalLossLimit, value => _fatalLossLimit = value);
        BindRiskLimitInput(DailyProfitTargetInput, parameters.DailyProfitTarget, LocalSettingsStore.MaxDailyLossLimit,
            _settings.SaveDailyProfitTarget, value => _dailyProfitTarget = value);
        BindRiskLimitInput(DailyProfitProtectionLevelInput, parameters.DailyProfitProtectionLevel, 100,
            _settings.SaveDailyProfitProtectionLevel, value => _dailyProfitProtectionLevel = value);
        BindRiskLimitInput(TradeLossLimitInput, parameters.TradeLossLimit, LocalSettingsStore.MaxDailyLossLimit,
            _settings.SaveTradeLossLimit, value => _tradeLossLimit = value);
        BindRiskLimitInput(TrailingStopTriggerLevelInput, _trailingTrigger, 100,
            _settings.SaveTrailingStopTriggerLevel, value => _trailingTrigger = value);
        BindRiskLimitInput(ProfitProtectionLevelInput, _trailingProtection, 100,
            _settings.SaveProfitProtectionLevel, value => _trailingProtection = value);
        AddHandler(PointerPressedEvent, EndRiskLimitEditOnOutsidePress, RoutingStrategies.Tunnel, handledEventsToo: true);
        RiskCards.SizeChanged += (_, e) => RiskCards.Columns = e.NewSize.Width >= 960 ? 2 : 1;
        ActiveRiskToggle.ActivationRequested += RequestActiveRiskManagement;
        ActiveRiskToggle.IsCheckedChanged += (_, _) =>
        {
            if (ActiveRiskToggle.IsChecked != true) _activeRiskAccepted = false;
            ActiveRiskOptions.IsEnabled = _activeRiskAccepted;
            UpdateAutoClose();
        };
        AutoCloseToggle.IsCheckedChanged += (_, _) => UpdateAutoClose();
        TrailingStopToggle.IsCheckedChanged += (_, _) => UpdateAutoClose();
    }

    private async void RequestActiveRiskManagement()
    {
        if (_closed || _riskDialog is not null) return;
        var dialog = _riskDialog = new RiskAcceptanceDialog();
        try
        {
            if (await dialog.ShowDialog<bool?>(this) == true && !_closed && _riskDialog == dialog)
            {
                _activeRiskAccepted = true;
                ActiveRiskToggle.IsChecked = true;
            }
        }
        finally
        {
            if (_riskDialog == dialog) _riskDialog = null;
        }
    }

    private void ResetActiveRiskManagement()
    {
        // The account/session change owns the next poll. Don't restart it with the old estimates.
        StopAutoClose();
        var dialog = _riskDialog;
        _riskDialog = null;
        dialog?.Close(false);
        ActiveRiskToggle.IsChecked = false;
        AutoCloseToggle.IsChecked = TrailingStopToggle.IsChecked = false;
    }

    private bool IsEditingRiskLimit => _riskLimitCommitsPending != 0 ||
        DailyLossLimitInput.IsKeyboardFocusWithin || FatalLossLimitInput.IsKeyboardFocusWithin ||
        DailyProfitTargetInput.IsKeyboardFocusWithin || DailyProfitProtectionLevelInput.IsKeyboardFocusWithin;

    private void BindRiskLimitInput(NumericUpDown input, int currentValue, int maximum,
        Action<int> save, Action<int>? applyLimit = null)
    {
        _riskInputs.Add(input);
        input.Maximum = maximum;
        input.NumberFormat = PortfolioAmount.Russian.NumberFormat;
        input.Value = currentValue;
        input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && input.IsKeyboardFocusWithin &&
                RiskCards.Focus(NavigationMethod.Unspecified))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
        input.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsKeyboardFocusWithinProperty || input.IsKeyboardFocusWithin) return;
            // Let the new focus and the numeric control's text settle before applying the value.
            if (applyLimit is not null) _riskLimitCommitsPending++;
            Dispatcher.UIThread.Post(() =>
            {
                if (applyLimit is not null) _riskLimitCommitsPending--;
                if (!input.IsKeyboardFocusWithin) CommitRiskLimit(input, ref currentValue, save, applyLimit);
            });
        };
    }

    private void EndRiskLimitEditOnOutsidePress(object? sender, PointerPressedEventArgs e)
    {
        var focusedLimit = _riskInputs.Find(input => input.IsKeyboardFocusWithin);
        if (focusedLimit is not null && e.Source is Visual source &&
            source != focusedLimit && !focusedLimit.IsVisualAncestorOf(source))
            RiskCards.Focus(NavigationMethod.Pointer);
    }

    private void CommitRiskLimit(NumericUpDown input, ref int currentLimit, Action<int> save, Action<int>? applyLimit)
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
            if (applyLimit is not null)
            {
                applyLimit(limit);
                if (input == TradeLossLimitInput || input == TrailingStopTriggerLevelInput || input == ProfitProtectionLevelInput)
                    UpdateAutoClose();
                else
                    RestartRiskChecks(input == DailyProfitTargetInput || input == DailyProfitProtectionLevelInput);
            }
            try
            {
                save(limit);
            }
            catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
            {
                ShowAccountSettingsError("Не удалось сохранить параметр риск-менеджмента.");
            }
        }
        if (applyLimit is not null) CheckDailyRisk();
    }

    private void RestartRiskChecks(bool profit)
    {
        if (profit)
        {
            _dailyProfitPeaks = new IntradayPeaks();
            _acknowledgedDailyProfitLevel = DailyProfitLevel.None;
        }
        else
            _acknowledgedDailyLossLevel = DailyLossLevel.None;

        if (_pendingDailyRiskAlert?.IsProfit != profit) return;
        _dailyRiskAlertVersion++;
        _pendingDailyRiskAlert = null;
        if (_polling is null || !_pollingTracksProfit) _intraday?.TryDismissAlert();
    }

    private void SelectDailyRiskAccount(PortfolioAccount? account)
    {
        var accountKey = account is null ? null : _provider.AccountKey(account.Id);
        if (_dailyRiskAccountKey == accountKey) return;
        _dailyRiskAccountKey = accountKey;
        ResetDailyRiskAlerts();
        _intraday?.TryDismissAlert();
    }

    private void ResetDailyRiskAlerts()
    {
        _dailyRiskAlertVersion++;
        _acknowledgedDailyLossLevel = DailyLossLevel.None;
        _acknowledgedDailyProfitLevel = DailyProfitLevel.None;
        _pendingDailyRiskAlert = null;
    }

    private void CheckDailyRisk()
    {
        if (_polling is null || !_pollingTracksProfit || _brokerRequest is not null ||
            AccountPicker.SelectedItem is not PortfolioAccount account) return;

        SelectDailyRiskAccount(account);
        var day = TradeCalendar.MoscowDate(DateTimeOffset.UtcNow);
        if (_riskDay != day)
        {
            _riskDay = day;
            ResetDailyRiskAlerts();
        }

        var key = _provider.AccountKey(account.Id);
        var daily = _dailyProfitDay == day ? _dailyProfit : null;
        if (daily is { } realized) _dailyProfitPeaks.Observe(key, day, realized);
        if (IsEditingRiskLimit) return;

        if (daily is not null)
        {
            var unrealized = _intradayEstimateDay == day ? _intradayEstimate?.Unrealized : null;
            var loss = IntradayRisk.GetDailyLossLevel(daily, unrealized, _dailyLossLimit,
                _intradayValuationPeaks.Get(key, day), _fatalLossLimit);
            var profit = IntradayRisk.GetDailyProfitAlert(daily, unrealized, _dailyProfitPeaks.Get(key, day),
                _dailyProfitTarget, _dailyProfitProtectionLevel);

            var pending = _pendingDailyRiskAlert.GetValueOrDefault();
            if (loss > _acknowledgedDailyLossLevel && loss > pending.Loss)
                _pendingDailyRiskAlert = new(_dailyRiskAlertVersion, day, loss);
            else if (loss == DailyLossLevel.None && pending.Loss == DailyLossLevel.None &&
                     profit.Level > _acknowledgedDailyProfitLevel && profit.Level > pending.Profit.Level)
                _pendingDailyRiskAlert = new(_dailyRiskAlertVersion, day, loss, profit);
        }
        if (_pendingDailyRiskAlert is null && _openDailyRiskAlert is not null)
            _intraday?.TryDismissAlert();
        TryShowDailyRiskAlert();
    }

    private void TryShowDailyRiskAlert()
    {
        if (_closed || IsEditingRiskLimit || MascotToggle.IsChecked != true || _intraday is not { } panel ||
            _pendingDailyRiskAlert is not { } alert || AccountPicker.SelectedItem is not PortfolioAccount account ||
            _provider.AccountKey(account.Id) != _dailyRiskAccountKey ||
            alert.Day != TradeCalendar.MoscowDate(DateTimeOffset.UtcNow)) return;

        var action = GetRiskCloseAction(alert);
        if (_openDailyRiskAlert is { } open)
        {
            if (open != alert && panel.TryUpdateAlert(RiskAlertText(alert), RiskAlertTone(alert), action?.Label))
            {
                _openDailyRiskAlert = alert;
                _openRiskCloseAction = action;
            }
            else if (open.Version == alert.Version && open.Day == alert.Day &&
                     _openRiskCloseAction != action && panel.TrySetAlertAction(action?.Label))
            {
                _openRiskCloseAction = action;
            }
            return;
        }

        _ = ShowDailyRiskAlertAsync(panel, alert, action);
    }

    private async Task ShowDailyRiskAlertAsync(IntradayPanel panel, DailyRiskAlert alert, RiskCloseAction? action)
    {
        _openDailyRiskAlert = alert;
        _openRiskCloseAction = action;
        var result = await panel.ShowAlertAsync(RiskAlertText(alert), RiskAlertTone(alert), action?.Label);
        var shown = _openDailyRiskAlert;
        var acknowledged = result == MascotConfirmationResult.Confirmed;
        if (result == MascotConfirmationResult.AlertActionRequested && _openRiskCloseAction is { } requested &&
            !IsEditingRiskLimit && shown is { } current && current.Version == _dailyRiskAlertVersion &&
            current.Day == TradeCalendar.MoscowDate(DateTimeOffset.UtcNow) && MascotToggle.IsChecked == true &&
            AccountPicker.SelectedItem is PortfolioAccount account && _provider.AccountKey(account.Id) == _dailyRiskAccountKey)
            acknowledged = await ClosePositionsAsync(riskAction: requested);

        _openDailyRiskAlert = null;
        _openRiskCloseAction = null;
        if (acknowledged && shown is { } confirmed && confirmed.Version == _dailyRiskAlertVersion &&
            confirmed.Day == TradeCalendar.MoscowDate(DateTimeOffset.UtcNow))
        {
            // A higher alert may have appeared while trading. Keep it queued.
            if (_pendingDailyRiskAlert == confirmed) _pendingDailyRiskAlert = null;
            if (confirmed.IsProfit)
                _acknowledgedDailyProfitLevel = confirmed.Profit.Level;
            else
                _acknowledgedDailyLossLevel = confirmed.Loss;
        }
        if (result != MascotConfirmationResult.Unavailable)
        {
            TryShowPositionCloseResult();
            TryShowDailyRiskAlert();
        }
    }

    private RiskCloseAction? GetRiskCloseAction(DailyRiskAlert alert) =>
        alert.Profit.Level == DailyProfitLevel.Target || _intradayEstimateDay != alert.Day ? null : _intradayEstimate switch
        {
            { OpenPositionCount: 1 } estimate => new(true, estimate.Position?.InstrumentId),
            { OpenPositionCount: > 1 } => new(false, null),
            _ => null
        };

    private string RiskAlertText(DailyRiskAlert alert) => alert.Loss switch
    {
        DailyLossLevel.None => MascotPhrases.Pick(alert.Profit.Level == DailyProfitLevel.Target
                ? MascotScenario.DailyProfitTarget : MascotScenario.DailyProfitProtection)
            .Replace("{percent}", alert.Profit.Percent.ToString("0.##", PortfolioAmount.Russian), StringComparison.Ordinal),
        DailyLossLevel.Fatal => MascotPhrases.Pick(MascotScenario.FatalLossLimit)
            .Replace("{percent}", _fatalLossLimit.ToString(PortfolioAmount.Russian), StringComparison.Ordinal),
        DailyLossLevel.Warning => MascotPhrases.Pick(MascotScenario.DailyLossWarning),
        _ => MascotPhrases.Pick(MascotScenario.DailyLossLimit)
    };

    private static MascotAlertTone RiskAlertTone(DailyRiskAlert alert) => alert.Loss switch
    {
        DailyLossLevel.None => alert.Profit.Level == DailyProfitLevel.Target ? MascotAlertTone.Success : MascotAlertTone.Warning,
        DailyLossLevel.Fatal => MascotAlertTone.Fatal,
        DailyLossLevel.Warning => MascotAlertTone.Warning,
        _ => MascotAlertTone.Critical
    };
}
