using AskKey.Broker.Approval;

namespace AskKey.Vault;

public sealed partial class Vault
{
    public void UpdateCredentialGroup(string id, string? groupName, ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        AuthorizeManagement(authenticator, CredentialManagementCopy.ManageReason);
        var key = RequireKey();
        var group = CredentialName.OptionalDisplayName(groupName);
        PerformCredentialMutation(id, () =>
        {
            var existing = Store.FetchCredential(id) ?? throw VaultException.NotFound(id);
            existing.EncryptedGroupName = group is null ? null : VaultCrypto.Encrypt(group, key);
            existing.UpdatedAt = Timestamp(CurrentDate);
            Store.UpdateCredential(existing);
            return 0;
        });
    }

    public List<string> ListCredentialGroups()
    {
        RequireManagementSession();
        return CredentialGroupNames(RequireKey());
    }

    internal List<string> CredentialGroupNames(byte[] key)
    {
        var groups = new HashSet<string>(Store.StoredCredentialGroups(key),
            StringComparer.Ordinal);
        groups.UnionWith(CredentialMemberGroupNames(key));
        return groups.OrderBy(value => value, StringComparer.Ordinal).ToList();
    }

    private IEnumerable<string> CredentialMemberGroupNames(byte[] key)
        => Store.FetchAllCredentialsIncludingRecycled()
            .Where(record => record.EncryptedGroupName is not null)
            .Select(record => VaultCrypto.Decrypt(record.EncryptedGroupName!, key));

    public bool HasLegacyCredentialGroups
    {
        get
        {
            _ = RequireKey();
            return Store.ConfigValue(VaultGroups.LegacyConfigKey) is not null;
        }
    }

