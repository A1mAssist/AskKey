using AskKey.Vault;

namespace AskKeyApp.Tests;

public sealed class LegacyGroupRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReviewAsksOnceAndRecoveryStillAsksSeparately(bool activeSession)
    {
        WithLegacyGroups((vault, store, legacy) =>
        {
            if (activeSession) vault.BeginManagementSession(ManagementAuthenticator.Allow);
            var reasons = new List<string>();
            var fresh = new ManagementAuthenticator(reason => { reasons.Add(reason); return true; });

            var plan = Assert.IsType<LegacyCredentialGroupMigrationPlan>(
                AppHost.PrepareLegacyCredentialGroupReview(vault, fresh));

            Assert.True(vault.HasActiveManagementSession);
            Assert.Equal(new[] { "Review legacy credential groups" }, reasons);
            Assert.Equal(new[] { "Empty group" }, plan.UnverifiedEmptyGroupNames);
            Assert.Equal(legacy, store.ConfigValue(VaultGroups.LegacyConfigKey));
            vault.ConfirmLegacyCredentialGroupMigration(plan, plan.UnverifiedEmptyGroupNames, fresh);
            Assert.Equal(new[] { "Review legacy credential groups", "Recover legacy credential groups" }, reasons);
            Assert.Null(store.ConfigValue(VaultGroups.LegacyConfigKey));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DecliningReviewLeavesTheLegacyRecordUntouched(bool activeSession)
    {
        WithLegacyGroups((vault, store, legacy) =>
        {
            if (activeSession) vault.BeginManagementSession(ManagementAuthenticator.Allow);
            var prompts = 0;
            var error = Assert.Throws<VaultException>(() => AppHost.PrepareLegacyCredentialGroupReview(vault,
                new ManagementAuthenticator(_ => { prompts++; return false; })));

            Assert.Equal(VaultErrorCode.ManagementAuthenticationRequired, error.Code);
            Assert.Equal(1, prompts);
            Assert.Equal(legacy, store.ConfigValue(VaultGroups.LegacyConfigKey));
            Assert.Equal(activeSession, vault.HasActiveManagementSession);
        });
    }

    private static void WithLegacyGroups(Action<Vault, VaultStore, string> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "askkey-group-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var key = new byte[32];
            using var store = new VaultStore(Path.Combine(directory, "vault.db"));
            store.BindCredentialAuthenticationKey(key);
            var legacy = Convert.ToBase64String(VaultCrypto.Encrypt("[\"Empty group\"]", key));
            store.SetConfigValue(VaultGroups.LegacyConfigKey, legacy);
            using var vault = new Vault(store, key, deliveryRoot: Path.Combine(directory, "delivery"));
            test(vault, store, legacy);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
