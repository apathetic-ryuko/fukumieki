using System;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Fukumieki;

public sealed partial class ApiTokenDialog : Window
{
    private readonly LocalSettingsStore _settings;
    private readonly bool _unlock;
    private readonly BrokerProvider _provider;

    public ApiTokenDialog() : this(unlock: false, BrokerProviders.Default, new LocalSettingsStore())
    {
    }

    internal ApiTokenDialog(bool unlock, BrokerProvider provider, LocalSettingsStore settings)
    {
        _unlock = unlock;
        _provider = provider;
        _settings = settings;
        InitializeComponent();
        if (unlock)
        {
            Title = DialogHeading.Text = "Разблокировать API-токен";
            DialogDescription.Text = "Введите PIN-код сохранённого токена.";
            TokenFields.IsVisible = PinConfirmationFields.IsVisible = false;
            SubmitButton.Content = "Разблокировать";
        }

        Opened += (_, _) => (unlock ? PinInput : TokenInput).Focus();
        Closed += (_, _) =>
        {
            TokenInput.Clear();
            PinInput.Clear();
            PinConfirmation.Clear();
        };
    }

    private void ClearError(object? sender, TextChangedEventArgs e)
    {
        if (sender is TextBox field)
        {
            field.Classes.Remove("invalid");
        }

        TokenError.IsVisible = false;
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();

    private void Submit(object? sender, RoutedEventArgs e)
    {
        var token = TokenInput.Text?.Trim() ?? "";
        var pin = PinInput.Text ?? "";
        if (!_unlock && token.Length == 0)
        {
            ShowError("Введите API-токен.", TokenInput);
            return;
        }

        if (!LocalSettingsStore.IsValidPin(pin))
        {
            ShowError("Введите четыре цифры от 0 до 9.", PinInput);
            return;
        }

        if (!_unlock && pin != PinConfirmation.Text)
        {
            ShowError("PIN-коды не совпадают.", PinConfirmation);
            return;
        }

        try
        {
            BrokerCredentials credentials;
            if (_unlock)
            {
                credentials = _settings.ReadBrokerCredentials(pin);
            }
            else
            {
                credentials = new BrokerCredentials(_provider.Id, token);
                _settings.SaveApiToken(credentials, pin);
            }

            Close(credentials);
        }
        catch (AuthenticationTagMismatchException) when (_unlock)
        {
            ShowError("Неверный PIN-код или повреждены данные токена.", PinInput);
        }
        catch (Exception error) when (LocalSettingsStore.IsStorageError(error) ||
                                      error is CryptographicException or FormatException or PlatformNotSupportedException)
        {
            ShowError(_unlock ? "Не удалось прочитать API-токен." : "Не удалось сохранить API-токен.");
        }
    }

    private void ShowError(string message, TextBox? field = null)
    {
        TokenErrorText.Text = $"ⓘ  {message}";
        TokenError.IsVisible = true;
        field?.Classes.Add("invalid");
        field?.Focus();
    }
}
