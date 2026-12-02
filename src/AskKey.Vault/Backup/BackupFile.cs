using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AskKey.Vault;

public enum BackupError { InvalidRecoveryKey, RecoveryKeyTypo, CannotOpen, NewerVersion, InvalidContents, TooLarge, LibraryChanged }

public sealed class BackupException(BackupError error) : Exception(error.ToString())
{
    public BackupError Error { get; } = error;
}

internal static class BackupFile
{
    internal const int MaximumBytes = 128 * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "AskKeyBackup"u8;
    private static int HeaderLength => Magic.Length + 2 + 32;

    internal static byte[] Seal(BackupSnapshot snapshot, BackupRecoveryKey recovery)
    {
        var plaintext = snapshot.Encode();
        if (plaintext.Length > MaximumBytes - HeaderLength - 28)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new BackupException(BackupError.TooLarge);
        }
        var file = new byte[HeaderLength + 12 + plaintext.Length + 16];
        Magic.CopyTo(file);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(Magic.Length), 1);
        var salt = file.AsSpan(Magic.Length + 2, 32);
        RandomNumberGenerator.Fill(salt);
        var key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, recovery.Secret, key, salt, "AskKey backup payload key"u8);
        try
        {
            var nonce = file.AsSpan(HeaderLength, 12);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, file.AsSpan(HeaderLength + 12, plaintext.Length), file.AsSpan(file.Length - 16),
                file.AsSpan(0, HeaderLength));
            return file;
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal static BackupSnapshot Open(byte[] file, BackupRecoveryKey recovery)
    {
        if (file.Length > MaximumBytes) throw new BackupException(BackupError.TooLarge);
        if (file.Length < Magic.Length + 2 || !file.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new BackupException(BackupError.CannotOpen);
        var version = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(Magic.Length, 2));
        if (version > 1) throw new BackupException(BackupError.NewerVersion);
        if (version != 1 || file.Length < HeaderLength + 28) throw new BackupException(BackupError.CannotOpen);
        var plaintext = new byte[file.Length - HeaderLength - 28];
        var key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, recovery.Secret, key,
            file.AsSpan(Magic.Length + 2, 32), "AskKey backup payload key"u8);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(file.AsSpan(HeaderLength, 12), file.AsSpan(HeaderLength + 12, plaintext.Length),
                file.AsSpan(file.Length - 16), plaintext, file.AsSpan(0, HeaderLength));
            return BackupSnapshot.Decode(plaintext);
        }
        catch (CryptographicException) { throw new BackupException(BackupError.CannotOpen); }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plaintext); }
    }
}