    public LegacyCredentialGroupMigrationPlan? PrepareLegacyCredentialGroupMigration(ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        if (!HasLegacyCredentialGroups) return null;
        if (!authenticator.Confirm("Review legacy credential groups"))
            throw VaultException.ManagementAuthenticationRequired();
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            RequireManagementSession();
            var key = RequireKey();
            return Store.RunTransaction<LegacyCredentialGroupMigrationPlan?>(() =>
            {
                var legacy = Store.ConfigValueInTransaction(VaultGroups.LegacyConfigKey);
                if (legacy is null) return null;
                var trusted = new HashSet<string>(VaultGroups.StoredGroups(
                    Store.ConfigValueInTransaction(VaultGroups.ConfigKey), key), StringComparer.Ordinal);
                trusted.UnionWith(CredentialMemberGroupNames(key));
                var normalized = trusted.Select(CredentialName.Normalized).ToHashSet(StringComparer.Ordinal);
                var candidates = VaultGroups.LegacyGroupsForReview(legacy, key)
                    .Where(name => !normalized.Contains(CredentialName.Normalized(name)))
                    .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal);
                return new LegacyCredentialGroupMigrationPlan(this, key, CredentialLibraryState(), candidates);
            });
        }
        finally { AgentAccessGate.EndExclusiveChange(wasPaused); }
    }

    public void ConfirmLegacyCredentialGroupMigration(LegacyCredentialGroupMigrationPlan plan,
        IReadOnlyList<string> selectedNames, ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        if (!ReferenceEquals(plan.Owner, this) || selectedNames.Count > plan.UnverifiedEmptyGroupNames.Count)
            throw VaultException.Changed();
        var selected = selectedNames.ToArray();
        if (selected.Any(name => !plan.UnverifiedEmptyGroupNames.Contains(name, StringComparer.Ordinal)))
            throw VaultException.Changed();
        if (!authenticator.Confirm("Recover legacy credential groups"))
            throw VaultException.ManagementAuthenticationRequired();
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            RequireManagementSession();
            var key = RequireKey();
            Store.RunTransaction(() =>
            {
                if (!ReferenceEquals(key, plan.LibraryKey) || CredentialLibraryState() != plan.ExpectedState)
                    throw VaultException.Changed();
                var groups = new HashSet<string>(VaultGroups.StoredGroups(
                    Store.ConfigValueInTransaction(VaultGroups.ConfigKey), key), StringComparer.Ordinal);
                groups.UnionWith(CredentialMemberGroupNames(key));
                groups.UnionWith(selected);
                Store.SetConfigValueInTransaction(VaultGroups.ConfigKey, VaultGroups.Encrypt(
                    groups.OrderBy(name => name, StringComparer.Ordinal), key));
                Store.SetConfigValueInTransaction(VaultGroups.LegacyConfigKey, null);
                return 0;
            });
            NotifySnapshotRelevantChange();
        }
        finally { AgentAccessGate.EndExclusiveChange(wasPaused); }
    }

    public void DiscardLegacyCredentialGroups(ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        if (!authenticator.Confirm("Discard unreadable legacy credential groups"))
            throw VaultException.ManagementAuthenticationRequired();
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            RequireManagementSession();
            _ = RequireKey();
            Store.RunTransaction(() =>
            {
                Store.SetConfigValueInTransaction(VaultGroups.LegacyConfigKey, null);
                return 0;
            });
            NotifySnapshotRelevantChange();
        }
        finally { AgentAccessGate.EndExclusiveChange(wasPaused); }
    }

    public void CreateCredentialGroup(string rawName, ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        AuthorizeManagement(authenticator, CredentialManagementCopy.ManageReason);
        var key = RequireKey();
        var name = CredentialName.DisplayName(rawName);
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            _ = Store.EditCredentialGroup(name, key, deleting: false, Timestamp(CurrentDate));
            NotifySnapshotRelevantChange();
        }
        finally
        {
            AgentAccessGate.EndExclusiveChange(paused: wasPaused);
        }
    }

    public void DeleteCredentialGroup(string rawName, ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        AuthorizeManagement(authenticator, CredentialManagementCopy.ManageReason);
        var key = RequireKey();
        var name = CredentialName.DisplayName(rawName);
        var deliveryManager = FileDeliveryManager.Get();
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            var matchingIds = Store.EditCredentialGroup(name, key, deleting: true, Timestamp(CurrentDate));
            foreach (var id in matchingIds)
            {
                BrokerRequests.CancelPending(id);
                ApprovalRequests.CancelPending(id);
                deliveryManager.Revoke(id);
            }
            NotifySnapshotRelevantChange();
        }
        finally
        {
            AgentAccessGate.EndExclusiveChange(paused: wasPaused);
        }
    }

    public List<ManagedTextCredential> ListRecycledTextCredentials()
    {
        RequireManagementSession();
        var key = RequireKey();
        return Store.FetchRecycledCredentials()
            .Select(record => ManagedCredential(record, key, includeSecrets: false))
            .ToList();
    }

    public void RestoreRecycledTextCredential(string id, ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        AuthorizeManagement(authenticator, CredentialManagementCopy.ManageReason);
        _ = RequireKey();
        PerformRecycledCredentialMutation(id, () =>
        {
            Store.RestoreCredential(id);
            return 0;
        });
    }

    public void PermanentlyDeleteRecycledTextCredential(string id, ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        AuthorizeManagement(authenticator, CredentialManagementCopy.ManageReason);
        _ = RequireKey();
        PerformRecycledCredentialMutation(id, () =>
        {
            Store.DeleteRecycledCredential(id);
            return 0;
        });
    }

    public int PurgeRecycledTextCredentials(DateTimeOffset olderThan, ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        AuthorizeManagement(authenticator, CredentialManagementCopy.ManageReason);
        _ = RequireKey();
        var cutoff = olderThan - TimeSpan.FromDays(30);
        var removed = Store.PurgeRecycledCredentials(Timestamp(cutoff));
        if (removed > 0) NotifySnapshotRelevantChange();
        return removed;
    }

    public int PurgeExpiredRecycledCredentials()
    {
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            var cutoff = CurrentDate - TimeSpan.FromDays(30);
            var removed = Store.PurgeRecycledCredentials(Timestamp(cutoff));
            if (removed > 0) NotifySnapshotRelevantChange();
            return removed;
        }
        finally
        {
            AgentAccessGate.EndExclusiveChange(paused: wasPaused);
        }
    }

    private void PerformRecycledCredentialMutation(string id, Func<int> mutation)
    {
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            _ = mutation();
            BrokerRequests.CancelPending(id);
            ApprovalRequests.CancelPending(id);
            NotifySnapshotRelevantChange();
        }
        finally
        {
            AgentAccessGate.EndExclusiveChange(paused: wasPaused);
        }
    }
}
