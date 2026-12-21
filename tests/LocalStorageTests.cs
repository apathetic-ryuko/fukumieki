using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Fukumieki.Tests;

[TestClass]
public sealed class LocalStorageTests
{
    [TestMethod]
    public void RiskParametersDefaultForOlderSettingsAndPersistIndependently()
    {
        using var profile = new TemporaryProfile();
        File.WriteAllText(profile.SettingsPath, """{"dailyLossLimit":18000,"fatalLossLimit":30}""");
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual(new RiskParameters(10_000, 50, 5_000, 50), store.ReadRiskParameters());

        store.SaveDailyProfitTarget(20_000);
        store.SaveDailyProfitProtectionLevel(70);
        store.SaveTradeLossLimit(3_500);
        store.SaveProfitProtectionLevel(40);
        store.SaveTrailingStopTriggerLevel(3);

        var reopened = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual(new RiskParameters(20_000, 70, 3_500, 40, 3), reopened.ReadRiskParameters());
        Assert.AreEqual(18_000, reopened.ReadPreferences().DailyLossLimit);
        Assert.AreEqual(30, reopened.ReadPreferences().FatalLossLimit);
    }

    [TestMethod]
    public void ExistingRiskSettingsWithoutTriggerUseOnePercent()
    {
        using var profile = new TemporaryProfile();
        File.WriteAllText(profile.SettingsPath, """{"risk":{"tradeLossLimit":3000,"profitProtectionLevel":60}}""");
        Assert.AreEqual(new RiskParameters(10_000, 50, 3_000, 60, 1),
            new LocalSettingsStore(profile.SettingsPath).ReadRiskParameters());
    }

    [TestMethod]
    public void RiskParametersClampAmountsAndPercentages()
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        store.SaveDailyProfitTarget(-1);
        store.SaveDailyProfitProtectionLevel(101);
        store.SaveTradeLossLimit(100_000_001);
        store.SaveProfitProtectionLevel(-1);
        store.SaveTrailingStopTriggerLevel(101);
        Assert.AreEqual(new RiskParameters(0, 100, 100_000_000, 0, 100), store.ReadRiskParameters());
        store.SaveTrailingStopTriggerLevel(-1);
        Assert.AreEqual(0, store.ReadRiskParameters().TrailingStopTriggerLevel);
    }

    [TestMethod]
    public void FatalLossLimitDefaultsForOlderSettingsAndPersistsWithinBounds()
    {
        using var profile = new TemporaryProfile();
        File.WriteAllText(profile.SettingsPath, """{"dailyLossLimit":18000}""");
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual(25, store.ReadPreferences().FatalLossLimit);

        store.SaveFatalLossLimit(30);
        var reopened = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual(30, reopened.ReadPreferences().FatalLossLimit);
        Assert.AreEqual(18_000, reopened.ReadPreferences().DailyLossLimit);

        store.SaveFatalLossLimit(101);
        Assert.AreEqual(100, reopened.ReadPreferences().FatalLossLimit);
        store.SaveFatalLossLimit(-1);
        Assert.AreEqual(0, reopened.ReadPreferences().FatalLossLimit);
    }

    [TestMethod]
    public void DailyLossLimitDefaultsForOlderSettingsAndPersistsWithinBounds()
    {
        using var profile = new TemporaryProfile();
        File.WriteAllText(profile.SettingsPath, """{"showMascot":false}""");
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual(10_000, store.ReadPreferences().DailyLossLimit);

        store.SaveDailyLossLimit(123_456);
        var reopened = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual(123_456, reopened.ReadPreferences().DailyLossLimit);
        Assert.IsFalse(reopened.ReadPreferences().ShowMascot);

        store.SaveDailyLossLimit(-1);
        Assert.AreEqual(0, reopened.ReadPreferences().DailyLossLimit);
        store.SaveDailyLossLimit(100_000_001);
        Assert.AreEqual(100_000_000, reopened.ReadPreferences().DailyLossLimit);
    }

    [TestMethod]
    public void MascotTopmostDefaultsForOlderSettingsAndPersists()
    {
        using var profile = new TemporaryProfile();
        File.WriteAllText(profile.SettingsPath, """{"intradayScale":160}""");
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsTrue(store.ReadPreferences().MascotTopmost);

        store.SaveMascotTopmost(false);
        var preferences = new LocalSettingsStore(profile.SettingsPath).ReadPreferences();
        Assert.IsFalse(preferences.MascotTopmost);
        Assert.AreEqual(160, preferences.IntradayScale);
    }

    [TestMethod]
    public void IntradayScaleDefaultsForOlderSettingsAndPersists()
    {
        using var profile = new TemporaryProfile();
        File.WriteAllText(profile.SettingsPath, """{"showMascot":false}""");
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.AreEqual(125, store.ReadPreferences().IntradayScale);

        store.SaveIntradayScale(160);
        var preferences = new LocalSettingsStore(profile.SettingsPath).ReadPreferences();
        Assert.AreEqual(160, preferences.IntradayScale);
        Assert.IsFalse(preferences.ShowMascot);
    }

    [TestMethod]
    public void MascotVisibilityDefaultsToOnAndPersistsAcrossRestarts()
    {
        using var profile = new TemporaryProfile();
        File.WriteAllText(profile.SettingsPath, """{"activeAccountId":"older-account"}""");
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsTrue(store.ReadPreferences().ShowMascot);

        store.SaveMascotVisibility(false);
        var reopened = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsFalse(reopened.ReadPreferences().ShowMascot);
        Assert.AreEqual("older-account", reopened.ReadPreferences().ActiveAccountId);

        reopened.SaveMascotVisibility(true);
        Assert.IsTrue(store.ReadPreferences().ShowMascot);
    }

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
    public void KeepDisplayOnDefaultsToOffAndPersistsIndependentlyOfSleepPreference()
    {
        using var profile = new TemporaryProfile();
        File.WriteAllText(profile.SettingsPath, """{"preventSleep":false}""");
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsFalse(store.ReadPreferences().KeepDisplayOn);

        store.SaveKeepDisplayOn(true);
        var reopened = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsTrue(reopened.ReadPreferences().KeepDisplayOn);
        Assert.IsFalse(reopened.ReadPreferences().PreventSleep);

        reopened.SavePreventSleep(true);
        Assert.IsTrue(store.ReadPreferences().KeepDisplayOn);
        store.SaveKeepDisplayOn(false);
        Assert.IsFalse(reopened.ReadPreferences().KeepDisplayOn);
        Assert.IsTrue(reopened.ReadPreferences().PreventSleep);
    }

    [TestMethod]
    public void SleepPreventionDefaultsToOnAndPersistsAcrossRestarts()
    {
        using var profile = new TemporaryProfile();
        var store = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsTrue(store.ReadPreferences().PreventSleep);

        File.WriteAllText(profile.SettingsPath, """{"activeAccountId":"older-account"}""");
        Assert.IsTrue(store.ReadPreferences().PreventSleep);

        store.SavePreventSleep(false);
        var reopened = new LocalSettingsStore(profile.SettingsPath);
        Assert.IsFalse(reopened.ReadPreferences().PreventSleep);
        Assert.AreEqual("older-account", reopened.ReadPreferences().ActiveAccountId);

        reopened.SavePreventSleep(true);
        Assert.IsTrue(store.ReadPreferences().PreventSleep);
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
