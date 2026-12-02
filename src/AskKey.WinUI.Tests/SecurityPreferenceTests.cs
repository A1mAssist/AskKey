using AskKey.Vault;

namespace AskKeyApp.Tests;

public sealed class SecurityPreferenceTests
{
    [Fact]
    public void SavingUsesTheEditedValuesAndPersistsTheAuthenticatedPolicy()
    {
        var directory = Path.Combine(Path.GetTempPath(), "askkey-preferences-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var key = new byte[32];
            using (var store = new VaultStore(Path.Combine(directory, "vault.db")))
            {
                store.BindCredentialAuthenticationKey(key);
                using var vault = new Vault(store, key, deliveryRoot: Path.Combine(directory, "delivery"));
                var preferences = new Preferences(directory);
                preferences.AdoptSecurityPolicy(vault.EffectivePolicy);
                preferences.ReadApprovalAuthenticationEnabled = false;
                preferences.TimedAllowanceEnabled = false;
                preferences.EndTimedAllowancesOnLock = true;
                preferences.DefaultTimedAllowanceMinutes = 15;
                preferences.SessionTimeoutSeconds = 3600;
                preferences.SaveSecuritySettings(vault, ManagementAuthenticator.Allow);
                Assert.False(vault.EffectivePolicy.ReadApprovalAuthenticationEnabled);
                Assert.False(vault.EffectivePolicy.TimedAllowanceEnabled);
                Assert.True(vault.EffectivePolicy.EndTimedAllowancesOnLock);
                Assert.Equal(15, vault.EffectivePolicy.DefaultTimedAllowanceMinutes);
                Assert.Equal(3600, vault.EffectivePolicy.SessionTimeoutSeconds);
                Assert.True(preferences.EndTimedAllowancesOnLock);
                Assert.Equal(3600, preferences.SessionTimeoutSeconds);
            }
            using var reopenedStore = new VaultStore(Path.Combine(directory, "vault.db"));
            reopenedStore.BindCredentialAuthenticationKey(new byte[32]);
            var reopened = AgentAccessPolicy.Load(reopenedStore.ConfigValue, reopenedStore.SetConfigValue,
                new byte[32], isNewLibrary: false);
            Assert.True(reopened.EndTimedAllowancesOnLock);
            Assert.Equal(3600, reopened.SessionTimeoutSeconds);
            Assert.False(reopened.ReadApprovalAuthenticationEnabled);
            Assert.False(reopened.TimedAllowanceEnabled);
            Assert.Equal(15, reopened.DefaultTimedAllowanceMinutes);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
