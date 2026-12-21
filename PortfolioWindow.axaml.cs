using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Fukumieki;

public sealed partial class PortfolioWindow : Window
{
    private const uint WmPowerBroadcast = 0x0218;
    private const int PbtApmResumeAutomatic = 0x0012;
    private static readonly PortfolioPosition[] DemoPositions =
    [
        new("SBER", "Сбербанк", PortfolioAssetKind.Share, 100m, new(300m, "₽"), new(300m, "₽"), new(0m, "₽"))
    ];

    private readonly LocalSettingsStore _settings;
    private WindowsSleepRequest? _sleepRequest;
    private WindowsSleepRequest? _displayRequest;
    private bool _displayPreferenceSaveFailed;
    private bool _sleepPreferenceSaveFailed;
    private bool _isTokenDialogOpen;
    private bool _hasSavedApiToken;
    private bool _closed;
    private string? _savedAccountId;
    private BrokerProvider _provider = BrokerProviders.Default;
    private IPortfolioBroker? _broker;
    private CancellationTokenSource? _brokerRequest;
    private readonly Dictionary<string, IReadOnlyList<PortfolioPosition>> _positionsByAccount = new(StringComparer.Ordinal);
    private CancellationTokenSource _calendarLifetime = new();
    private ScrollViewer? _viewScroll;
    private Grid? _viewBody;

    public PortfolioWindow() : this(new LocalSettingsStore())
    {
    }

