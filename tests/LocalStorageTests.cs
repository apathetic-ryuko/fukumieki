using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fukumieki.Tests;

[TestClass]
public sealed class LocalStorageTests
{
    [TestMethod]
    public void ThemeDefaultsToDarkForNewSettingsAndKeepsSavedPreferences()
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsTrue(store.ReadPreferences().UseDarkTheme);

        store.SaveActiveAccount("test-account");
        store.SaveTheme(useDarkTheme: false);

        var reopened = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual("test-account", reopened.ReadPreferences().ActiveAccountId);
        Assert.IsFalse(reopened.ReadPreferences().UseDarkTheme);

        File.WriteAllText(profile.SettingsPath, """{"activeAccountId":"older-account"}""");
        Assert.IsFalse(reopened.ReadPreferences().UseDarkTheme);
    }

    [TestMethod]
    public void SavedTokenRequiresCorrectPinAndRemovalAlsoClearsTheCache()
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        const string token = "pretend-broker-token-for-unit-tests";
        const string pin = "1234";
        store.SaveApiToken(new BrokerCredentials("tbank", token), pin);
        var reopened = new LocalSettingsStore(profile.SettingsPath);

        Assert.IsTrue(reopened.ReadPreferences().HasApiToken);
        Assert.IsFalse(File.ReadAllText(profile.SettingsPath).Contains(token, StringComparison.Ordinal));
        var unlocked = reopened.ReadBrokerCredentials(pin);
        Assert.AreEqual(token, unlocked.Token);
        Assert.AreEqual("tbank", unlocked.ProviderId);
        Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => reopened.ReadBrokerCredentials("4321"));

        var oldCache = reopened.CreateTradeHistoryCache();
        var snapshot = new TBankTradeHistoryCache.Snapshot(new DateOnly(2026, 12, 1),
            new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero), []);
        oldCache.Save("test-account", snapshot);
        Assert.IsNotNull(reopened.CreateTradeHistoryCache().Read("test-account"));

        reopened.RemoveApiToken();
        oldCache.Save("test-account", snapshot);

        Assert.IsFalse(reopened.ReadPreferences().HasApiToken);
        Assert.ThrowsExactly<IOException>(() => reopened.ReadBrokerCredentials(pin));
        Assert.IsNull(reopened.CreateTradeHistoryCache().Read("test-account"));
        Assert.IsEmpty(Directory.EnumerateFiles(Path.Combine(profile.Root, "cache", "tbank-trades"), "*.bin"));
    }
}
