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

namespace Fukumieki;

public sealed partial class PortfolioWindow : Window
{
    private static readonly PortfolioPosition[] DemoPositions =
    [
        new("SBER", "Сбербанк", PortfolioAssetKind.Share, 100m, new(300m, "₽"), new(300m, "₽"), new(0m, "₽"))
    ];

    private readonly LocalSettingsStore _settings;
    private MascotWindow? _mascot;
    private bool _isTokenDialogOpen;
    private bool _hasSavedApiToken;
    private bool _closed;
    private string? _savedAccountId;
    private BrokerProvider _provider = BrokerProviders.Default;
    private IPortfolioBroker? _broker;
    private CancellationTokenSource? _brokerRequest;
    private CancellationTokenSource _calendarLifetime = new();
    private ScrollViewer? _viewScroll;
    private Grid? _viewBody;

    public PortfolioWindow() : this(new LocalSettingsStore())
    {
    }

    internal PortfolioWindow(LocalSettingsStore settings)
    {
        _settings = settings;
        InitializeComponent();
        var (savedAccountId, hasSavedApiToken, useDarkTheme) = ReadPreferences();
        ApplyTheme(useDarkTheme);
        _savedAccountId = savedAccountId;
        _hasSavedApiToken = hasSavedApiToken;
        ShowPositions(DemoPositions);
        AccountPicker.SelectionChanged += ChangeAccount;
        AccountViews.TemplateApplied += (_, e) =>
        {
            _viewScroll = e.NameScope.Find<ScrollViewer>("AccountViewScroll");
            _viewBody = e.NameScope.Find<Grid>("AccountViewBody");
            UpdateViewSpacing(AccountViews.SelectedIndex == 1);
        };
        AccountViews.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, AccountViews)) return;
            var calendar = AccountViews.SelectedIndex == 1;
            ApiTokenStatus.IsVisible = false;
            PortfolioActions.IsVisible = PortfolioHeading.IsVisible = PortfolioArtwork.IsVisible = AccountCaption.IsVisible = !calendar;
            AccountHeader.HorizontalAlignment = calendar
                ? Avalonia.Layout.HorizontalAlignment.Left
                : Avalonia.Layout.HorizontalAlignment.Stretch;
            AccountPanel.Margin = calendar ? new Thickness(8, 4) : new Thickness(24, 16);
            AccountPicker.IsDropDownOpen = false;
            CalendarView.SetActive(calendar);
            UpdateViewSpacing(calendar);
            if (_viewScroll is not null) _viewScroll.Offset = default;
        };
        Closed += (_, _) =>
        {
            _closed = true;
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

    private void UpdateViewSpacing(bool calendar)
    {
        if (_viewScroll is not null)
        {
            _viewScroll.VerticalScrollBarVisibility = calendar ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        }
        if (_viewBody is null) return;
        _viewBody.Margin = calendar ? new Thickness(24, 8, 24, 12) : new Thickness(24, 16, 24, 24);
        _viewBody.RowSpacing = calendar ? 8 : 16;
    }

    private async void ChangeAccount(object? sender, SelectionChangedEventArgs e)
    {
        if (AccountPicker.IsEnabled && _broker is { } broker &&
            AccountPicker.SelectedItem is PortfolioAccount account)
        {
            SaveActiveAccount(account);
            CalendarView.SetAccount(broker, account, _calendarLifetime.Token);
            await LoadPositionsAsync(broker, account);
        }
    }

    private void ShowPositions(IReadOnlyList<PortfolioPosition> positions)
    {
        var count = positions.Count;
        Positions.ItemsSource = positions;
        TableHeader.IsVisible = count > 0;
        PositionCount.IsVisible = count > 0;
        PositionCount.Text = $"Позиций: {count}";
        PortfolioStatus.IsVisible = count == 0;
        PortfolioStatusText.Text = "Нет открытых позиций";
        RetryBrokerButton.IsVisible = false;
    }

    private void ShowPortfolioStatus(string message, bool retry = false)
    {
        ShowPositions([]);
        PortfolioStatusText.Text = message;
        RetryBrokerButton.IsVisible = retry;
    }

    private async Task LoadAccountsAsync(IPortfolioBroker broker)
    {
        AccountPicker.IsEnabled = false;
        AccountPicker.ItemsSource = null;
        CalendarView.SetAccount(broker, null, _calendarLifetime.Token);
        ShowPortfolioStatus("Загружаем счета и оценки …");
        var accounts = await RunBrokerRequestAsync(broker.GetAccountsAsync, "Не удалось загрузить счета.");
        if (accounts is null || _closed || !ReferenceEquals(_broker, broker))
        {
            return;
        }

        if (accounts.Length == 0)
        {
            ShowPortfolioStatus("Нет доступных брокерских счетов", retry: true);
            return;
        }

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
        ShowPortfolioStatus("Загружаем позиции …");
        var portfolio = await RunBrokerRequestAsync(cancellation => broker.GetPortfolioAsync(account.Id, cancellation),
            "Не удалось загрузить позиции.");
        if (portfolio is not null && !_closed && ReferenceEquals(_broker, broker) &&
            ReferenceEquals(AccountPicker.SelectedItem, account))
        {
            account.UpdateValuation(portfolio.Valuation);
            ShowPositions(portfolio.Positions);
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

    private (string? ActiveAccountId, bool HasApiToken, bool UseDarkTheme) ReadPreferences()
    {
        try
        {
            return _settings.ReadPreferences();
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            ShowAccountSettingsError("Не удалось прочитать локальный конфиг.");
            return (null, false, LocalSettingsStore.DefaultUseDarkTheme);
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
        _brokerRequest?.Cancel();
        _calendarLifetime.Cancel();
        _calendarLifetime.Dispose();
        _calendarLifetime = new CancellationTokenSource();
        _broker?.Dispose();
        _broker = null;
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
        ApiTokenStatusText.Text = unlock
            ? "✓  API-токен разблокирован"
            : "✓  API-токен сохранён локально";
        ApiTokenStatus.IsVisible = true;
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

    private void ToggleMascot(object? sender, RoutedEventArgs e)
    {
        if (MascotToggle.IsChecked != true)
        {
            _mascot?.Hide();
            return;
        }

        if (_mascot is null)
        {
            _mascot = new MascotWindow();
            _mascot.Closed += (_, _) =>
            {
                _mascot = null;
                MascotToggle.IsChecked = false;
            };
        }

        _mascot.Show();
    }
}
