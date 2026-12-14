using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Fukumieki;

internal sealed class LocalSettingsStore(string path)
{
    internal const bool DefaultUseDarkTheme = true;
    private const int InstallationKeySize = 32;
    private readonly string _keyPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "keys", "api-token.key");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public LocalSettingsStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "Fukumieki", "settings.json"))
    {
    }

    public (string? ActiveAccountId, bool HasApiToken, bool UseDarkTheme) ReadPreferences()
    {
        var settings = Read();
        return (settings.ActiveAccountId, settings.EncryptedApiToken is not null, settings.UseDarkTheme);
    }

    public BrokerCredentials ReadBrokerCredentials(string pin)
    {
        ValidatePin(pin);
        var settings = Read();
        var encrypted = settings.EncryptedApiToken ?? throw new IOException("No API token is saved.");
        var key = ReadInstallationKey();
        try
        {
            var token = ApiTokenProtection.Decrypt(encrypted, pin, key, settings.ApiTokenBrokerId);
            return new BrokerCredentials(settings.ApiTokenBrokerId, token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public void SaveTheme(bool useDarkTheme) =>
        Update(settings => settings with { UseDarkTheme = useDarkTheme });

    public void SaveActiveAccount(string accountId) =>
        Update(settings => settings with { ActiveAccountId = accountId });

    public void RemoveApiToken() =>
        Update(settings =>
        {
            TBankPortfolio.ClearTradeHistory(CreateTradeHistoryCache());
            return settings with { EncryptedApiToken = null, ApiTokenBrokerId = null };
        });

    internal TBankTradeHistoryCache CreateTradeHistoryCache() =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "cache", "tbank-trades"));

    public void SaveApiToken(BrokerCredentials credentials, string pin)
    {
        ValidatePin(pin);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentials.Token);
        Update(settings =>
        {
            var key = ReadOrCreateInstallationKey();
            try
            {
                return settings with
                {
                    EncryptedApiToken = ApiTokenProtection.Encrypt(credentials.Token, pin, key, credentials.ProviderId),
                    ApiTokenBrokerId = credentials.ProviderId
                };
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        });
    }

    public static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException;

    public static bool IsValidPin(string? pin) =>
        pin is { Length: 4 } && pin.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0;

    private static void ValidatePin(string pin)
    {
        if (!IsValidPin(pin))
        {
            throw new ArgumentException("The PIN must contain four ASCII digits.", nameof(pin));
        }
    }

    private byte[] ReadInstallationKey()
    {
        using var file = File.OpenRead(_keyPath);
        if (file.Length != InstallationKeySize)
        {
            throw new IOException("Invalid API token installation key.");
        }

        var key = new byte[InstallationKeySize];
        try
        {
            file.ReadExactly(key);
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private byte[] ReadOrCreateInstallationKey()
    {
        try
        {
            return ReadInstallationKey();
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return CreateInstallationKey();
        }
    }

    private byte[] CreateInstallationKey()
    {
        var key = RandomNumberGenerator.GetBytes(InstallationKeySize);
        try
        {
            WriteAtomically(_keyPath, file => file.Write(key));
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private Settings Read()
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Settings>(file, JsonOptions) ?? throw new JsonException();
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Settings(UseDarkTheme: DefaultUseDarkTheme);
        }
    }

    private void Update(Func<Settings, Settings> update)
    {
        var pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))));
        using var mutex = new Mutex(false, $"Fukumieki.Settings.{pathHash}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2)))
            {
                throw new IOException("The local settings file is busy.");
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited. The mutex is now owned by this writer.
        }

        try
        {
            var settings = update(Read());
            WriteAtomically(path, file => JsonSerializer.Serialize(file, settings, JsonOptions));
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal static void WriteAtomically(string destination, Action<FileStream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        var temporaryPath = $"{destination}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var file = new FileStream(temporaryPath, options))
            {
                write(file);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private sealed record Settings(string? ActiveAccountId = null, string? EncryptedApiToken = null, string? ApiTokenBrokerId = null,
        bool UseDarkTheme = false);
}
