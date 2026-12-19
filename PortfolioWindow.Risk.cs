using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Fukumieki;

public sealed partial class PortfolioWindow
{
    private readonly record struct DailyLossAlert(int Version, DateOnly Day, DailyLossLevel Level);

    private readonly IntradayValuationPeaks _intradayValuationPeaks = new();
    private int _dailyLossLimit;
    private int _fatalLossLimit;
    private string? _dailyLossAccountKey;
    private int _dailyLossAlertVersion;
    private DateOnly? _acknowledgedDailyLossDay;
    private DailyLossLevel _acknowledgedDailyLossLevel;
    private DailyLossAlert? _pendingDailyLossAlert;
    private DailyLossAlert? _openDailyLossAlert;

    private void BindRiskLimitInput(NumericUpDown input, int initialValue, int maximum, Action commit)
    {
        input.Maximum = maximum;
        input.NumberFormat = PortfolioAmount.Russian.NumberFormat;
        input.Value = initialValue;
        input.LostFocus += (_, _) => commit();
        input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            commit();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (input.IsKeyboardFocusWithin && e.Source is Visual source &&
                source != input && !input.IsVisualAncestorOf(source))
                commit();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) =>
        {
            if (input.IsKeyboardFocusWithin) commit();
        };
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
    }

    private void RearmDailyLossAlert()
    {
        _dailyLossAlertVersion++;
        _acknowledgedDailyLossDay = null;
        _pendingDailyLossAlert = null;
    }

    private void CheckDailyLossLimit()
    {
        if (_polling is null || !_pollingTracksProfit || _brokerRequest is not null ||
            AccountPicker.SelectedItem is not PortfolioAccount account) return;

        SelectDailyLossAccount(account);
        var day = TradeCalendar.MoscowDate(DateTimeOffset.UtcNow);
        if (_dailyProfitDay == day && _intradayEstimateDay == day)
        {
            var peak = _intradayValuationPeaks.Get(_provider.AccountKey(account.Id), day);
            var level = IntradayRisk.GetDailyLossLevel(_dailyProfit, _intradayEstimate?.Unrealized,
                _dailyLossLimit, peak, _fatalLossLimit);
            var acknowledged = _acknowledgedDailyLossDay == day ? _acknowledgedDailyLossLevel : DailyLossLevel.None;
            if (level > acknowledged && (_pendingDailyLossAlert is null || level > _pendingDailyLossAlert.Value.Level))
                _pendingDailyLossAlert = new DailyLossAlert(_dailyLossAlertVersion, day, level);
        }
        TryShowDailyLossAlert();
    }

    private void TryShowDailyLossAlert()
    {
        if (_closed || MascotToggle.IsChecked != true || _intraday is not { } panel ||
            _pendingDailyLossAlert is not { } alert || AccountPicker.SelectedItem is not PortfolioAccount account ||
            _provider.AccountKey(account.Id) != _dailyLossAccountKey) return;

        if (_openDailyLossAlert is { } open)
        {
            if (open.Level < alert.Level &&
                (alert.Level == DailyLossLevel.Fatal || (open.Version == alert.Version && open.Day == alert.Day)) &&
                panel.TryEscalateAlert(LossAlertText(alert.Level), LossAlertTone(alert.Level)))
                _openDailyLossAlert = alert;
            return;
        }

        _ = ShowDailyLossAlertAsync(panel, alert);
    }

    private async Task ShowDailyLossAlertAsync(IntradayPanel panel, DailyLossAlert alert)
    {
        _openDailyLossAlert = alert;
        var result = await panel.ShowAlertAsync(LossAlertText(alert.Level), LossAlertTone(alert.Level));
        var shown = _openDailyLossAlert;
        _openDailyLossAlert = null;
        if (result == MascotConfirmationResult.Confirmed && shown is { } confirmed && _pendingDailyLossAlert == confirmed)
        {
            _pendingDailyLossAlert = null;
            _acknowledgedDailyLossDay = confirmed.Day;
            _acknowledgedDailyLossLevel = confirmed.Level;
        }
        if (result != MascotConfirmationResult.Unavailable)
            TryShowDailyLossAlert();
    }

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
