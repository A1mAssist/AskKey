using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AskKey.Vault;

public static class VaultGroups
{
    public const string ConfigKey = "credential_groups_v2";
    public const string LegacyConfigKey = "credential_groups";
    internal const int MaximumLegacyReviewGroups = 256;
    internal const int MaximumLegacyReviewCharacters = 2 * 1024 * 1024;
    private static readonly byte[] KeyInfo = Encoding.UTF8.GetBytes("AskKey credential groups v2");
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("AskKey config\0" + ConfigKey);

    public static string Encrypt(IEnumerable<string> groups, byte[] key)
    {
        var groupKey = EncryptionKey(key);
        try
        {
            return Convert.ToBase64String(VaultCrypto.Encrypt(
                JsonSerializer.SerializeToUtf8Bytes(groups), groupKey, AssociatedData));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(groupKey);
        }
    }

    public static IReadOnlyList<string> StoredGroups(string? value, byte[] key)
    {
        if (value is null) return Array.Empty<string>();
        byte[] encrypted;
        try
        {
            encrypted = Convert.FromBase64String(value);
        }
        catch (FormatException exception)
        {
            throw VaultException.Database("Credential groups are invalid.", exception);
        }
        var groupKey = EncryptionKey(key);
        byte[] plaintext;
        try
        {
            plaintext = VaultCrypto.DecryptData(encrypted, groupKey, AssociatedData);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(groupKey);
        }
        try
        {
            return JsonSerializer.Deserialize<List<string>>(plaintext)
                ?? throw VaultException.Database("Credential groups are invalid.");
        }
        catch (JsonException exception)
        {
            throw VaultException.Database("Credential groups are invalid.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal static IReadOnlyList<string> LegacyGroupsForReview(string value, byte[] key)
    {
        if (value.Length > MaximumLegacyReviewCharacters)
            throw VaultException.Database("Legacy credential groups exceed the review limit. The original configuration has been retained.");
        try
        {
            var plaintext = VaultCrypto.DecryptData(Convert.FromBase64String(value), key);
            try
            {
                var groups = JsonSerializer.Deserialize<List<string>>(plaintext);
                if (groups is null || groups.Count > MaximumLegacyReviewGroups
                    || groups.Any(name => name is null || CredentialName.DisplayName(name) != name))
                    throw VaultException.Database("Legacy credential groups cannot be reviewed safely. The original configuration has been retained.");
                return groups;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw VaultException.Database("Legacy credential groups are invalid. The original configuration has been retained.", exception);
        }
    }

    private static byte[] EncryptionKey(byte[] key)
    {
        if (key.Length != VaultCrypto.KeyByteCount)
        {
            throw new VaultException(VaultErrorCode.DecryptionFailed,
                "The credential group encryption key is invalid.");
        }
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, key, VaultCrypto.KeyByteCount, Array.Empty<byte>(), KeyInfo);
    }
}
