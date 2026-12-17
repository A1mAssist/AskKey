using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AskKey.Vault;

public sealed partial class Vault
{
    public BackupExport ExportBackup(ManagementAuthenticator authenticator, string appVersion)
    {
        RequireManagementSession();
        AuthorizeManagement(authenticator, CredentialManagementCopy.ExportBackupReason);
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            RequireManagementSession();
            var key = RequireKey();
            using var snapshot = Store.RunTransaction(() => new BackupSnapshot(CurrentDate, appVersion,
                CredentialGroupNames(key).DistinctBy(CredentialName.Normalized).ToArray(),
                Store.FetchAllCredentialsIncludingRecycled().Select(r => BackupCredential(r, key)).ToArray()));
            using var recovery = BackupRecoveryKey.Generate();
            return new BackupExport(BackupFile.Seal(snapshot, recovery), recovery.Text);
        }
        finally { AgentAccessGate.EndExclusiveChange(wasPaused); }
    }

    public BackupImportPlan PrepareBackupImport(string path, string recoveryKey, string renameSuffix = "from backup")
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > BackupFile.MaximumBytes) throw new BackupException(BackupError.TooLarge);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return PrepareBackupImport(bytes, recoveryKey, renameSuffix);
    }

    public BackupImportPlan PrepareBackupImport(byte[] file, string recoveryKey, string renameSuffix = "from backup")
    {
        RequireBackupImportAccess();
        using var recovery = BackupRecoveryKey.Parse(recoveryKey);
        using var snapshot = BackupFile.Open(file, recovery);
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            RequireBackupImportAccess();
            var key = RequireKey();
            return Store.RunTransaction(() => PlanBackup(snapshot, key, CredentialName.DisplayName(renameSuffix)));
        }
        finally { AgentAccessGate.EndExclusiveChange(wasPaused); }
    }

    public void ImportBackup(BackupImportPlan plan, ManagementAuthenticator authenticator)
    {
        if (!ReferenceEquals(plan.Owner, this)) throw new BackupException(BackupError.LibraryChanged);
        AuthorizeManagement(authenticator, CredentialManagementCopy.ImportBackupReason);
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            RequireBackupImportAccess();
            var key = RequireKey();
            Store.RunTransaction(() =>
            {
                if (plan.Committed || !ReferenceEquals(key, plan.LibraryKey) || CredentialLibraryState() != plan.ExpectedState)
                    throw new BackupException(BackupError.LibraryChanged);
                foreach (var record in plan.Records)
                {
                    // Recheck retention at commit if the preview was left open overnight.
                    if (record.DeletedAt is { } deleted && ParseExpiry(deleted) <= CurrentDate - TimeSpan.FromDays(30))
                        throw new BackupException(BackupError.LibraryChanged);
                    record.UpdatedAt = Timestamp(CurrentDate);
                    Store.InsertCredentialInTransaction(record);
                }
                if (plan.NewGroupCount > 0)
                    Store.SetConfigValueInTransaction(VaultGroups.ConfigKey,
                        VaultGroups.Encrypt(plan.Groups, key));
                return 0;
            });
            plan.Committed = true;
            NotifySnapshotRelevantChange();
        }
        finally { AgentAccessGate.EndExclusiveChange(wasPaused); }
    }

    private void RequireBackupImportAccess()
    {
        _ = RequireKey();
        if (Store.FetchAllCredentialsIncludingRecycled().Count > 0) RequireManagementSession();
    }

    private string CredentialLibraryState()
        => JsonSerializer.Serialize(new
        {
            rows = Store.FetchAllCredentialsIncludingRecycled().OrderBy(r => r.Id, StringComparer.Ordinal)
                .Select(r => new { r.Id, r.AuthenticationTag }),
            groups = Store.ConfigValueInTransaction(VaultGroups.ConfigKey),
            legacyGroups = Store.ConfigValueInTransaction(VaultGroups.LegacyConfigKey),
        });

    private BackupImportPlan PlanBackup(BackupSnapshot snapshot, byte[] key, string renameSuffix)
    {
        var expectedState = CredentialLibraryState();
        using var current = new BackupSnapshot(CurrentDate, "", CredentialGroupNames(key),
            Store.FetchAllCredentialsIncludingRecycled().Select(r => BackupCredential(r, key)).ToArray());
        var names = current.Credentials.ToDictionary(c => CredentialName.Normalized(c.Name), StringComparer.Ordinal);
        var groups = current.Groups.DistinctBy(CredentialName.Normalized)
            .ToDictionary(CredentialName.Normalized, StringComparer.Ordinal);
        var previousGroupCount = groups.Count;
        var records = new List<CredentialRecord>();
        var renamed = new List<string>();
        var skipped = 0;
        var downgraded = 0;
        var importedGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var credential in snapshot.Credentials)
        {
            var name = credential.Name;
            var normalized = CredentialName.Normalized(name);
            if (credential.DeletedAt is { } deleted && (deleted <= CurrentDate - TimeSpan.FromDays(30) || names.ContainsKey(normalized)))
            { skipped++; continue; }
            var duplicate = false;
            for (var number = 1; names.TryGetValue(CredentialName.Normalized(name), out var existing); number++)
            {
                if (credential.SameContent(existing)) { duplicate = true; break; }
                name = BackupConflictName(credential.Name, renameSuffix, number);
            }
            if (duplicate) { skipped++; continue; }
            if (name != credential.Name) renamed.Add(name);
            string? group = null;
            if (credential.Group is { } incoming)
            {
                var normalizedGroup = CredentialName.Normalized(incoming);
                if (!groups.TryGetValue(normalizedGroup, out group)) groups.Add(normalizedGroup, group = incoming);
                importedGroups.Add(normalizedGroup);
            }
            if (credential.Permission == CredentialPermission.Allowed) downgraded++;
            records.Add(PrepareBackupRecord(credential with { Name = name, Group = group }, key));
            names.Add(CredentialName.Normalized(name), credential with { Name = name });
        }
        foreach (var group in snapshot.Groups)
        {
            var normalized = CredentialName.Normalized(group);
            var members = snapshot.Credentials.Where(c => c.Group is { } g && CredentialName.Normalized(g) == normalized).ToArray();
            if (members.Length > 0 && members.All(c => c.Permission == CredentialPermission.Hidden) && !importedGroups.Contains(normalized))
                continue;
            groups.TryAdd(normalized, group);
        }
        return new(this, key, records, groups.Values.ToArray(), expectedState, skipped, downgraded,
            groups.Count - previousGroupCount, renamed, snapshot.CreatedAt);
    }

    private CredentialRecord PrepareBackupRecord(BackupCredential c, byte[] key)
    {
        var id = Guid.NewGuid().ToString();
        var permission = c.Permission == CredentialPermission.Hidden ? CredentialPermission.Hidden : CredentialPermission.Ask;
        var record = c.Kind switch
        {
            CredentialPayloadKind.Text => PreparedRecord(new TextCredentialInput
            {
                Name = c.Name, Value = ((CredentialComponentValue.Text)c.Components[0].Value).Value,
                EnvironmentVariable = c.Components[0].Delivery.Variable, UsageInstructions = c.UsageInstructions,
                PrivateNotes = c.PrivateNotes, GroupName = c.Group, Permission = permission, ExpiresAt = c.ExpiresAt,
            }, id, key, null),
            CredentialPayloadKind.File => PreparedFileRecord(new FileCredentialInput
            {
                Name = c.Name, Snapshot = new FileImport.FrozenFile(((CredentialComponentValue.File)c.Components[0].Value).Filename,
                    ((CredentialComponentValue.File)c.Components[0].Value).Bytes),
                EnvironmentVariable = c.Components[0].Delivery.Variable, UsageInstructions = c.UsageInstructions,
                PrivateNotes = c.PrivateNotes, GroupName = c.Group, Permission = permission, ExpiresAt = c.ExpiresAt,
            }, id, key, null),
            _ => PreparedBundleRecord(new BundleCredentialInput
            {
                Name = c.Name, Components = c.Components, UsageInstructions = c.UsageInstructions,
                PrivateNotes = c.PrivateNotes, GroupName = c.Group, Permission = permission, ExpiresAt = c.ExpiresAt,
            }, id, key, null),
        };
        record.CreatedAt = Timestamp(c.CreatedAt);
        record.DeletedAt = c.DeletedAt is { } deleted ? Timestamp(deleted) : null;
        return record;
    }

    private BackupCredential BackupCredential(CredentialRecord record, byte[] key)
        => new(VaultCrypto.Decrypt(record.EncryptedDisplayName, key),
            CredentialPayloadKindExtensions.TryParse(record.PayloadKind, out var kind) ? kind : throw new BackupException(BackupError.InvalidContents),
            CredentialComponents(record, key), VaultCrypto.Decrypt(record.EncryptedUsageInstructions, key),
            VaultCrypto.Decrypt(record.EncryptedPrivateNotes, key),
            record.EncryptedGroupName is null ? null : VaultCrypto.Decrypt(record.EncryptedGroupName, key),
            CredentialPermissionExtensions.TryParse(record.Permission, out var permission) ? permission : throw new BackupException(BackupError.InvalidContents),
            record.ExpiresAt is null ? null : ParseExpiry(record.ExpiresAt), ParseExpiry(record.CreatedAt), ParseExpiry(record.UpdatedAt),
            record.DeletedAt is null ? null : ParseExpiry(record.DeletedAt));

    private static string BackupConflictName(string original, string suffix, int number)
    {
        var tail = number == 1 ? $" ({suffix})" : $" ({suffix} {number})";
        var indexes = StringInfo.ParseCombiningCharacters(original);
        var count = Math.Min(indexes.Length, CredentialName.MaximumLength - new StringInfo(tail).LengthInTextElements);
        while (count > 0)
        {
            var name = original[..(count == indexes.Length ? original.Length : indexes[count])] + tail;
            if (Encoding.UTF8.GetByteCount(name) <= CredentialName.BrokerLimitsFieldBytes) return CredentialName.DisplayName(name);
            count--;
        }
        throw new BackupException(BackupError.InvalidContents);
    }
}
