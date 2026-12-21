using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Fukumieki;

internal sealed record RiskParameters(int DailyProfitTarget = 10_000, int DailyProfitProtectionLevel = 50,
    int TradeLossLimit = 5_000, int ProfitProtectionLevel = 50, int TrailingStopTriggerLevel = 1);

internal sealed class LocalSettingsStore(string path)
{
    internal const bool DefaultUseDarkTheme = true;
    internal const bool DefaultPreventSleep = true;
    internal const int DefaultIntradayScale = 125;
    internal const int DefaultDailyLossLimit = 10_000;
    internal const int MaxDailyLossLimit = 100_000_000;
    internal const int DefaultFatalLossLimit = 25;
    internal const int MaxFatalLossLimit = 100;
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

    public (string? ActiveAccountId, bool HasApiToken, bool UseDarkTheme, bool ShowMascot, bool PreventSleep,
        int IntradayScale, bool MascotTopmost, int DailyLossLimit, int FatalLossLimit, bool KeepDisplayOn) ReadPreferences()
    {
        var settings = Read();
        return (settings.ActiveAccountId, settings.EncryptedApiToken is not null, settings.UseDarkTheme,
            settings.ShowMascot, settings.PreventSleep, Math.Clamp(settings.IntradayScale, 75, 200), settings.MascotTopmost,
            Math.Clamp(settings.DailyLossLimit, 0, MaxDailyLossLimit),
            Math.Clamp(settings.FatalLossLimit, 0, MaxFatalLossLimit), settings.KeepDisplayOn);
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

    public void SaveMascotVisibility(bool showMascot) =>
        Update(settings => settings with { ShowMascot = showMascot });

    public void SaveMascotTopmost(bool topmost) =>
        Update(settings => settings with { MascotTopmost = topmost });

    public void SaveIntradayScale(int percent) =>
        Update(settings => settings with { IntradayScale = Math.Clamp(percent, 75, 200) });

    public void SaveDailyLossLimit(int limit) =>
        Update(settings => settings with { DailyLossLimit = Math.Clamp(limit, 0, MaxDailyLossLimit) });

    public void SaveFatalLossLimit(int percent) =>
        Update(settings => settings with { FatalLossLimit = Math.Clamp(percent, 0, MaxFatalLossLimit) });

    internal RiskParameters ReadRiskParameters()
    {
        var settings = Read().Risk ?? new RiskParameters();
        return new RiskParameters(
            Math.Clamp(settings.DailyProfitTarget, 0, MaxDailyLossLimit),
            Math.Clamp(settings.DailyProfitProtectionLevel, 0, 100),
            Math.Clamp(settings.TradeLossLimit, 0, MaxDailyLossLimit),
            Math.Clamp(settings.ProfitProtectionLevel, 0, 100),
            Math.Clamp(settings.TrailingStopTriggerLevel, 0, 100));
    }

    private void UpdateRisk(Func<RiskParameters, RiskParameters> update) =>
        Update(settings => settings with { Risk = update(settings.Risk ?? new RiskParameters()) });

    internal void SaveDailyProfitTarget(int target) =>
        UpdateRisk(settings => settings with { DailyProfitTarget = Math.Clamp(target, 0, MaxDailyLossLimit) });

    internal void SaveDailyProfitProtectionLevel(int percent) =>
        UpdateRisk(settings => settings with { DailyProfitProtectionLevel = Math.Clamp(percent, 0, 100) });

    internal void SaveTradeLossLimit(int limit) =>
        UpdateRisk(settings => settings with { TradeLossLimit = Math.Clamp(limit, 0, MaxDailyLossLimit) });

    internal void SaveTrailingStopTriggerLevel(int percent) =>
        UpdateRisk(settings => settings with { TrailingStopTriggerLevel = Math.Clamp(percent, 0, 100) });

    internal void SaveProfitProtectionLevel(int percent) =>
        UpdateRisk(settings => settings with { ProfitProtectionLevel = Math.Clamp(percent, 0, 100) });

    public void SavePreventSleep(bool preventSleep) =>
        Update(settings => settings with { PreventSleep = preventSleep });

    internal void SaveKeepDisplayOn(bool keepDisplayOn) =>
        Update(settings => settings with { KeepDisplayOn = keepDisplayOn });

    public void SaveActiveAccount(string accountId) =>
        Update(settings => settings with { ActiveAccountId = accountId });

    internal string? ReadChartFavoriteGroup() => Read().ChartFavoriteGroupId;

    internal void SaveChartFavoriteGroup(string groupId) =>
        Update(settings => settings with { ChartFavoriteGroupId = groupId });

    internal TrendOptions ReadTrend() => Read().Trend is { Valid: true } options ? options : new();
    internal void SaveTrend(TrendOptions options) => Update(settings => settings with { Trend = options });
    internal ChartInstrument? ReadTrendInstrument() =>
        Read().TrendInstrument is { Id.Length: > 0, Ticker.Length: > 0, Name: not null, ClassCode: not null } instrument
            ? instrument : null;
    internal void SaveTrendInstrument(ChartInstrument instrument) =>
        Update(settings => settings with { TrendInstrument = instrument });
    internal bool ReadKeepCandles() => Read().KeepCandles;
    internal void SaveKeepCandles(bool keep) => Update(settings => settings with { KeepCandles = keep });
    internal CandleCache CreateCandleCache() =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "cache", "tbank-candles"));

    internal PendingMarketClose? ReadPendingMarketClose(string accountKey, string instrumentId) =>
        Read().PendingMarketCloses?.SingleOrDefault(order => order.AccountKey == accountKey && order.InstrumentId == instrumentId);

    internal bool TryReserveMarketClose(PendingMarketClose order)
    {
        var reserved = false;
        Update(settings =>
        {
            var pending = settings.PendingMarketCloses ?? [];
            bool SamePosition(PendingMarketClose item) => item.AccountKey == order.AccountKey && item.InstrumentId == order.InstrumentId;
            if (pending.Any(item => SamePosition(item) && item.SubmissionStarted))
                return settings;
            reserved = true;
            return settings with { PendingMarketCloses = [..pending.Where(item => !SamePosition(item)), order] };
        });
        return reserved;
    }

    internal bool TryBeginMarketCloseSubmission(PendingMarketClose order)
    {
        var started = false;
        Update(settings =>
        {
            var pending = settings.PendingMarketCloses ?? [];
            if (!pending.Contains(order)) return settings;
            started = true;
            return settings with
            {
                PendingMarketCloses = pending.Select(item => item == order ? item with { SubmissionStarted = true } : item).ToArray()
            };
        });
        return started;
    }

    internal void ClearPendingMarketClose(PendingMarketClose order) =>
        Update(settings => settings with
        {
            PendingMarketCloses = settings.PendingMarketCloses?.Where(item => item.RequestId != order.RequestId).ToArray()
        });

    public void RemoveApiToken() =>
        Update(settings =>
        {
            TBankPortfolio.ClearTradeHistory(CreateTradeHistoryCache());
            CreateCandleCache().Clear();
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
        bool UseDarkTheme = false, bool ShowMascot = true, bool PreventSleep = DefaultPreventSleep,
        int IntradayScale = DefaultIntradayScale, bool MascotTopmost = true, int DailyLossLimit = DefaultDailyLossLimit,
        int FatalLossLimit = DefaultFatalLossLimit, PendingMarketClose[]? PendingMarketCloses = null,
        string? ChartFavoriteGroupId = null, TrendOptions? Trend = null, bool KeepCandles = false,
        ChartInstrument? TrendInstrument = null, RiskParameters? Risk = null, bool KeepDisplayOn = false);
}
