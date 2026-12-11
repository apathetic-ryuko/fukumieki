using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Fukumieki;

public sealed partial class PortfolioWindow : Window
{
    private static readonly PortfolioPosition[] DemoPositions =
    [
        new("SBER", "Сбербанк", PortfolioAssetKind.Share, 100m, new(300m, "₽"), new(300m, "₽"), new(0m, "₽"))
    ];

    private readonly LocalSettingsStore _settings = new();
    private MascotWindow? _mascot;
    private bool _isTokenDialogOpen;
    private bool _hasSavedApiToken;
    private bool _closed;
    private string? _savedAccountId;
    private BrokerProvider _provider = BrokerProviders.Default;
    private IPortfolioBroker? _broker;
    private CancellationTokenSource? _brokerRequest;

    public PortfolioWindow()
    {
        InitializeComponent();
        var (savedAccountId, hasSavedApiToken) = ReadPreferences();
        _savedAccountId = savedAccountId;
        _hasSavedApiToken = hasSavedApiToken;
        ShowPositions(DemoPositions);
        AccountPicker.SelectionChanged += ChangeAccount;
        Closed += (_, _) =>
        {
            _closed = true;
            _brokerRequest?.Cancel();
            _broker?.Dispose();
        };

        UpdateTokenAction();
        if (_hasSavedApiToken)
        {
            Opened += async (_, _) => await ShowTokenDialog(unlock: true);
        }
    }

    private async void ChangeAccount(object? sender, SelectionChangedEventArgs e)
    {
        if (AccountPicker.IsEnabled && _broker is { } broker &&
            AccountPicker.SelectedItem is PortfolioAccount account)
        {
            SaveActiveAccount(account);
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

    private (string? ActiveAccountId, bool HasApiToken) ReadPreferences()
    {
        try
        {
            return _settings.ReadPreferences();
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error))
        {
            ShowAccountSettingsError("Не удалось прочитать локальный конфиг.");
            return (null, false);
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

    private async void AddApiToken(object? sender, RoutedEventArgs e) =>
        await ShowTokenDialog(_hasSavedApiToken && _broker is null);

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
            credentials = await new ApiTokenDialog(unlock, _provider).ShowDialog<BrokerCredentials?>(this);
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
            _hasSavedApiToken = false;
            UpdateTokenAction();
            ShowPortfolioStatus("Брокер сохранённого токена недоступен. Добавьте токен подключённого брокера.");
            return;
        }

        _hasSavedApiToken = true;
        ApiTokenStatusText.Text = unlock
            ? "✓  API-токен разблокирован"
            : "✓  API-токен сохранён локально";
        ApiTokenStatus.IsVisible = true;
        _brokerRequest?.Cancel();
        _broker?.Dispose();
        _provider = provider;
        _broker = provider.Connect(credentials.Token);
        DemoBadge.IsVisible = false;
        DemoAccountInfo.IsVisible = false;
        AccountPicker.IsVisible = true;
        UpdateTokenAction();
        await LoadAccountsAsync(_broker);
    }

    private void UpdateTokenAction()
    {
        TokenActionText.Text = _hasSavedApiToken && _broker is null
            ? "Разблокировать API-токен"
            : "Добавить API-токен";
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