    internal PortfolioWindow(LocalSettingsStore settings)
    {
        _settings = settings;
        _marketClose = new MarketCloseService(settings);
        InitializeComponent();
        IntradayChart.UseSettings(settings);
        TrendChart.UseSettings(settings);
        TrendChart.EnableTrend(settings);
        var (savedAccountId, hasSavedApiToken, useDarkTheme, showMascot, preventSleep, intradayScale, mascotTopmost,
            dailyLossLimit, fatalLossLimit, keepDisplayOn) = ReadPreferences();
        MascotToggle.IsChecked = showMascot;
        MascotTopmostToggle.IsChecked = mascotTopmost;
        MascotTopmostToggle.IsCheckedChanged += ChangeMascotTopmost;
        IntradayScale.Value = intradayScale;
        IntradayScaleValue.Text = $"{intradayScale}%";
        InitializeRiskManagement(dailyLossLimit, fatalLossLimit);
        PreventSleepToggle.IsEnabled = OperatingSystem.IsWindows();
        PreventSleepToggle.IsChecked = PreventSleepToggle.IsEnabled && preventSleep;
        PreventSleepToggle.IsCheckedChanged += ChangeSleepPrevention;
        KeepDisplayOnToggle.IsEnabled = OperatingSystem.IsWindows();
        KeepDisplayOnToggle.IsChecked = KeepDisplayOnToggle.IsEnabled && keepDisplayOn;
        KeepDisplayOnToggle.IsCheckedChanged += ChangeDisplayPrevention;
        ApplyTheme(useDarkTheme);
        _savedAccountId = savedAccountId;
        _hasSavedApiToken = hasSavedApiToken;
        _mascotGreetingReady = !hasSavedApiToken;
        ShowPositions(DemoPositions);
        AccountPicker.SelectionChanged += ChangeAccount;
        AccountViews.TemplateApplied += (_, e) =>
        {
            _viewScroll = e.NameScope.Find<ScrollViewer>("AccountViewScroll");
            _viewBody = e.NameScope.Find<Grid>("AccountViewBody");
            ArrangeIntraday();
        };
        AccountViews.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, AccountViews)) return;
            ApiTokenStatus.IsVisible = false;
            AccountPicker.IsDropDownOpen = false;
            CalendarView.SetActive(AccountViews.SelectedIndex == 1);
            UpdateIntraday();
            InitializeActiveChart();
            if (_viewScroll is not null) _viewScroll.Offset = default;
            IntradayScroll.Offset = default;
        };
        IntradayViews.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, IntradayViews)) return;
            UpdateIntraday();
            InitializeActiveChart();
        };
        SizeChanged += (_, _) => ArrangeIntraday();
        IntradayContent.SizeChanged += (_, _) => ArrangeIntraday();
        MascotOptions.SizeChanged += (_, _) => ArrangeIntraday();
        IntradayScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty) ArrangeIntraday();
        };
        IntradayDock.LayoutUpdated += (_, _) =>
        {
            if (_intraday is { } panel && panel.Parent == IntradayDock && TopLevel.GetTopLevel(panel) is not null)
                _lastDockedOrigin = panel.GetVisibleOrigin();
        };
        ShowDailyPanel.IsCheckedChanged += (_, _) => UpdateIntraday();
        PinPanel.IsCheckedChanged += (_, _) => UpdateIntraday();
        var saveScale = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        saveScale.Tick += (_, _) => SaveScale();
        void SaveScale()
        {
            saveScale.Stop();
            try
            {
                _settings.SaveIntradayScale((int)IntradayScale.Value);
            }
            catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
            {
                if (!_closed) ShowAccountSettingsError("Не удалось сохранить масштаб маскота и табло.");
            }
        }

        IntradayScale.ValueChanged += (_, _) =>
        {
            IntradayScaleValue.Text = $"{IntradayScale.Value:0}%";
            ArrangeIntraday();
            if (_floatingPanel is not null && _intraday is { } panel)
                ShowFloatingPanel(panel, null);
            saveScale.Stop();
            saveScale.Start();
        };
        MascotToggle.IsCheckedChanged += (_, _) =>
        {
            UpdateIntraday();
            try
            {
                _settings.SaveMascotVisibility(MascotToggle.IsChecked == true);
            }
            catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
            {
                ShowAccountSettingsError("Не удалось сохранить настройку маскота.");
            }
        };
        Opened += (_, _) =>
        {
            if (OperatingSystem.IsWindows()) Win32Properties.AddWndProcHookCallback(this, OnPowerBroadcast);
            ApplySleepPrevention();
            _mascotReady = true;
            UpdateIntraday();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            StopAutoClose();
            _autoCloseWindow?.Close();
            if (saveScale.IsEnabled) SaveScale();
            _displayRequest?.Dispose();
            _sleepRequest?.Dispose();
            if (OperatingSystem.IsWindows()) Win32Properties.RemoveWndProcHookCallback(this, OnPowerBroadcast);
            UpdateIntraday();
            _brokerRequest?.Cancel();
            _calendarLifetime.Cancel();
            _calendarLifetime.Dispose();
            _broker?.Dispose();
        };

        UpdateTokenAction();
        if (_hasSavedApiToken)
        {
            Opened += async (_, _) => await ShowTokenDialog(unlock: true);
        }
    }

    private void ChangeSleepPrevention(object? sender, RoutedEventArgs e)
    {
        _sleepPreferenceSaveFailed = false;
        try
        {
            _settings.SavePreventSleep(PreventSleepToggle.IsChecked == true);
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            _sleepPreferenceSaveFailed = true;
        }
        ApplySleepPrevention();
    }

    private void ChangeDisplayPrevention(object? sender, RoutedEventArgs e)
    {
        _displayPreferenceSaveFailed = false;
        try
        {
            _settings.SaveKeepDisplayOn(KeepDisplayOnToggle.IsChecked == true);
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            _displayPreferenceSaveFailed = true;
        }
        ApplySleepPrevention();
    }

    private void ChangeMascotTopmost(object? sender, RoutedEventArgs e)
    {
        var topmost = MascotTopmostToggle.IsChecked == true;
        if (_floatingPanel is { } window) window.Topmost = topmost;

        try
        {
            _settings.SaveMascotTopmost(topmost);
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            ShowAccountSettingsError("Не удалось сохранить настройку «Показывать маскота поверх всех окон».");
        }
    }

    private void ApplySleepPrevention(bool renewRequests = false)
    {
        if (_closed) return;

        if (renewRequests || KeepDisplayOnToggle.IsChecked != true)
        {
            _displayRequest?.Dispose();
            _displayRequest = null;
        }
        if (renewRequests || (PreventSleepToggle.IsChecked != true && KeepDisplayOnToggle.IsChecked != true))
        {
            _sleepRequest?.Dispose();
            _sleepRequest = null;
        }

        var messages = new List<string>();
        if (!OperatingSystem.IsWindows())
        {
            messages.Add("Настройки электропитания доступны в Windows.");
        }
        else
        {
            var keepDisplayOn = KeepDisplayOnToggle.IsChecked == true;
            if (PreventSleepToggle.IsChecked == true || keepDisplayOn)
            {
                _sleepRequest ??= WindowsSleepRequest.TryCreate(WindowsPowerRequestType.SystemRequired);
                if (_sleepRequest is null) messages.Add("Не удалось предотвратить автоматический сон Windows.");
            }
            if (keepDisplayOn)
            {
                _displayRequest ??= WindowsSleepRequest.TryCreate(WindowsPowerRequestType.DisplayRequired);
                if (_displayRequest is null) messages.Add("Не удалось предотвратить автоматическое отключение экрана.");
            }
        }

        if (_sleepPreferenceSaveFailed) messages.Add("Не удалось сохранить настройку сна.");
        if (_displayPreferenceSaveFailed) messages.Add("Не удалось сохранить настройку экрана.");
        var status = messages.Count == 0 ? null : string.Join("\n", messages);
        SleepPreventionStatus.Text = status;
        SleepPreventionStatus.IsVisible = status is not null;
        ToolTip.SetTip(SettingsButton, status ?? "Настройки");
        AutomationProperties.SetHelpText(SettingsButton, status);
    }

    private IntPtr OnPowerBroadcast(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmPowerBroadcast && wParam == PbtApmResumeAutomatic &&
            (PreventSleepToggle.IsChecked == true || KeepDisplayOnToggle.IsChecked == true))
        {
            Dispatcher.UIThread.Post(() => ApplySleepPrevention(renewRequests: true));
        }
        return IntPtr.Zero;
    }

    private void ApplyTheme(bool useDarkTheme)
    {
        Application.Current!.RequestedThemeVariant = useDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        MoonIcon.IsVisible = !useDarkTheme;
        SunIcon.IsVisible = useDarkTheme;
        var action = useDarkTheme ? "Включить светлую тему" : "Включить тёмную тему";
        AutomationProperties.SetName(ThemeButton, action);
        ToolTip.SetTip(ThemeButton, action);
        AutomationProperties.SetHelpText(ThemeButton, null);
    }

    private void ToggleTheme(object? sender, RoutedEventArgs e)
    {
        var useDarkTheme = Application.Current!.RequestedThemeVariant != ThemeVariant.Dark;
        ApplyTheme(useDarkTheme);
        try
        {
            _settings.SaveTheme(useDarkTheme);
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            var message = "Не удалось сохранить тему для следующего запуска.";
            ToolTip.SetTip(ThemeButton, $"{AutomationProperties.GetName(ThemeButton)}. {message}");
            AutomationProperties.SetHelpText(ThemeButton, message);
        }
    }

    private async void ChangeAccount(object? sender, SelectionChangedEventArgs e)
    {
        var account = AccountPicker.SelectedItem as PortfolioAccount;
        ResetActiveRiskManagement();
        if (AccountPicker.IsEnabled) SelectDailyRiskAccount(account);
        IntradayChart.SetPortfolioPositions([]);
        TrendChart.SetPortfolioPositions([]);
        if (account is null)
        {
            StopIntraday();
            _intraday?.Display(null, null, "Нет выбранного счёта");
            return;
        }
        if (AccountPicker.IsEnabled && _broker is { } broker)
        {
            SaveActiveAccount(account);
            CalendarView.SetAccount(broker, account, _calendarLifetime.Token);
            await LoadPositionsAsync(broker, account);
        }
    }

    private void ShowPositions(IReadOnlyList<PortfolioPosition> positions)
    {
        var count = positions.Count;
        if (Positions.ItemsSource is not IEnumerable<PortfolioPosition> current || !current.SequenceEqual(positions))
            Positions.ItemsSource = positions;
        PortfolioLoading.IsVisible = false;
        PortfolioRows.IsEnabled = true;
        TableHeader.IsVisible = count > 0;
        PositionCount.IsVisible = count > 0;
        PositionCount.Text = $"Позиций: {count}";
        PortfolioStatus.IsVisible = count == 0;
        PortfolioStatusText.Text = "Нет открытых позиций";
        RetryBrokerButton.IsVisible = false;
    }

    private void ApplyPortfolio(PortfolioAccount account, BrokerPortfolio portfolio, DateOnly valuationDay)
    {
        account.UpdateValuation(portfolio.Valuation);
        _intradayValuationPeaks.Observe(_provider.AccountKey(account.Id), valuationDay, portfolio.Valuation);
        _positionsByAccount[account.Id] = portfolio.Positions;
        ShowPositions(portfolio.Positions);
        InitializeActiveChart();
    }

    private void ShowPortfolioStatus(string message, bool retry = false)
    {
        ShowPositions([]);
        PortfolioStatusText.Text = message;
        RetryBrokerButton.IsVisible = retry;
    }

    private async Task LoadAccountsAsync(IPortfolioBroker broker)
    {
        StopIntraday();
        AccountPicker.IsEnabled = false;
        AccountPicker.ItemsSource = null;
        CalendarView.SetAccount(broker, null, _calendarLifetime.Token);
        ShowPortfolioStatus("Загружаем счета и оценки …");
        var valuationDay = TradeCalendar.MoscowDate(DateTimeOffset.UtcNow);
        var accounts = await RunBrokerRequestAsync(broker.GetAccountsAsync, "Не удалось загрузить счета.");
        if (accounts is null || _closed || !ReferenceEquals(_broker, broker))
        {
            if (!_closed && ReferenceEquals(_broker, broker)) _intraday?.Display(null, null, "Нет подключения");
            return;
        }

        if (accounts.Length == 0)
        {
            _intraday?.Display(null, null, "Нет доступных счетов");
            ShowPortfolioStatus("Нет доступных брокерских счетов", retry: true);
            return;
        }

        foreach (var account in accounts)
            _intradayValuationPeaks.Observe(_provider.AccountKey(account.Id), valuationDay, account.ValuationAmount);

        var selected = accounts.FirstOrDefault(account =>
            _provider.AccountKey(account.Id) == _savedAccountId ||
            (_provider == BrokerProviders.Default && account.Id == _savedAccountId)) ?? accounts[0];
        AccountPicker.ItemsSource = accounts;
        AccountPicker.SelectedItem = selected;
        AccountPicker.IsEnabled = true;
        SaveActiveAccount(selected);
        CalendarView.SetAccount(broker, selected, _calendarLifetime.Token);
        await LoadPositionsAsync(broker, selected);
    }

    private async Task LoadPositionsAsync(IPortfolioBroker broker, PortfolioAccount account)
    {
        StopIntraday();
        if (_positionsByAccount.TryGetValue(account.Id, out var positions))
            ShowPositions(positions);
        else
        {
            PortfolioRows.IsEnabled = false;
            PortfolioLoading.IsVisible = true;
        }
        var valuationDay = TradeCalendar.MoscowDate(DateTimeOffset.UtcNow);
        var portfolio = await RunBrokerRequestAsync(cancellation => broker.GetPortfolioAsync(account.Id, cancellation),
            "Не удалось загрузить позиции.");
        if (!_closed && ReferenceEquals(_broker, broker) && _brokerRequest is null &&
            ReferenceEquals(AccountPicker.SelectedItem, account))
        {
            if (portfolio is not null)
            {
                ApplyPortfolio(account, portfolio, valuationDay);
            }
            StartIntraday(portfolio, valuationDay);
        }
    }

    private async Task<T?> RunBrokerRequestAsync<T>(Func<CancellationToken, Task<T>> load, string error)
        where T : class
    {
        _brokerRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _brokerRequest = request;
        try
        {
            var result = await load(request.Token);
            return request.IsCancellationRequested ? null : result;
        }
        catch (Exception exception) when (request.IsCancellationRequested &&
                                          exception is OperationCanceledException or BrokerRequestException or ObjectDisposedException)
        {
            return null;
        }
        catch (BrokerRequestException exception)
        {
            var detail = exception.Failure switch
            {
                BrokerFailure.Unauthorized => $"Брокер «{_provider.Name}» отклонил токен. Проверьте его или добавьте новый.",
                BrokerFailure.Forbidden => "У токена нет прав на чтение этих данных.",
                BrokerFailure.Unavailable => $"Брокер «{_provider.Name}» недоступен. Попробуйте ещё раз.",
                BrokerFailure.Throttled => "Слишком много запросов. Попробуйте ещё раз позже.",
                _ => error
            };
            ShowPortfolioStatus(detail, retry: true);
            return null;
        }
        finally
        {
            if (ReferenceEquals(_brokerRequest, request))
            {
                _brokerRequest = null;
            }
        }
    }

    private async void RetryBroker(object? sender, RoutedEventArgs e)
    {
        if (_broker is not { } broker)
        {
            return;
        }

        if (AccountPicker.SelectedItem is PortfolioAccount account)
        {
            await LoadPositionsAsync(broker, account);
        }
        else
        {
            await LoadAccountsAsync(broker);
        }
    }

    private (string? ActiveAccountId, bool HasApiToken, bool UseDarkTheme, bool ShowMascot, bool PreventSleep,
        int IntradayScale, bool MascotTopmost, int DailyLossLimit, int FatalLossLimit, bool KeepDisplayOn) ReadPreferences()
    {
        try
        {
            return _settings.ReadPreferences();
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            ShowAccountSettingsError("Не удалось прочитать локальный конфиг.");
            return (null, false, LocalSettingsStore.DefaultUseDarkTheme, true, LocalSettingsStore.DefaultPreventSleep,
                LocalSettingsStore.DefaultIntradayScale, true, LocalSettingsStore.DefaultDailyLossLimit,
                LocalSettingsStore.DefaultFatalLossLimit, false);
        }
    }

    private void SaveActiveAccount(PortfolioAccount account)
    {
        var key = _provider.AccountKey(account.Id);
        if (_savedAccountId == key)
        {
            return;
        }

        try
        {
            _settings.SaveActiveAccount(key);
            _savedAccountId = key;
            AccountSettingsError.IsVisible = false;
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            ShowAccountSettingsError("Не удалось сохранить выбранный счёт.");
        }
    }

    private void ShowAccountSettingsError(string message)
    {
        AccountSettingsErrorText.Text = $"ⓘ  {message}";
        AccountSettingsError.IsVisible = true;
    }

    private async void AddOrRemoveApiToken(object? sender, RoutedEventArgs e)
    {
        if (_isTokenDialogOpen) return;
        if (_hasSavedApiToken) await ConfirmApiTokenRemovalAsync();
        else await ShowTokenDialog(unlock: false);
    }

    private async void UnlockApiToken(object? sender, RoutedEventArgs e) => await ShowTokenDialog(unlock: true);

    private async Task ConfirmApiTokenRemovalAsync()
    {
        _isTokenDialogOpen = true;
        try
        {
            if (await new RemoveApiTokenDialog().ShowDialog<bool?>(this) == true && !_closed)
            {
                await RemoveApiTokenAsync();
            }
        }
        finally
        {
            _isTokenDialogOpen = false;
        }
    }

    private async Task RemoveApiTokenAsync()
    {
        DisconnectBroker();
        AccountPicker.IsEnabled = false;
        AccountPicker.ItemsSource = null;
        AccountPicker.IsVisible = false;
        CalendarView.SetAccount(null, null, _calendarLifetime.Token);
        DemoAccountInfo.IsVisible = DemoBadge.IsVisible = true;
        ApiTokenStatus.IsVisible = AccountSettingsError.IsVisible = false;
        ShowPositions(DemoPositions);

        try
        {
            await Task.Run(_settings.RemoveApiToken);
            _hasSavedApiToken = false;
            _provider = BrokerProviders.Default;
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            ShowAccountSettingsError("Не удалось завершить удаление API-токена и истории календаря.");
        }
        UpdateTokenAction();
    }

    private void DisconnectBroker()
    {
        ResetActiveRiskManagement();
        SelectDailyRiskAccount(null);
        IntradayChart.SetSource(null);
        TrendChart.SetSource(null);
        StopIntraday();
        _positionsByAccount.Clear();
        _brokerRequest?.Cancel();
        _calendarLifetime.Cancel();
        _calendarLifetime.Dispose();
        _calendarLifetime = new CancellationTokenSource();
        _broker?.Dispose();
        _broker = null;
        _intraday?.Display(null, null, "Нет подключения");
    }

    private void InitializeActiveChart()
    {
        if (!IsIntradayChartActive && AccountViews.SelectedIndex != 3) return;
        var chart = AccountViews.SelectedIndex == 2 ? IntradayChart : TrendChart;
        chart.SetSource(_broker as IInstrumentChartData);
        if (AccountPicker.SelectedItem is not PortfolioAccount account ||
            !_positionsByAccount.TryGetValue(account.Id, out var positions)) return;
        chart.SetPortfolioPositions(positions);
        if (chart != IntradayChart || !chart.NeedsInitialInstrument) return;
        chart.SeedPositions(positions
            .Where(IntradayEstimate.IsOpenInstrument)
            .Select(position => position.ChartInstrument)
            .OfType<ChartInstrument>()
            .DistinctBy(instrument => instrument.Id)
            .ToArray());
    }

    private void DismissApiTokenStatus(object? sender, RoutedEventArgs e) => ApiTokenStatus.IsVisible = false;

    private async Task ShowTokenDialog(bool unlock)
    {
        if (_isTokenDialogOpen)
        {
            return;
        }

        _isTokenDialogOpen = true;
        BrokerCredentials? credentials;
        try
        {
            credentials = await new ApiTokenDialog(unlock, _provider, _settings).ShowDialog<BrokerCredentials?>(this);
        }
        finally
        {
            _isTokenDialogOpen = false;
        }

        if (unlock && !_closed)
        {
            _mascotGreetingReady = true;
            TryGreetMascot();
        }

        if (credentials is null || _closed)
        {
            return;
        }

        if (BrokerProviders.Find(credentials.ProviderId) is not { } provider)
        {
            UpdateTokenAction();
            ShowPortfolioStatus("Брокер сохранённого токена недоступен. Добавьте токен подключённого брокера.");
            return;
        }

        _hasSavedApiToken = true;
        ApiTokenStatus.IsVisible = !unlock && AccountViews.SelectedIndex == 0;
        DisconnectBroker();
        _provider = provider;
        _broker = provider.Connect(credentials.Token, _settings);
        DemoBadge.IsVisible = false;
        DemoAccountInfo.IsVisible = false;
        AccountPicker.IsVisible = true;
        UpdateTokenAction();
        await LoadAccountsAsync(_broker);
    }

    private void UpdateTokenAction()
    {
        TokenActionText.Text = _hasSavedApiToken ? "Удалить API-токен" : "Добавить API-токен";
        TokenActionPlus.IsVisible = !_hasSavedApiToken;
        TokenAction.Classes.Set("primary", !_hasSavedApiToken);
        UnlockTokenAction.IsVisible = _hasSavedApiToken && _broker is null;
        AutomationProperties.SetName(TokenAction, TokenActionText.Text);
    }

}
