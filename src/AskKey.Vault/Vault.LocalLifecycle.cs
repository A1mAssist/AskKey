using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AskKey.Vault;

public enum LocalVaultEraseLanguage
{
    SimplifiedChinese,
    English,
}

public static class LocalVaultEraseLanguageExtensions
{
    public static string ConfirmationText(this LocalVaultEraseLanguage language) => language switch
    {
        LocalVaultEraseLanguage.SimplifiedChinese => "抹除",
        _ => "ERASE",
    };
}

public enum LocalVaultEraseState
{
    Confirmed,
    OperationsQuiesced,
    DeliveriesCleared,
    BackupsStopped,
    DataDeleted,
    KeyDeleted,
}

public interface ILocalVaultEraseJournalStore
{
    LocalVaultEraseState? Load();
    void Save(LocalVaultEraseState state);
    void Clear();
}

/// <summary>
/// Port of FileLocalVaultEraseJournalStore. The journal is private, regular-file
/// only, and saved through a flushed temporary file before replacement.
/// </summary>
public sealed class FileLocalVaultEraseJournalStore : ILocalVaultEraseJournalStore, IDisposable
{
    private sealed record Envelope(int Version, string State, byte[] Nonce, byte[] Tag);
    private const int MaximumSize = 4096;
    private static readonly byte[] TagLabel = "AskKey local erase journal v1\0"u8.ToArray();
    private readonly string _path;
    private readonly byte[]? _authenticationKey;
    private byte[]? _nonce;

    public FileLocalVaultEraseJournalStore(string path, ReadOnlySpan<byte> vaultKey = default)
    {
        _path = path;
        if (!vaultKey.IsEmpty)
        {
            if (vaultKey.Length != VaultCrypto.KeyByteCount) throw Invalid();
            _authenticationKey = new byte[32];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, vaultKey, _authenticationKey, salt: [],
                info: "AskKey local erase journal key v1\0"u8);
        }
    }

    public string Path => _path;

    public LocalVaultEraseState? Load()
    {
        if (!File.Exists(_path))
        {
            if (Directory.Exists(_path)) throw Invalid();
            return null;
        }
        try
        {
            var info = new FileInfo(_path);
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || info.LinkTarget is not null || !PrivateFileSystem.IsPrivateFile(_path))
            {
                throw Invalid();
            }
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumSize || _authenticationKey is null) throw Invalid();
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            var record = JsonSerializer.Deserialize<Envelope>(bytes) ?? throw Invalid();
            if (record.Version != 1 || record.Nonce is not { Length: 32 }
                || record.Tag is not { Length: 32 }) throw Invalid();
            var state = record.State switch
            {
                "confirmed" => LocalVaultEraseState.Confirmed,
                "operationsQuiesced" => LocalVaultEraseState.OperationsQuiesced,
                "deliveriesCleared" => LocalVaultEraseState.DeliveriesCleared,
                "backupsStopped" => LocalVaultEraseState.BackupsStopped,
                "dataDeleted" => LocalVaultEraseState.DataDeleted,
                "keyDeleted" => LocalVaultEraseState.KeyDeleted,
                _ => throw Invalid(),
            };
            if (!CryptographicOperations.FixedTimeEquals(record.Tag, Tag(state, record.Nonce)))
                throw Invalid();
            _nonce = record.Nonce;
            return state;
        }
        catch (LocalVaultEraseException)
        {
            throw;
        }
        catch (Exception)
        {
            throw Invalid();
        }
    }

    public void Save(LocalVaultEraseState state)
    {
        if (_authenticationKey is null || Directory.Exists(_path)) throw Invalid();
        if (File.Exists(_path) && (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
            throw Invalid();
        var directory = System.IO.Path.GetDirectoryName(_path)
            ?? throw VaultException.Database("The local erase journal path is invalid.");
        PrivateFileSystem.CreatePrivateDirectory(directory);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = PrivateFileSystem.CreatePrivateFile(temporary, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            {
                _nonce ??= RandomNumberGenerator.GetBytes(32);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(
                    new Envelope(1, WireValue(state), _nonce, Tag(state, _nonce)));
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            PrivateFileSystem.ApplyFile(_path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Clear()
    {
        if (Directory.Exists(_path)) throw Invalid();
        if (File.Exists(_path)) File.Delete(_path);
    }

    public void Dispose()
    {
        if (_authenticationKey is not null) CryptographicOperations.ZeroMemory(_authenticationKey);
    }

    private byte[] Tag(LocalVaultEraseState state, byte[] nonce)
    {
        var stateBytes = Encoding.UTF8.GetBytes(WireValue(state));
        var payload = new byte[TagLabel.Length + nonce.Length + stateBytes.Length];
        TagLabel.CopyTo(payload, 0);
        nonce.CopyTo(payload, TagLabel.Length);
        stateBytes.CopyTo(payload, TagLabel.Length + nonce.Length);
        return HMACSHA256.HashData(_authenticationKey ?? throw Invalid(), payload);
    }

    private static string WireValue(LocalVaultEraseState state) => state switch
    {
        LocalVaultEraseState.Confirmed => "confirmed",
        LocalVaultEraseState.OperationsQuiesced => "operationsQuiesced",
        LocalVaultEraseState.DeliveriesCleared => "deliveriesCleared",
        LocalVaultEraseState.BackupsStopped => "backupsStopped",
        LocalVaultEraseState.DataDeleted => "dataDeleted",
        LocalVaultEraseState.KeyDeleted => "keyDeleted",
        _ => throw Invalid(),
    };

    private static LocalVaultEraseException Invalid()
        => new(LocalVaultEraseError.InvalidJournal);
}

/// <summary>In-memory journal used by tests and synthetic lifecycle harnesses.</summary>
public sealed class MemoryLocalVaultEraseJournalStore : ILocalVaultEraseJournalStore
{
    private LocalVaultEraseState? _state;

    public LocalVaultEraseState? State
    {
        get => _state;
        set => _state = value;
    }

    public LocalVaultEraseState? Load() => _state;
    public void Save(LocalVaultEraseState state) => _state = state;
    public void Clear() => _state = null;
}

public sealed partial class Vault
{
    private readonly object _localEraseLock = new();
    public bool HasUnverifiedLocalEraseJournal { get; private set; }

    public void KeepLocalLibrary(ManagementAuthenticator authenticator)
    {
        if (!authenticator.Confirm("Keep the local Ask Key vault"))
            throw new LocalVaultEraseException(LocalVaultEraseError.AuthenticationRequired);
        lock (_localEraseLock)
        {
            using var journal = new FileLocalVaultEraseJournalStore(
                _configuration.LocalEraseJournalFile, RequireKey());
            journal.Clear();
            HasUnverifiedLocalEraseJournal = false;
        }
    }

    public void EraseLocalLibrary(string confirmation, LocalVaultEraseLanguage language,
        ManagementAuthenticator authenticator)
    {
        RequireManagementSession();
        if (!authenticator.Confirm("Erase the local Ask Key vault"))
        {
            throw new LocalVaultEraseException(LocalVaultEraseError.AuthenticationRequired);
        }
        if (confirmation != language.ConfirmationText())
        {
            throw new LocalVaultEraseException(LocalVaultEraseError.ConfirmationMismatch);
        }

        lock (_localEraseLock)
        {
            using var journal = new FileLocalVaultEraseJournalStore(
                _configuration.LocalEraseJournalFile, RequireKey());
            // A fresh confirmation supersedes an old, possibly unverified request.
            journal.Save(LocalVaultEraseState.Confirmed);
            HasUnverifiedLocalEraseJournal = false;
            RecoverLocalEraseForward(journal);
        }
    }

    /// <summary>
    /// Erases the local library without the vault key. A forgotten passphrase leaves no
    /// key to authenticate with, and the ciphertext is unrecoverable; the typed
    /// confirmation is the gate.
    /// </summary>
    public void ResetLocalLibrary(string confirmation, LocalVaultEraseLanguage language)
    {
        if (confirmation != language.ConfirmationText())
        {
            throw new LocalVaultEraseException(LocalVaultEraseError.ConfirmationMismatch);
        }

        var resetKey = RandomNumberGenerator.GetBytes(VaultCrypto.KeyByteCount);
        try
        {
            lock (_localEraseLock)
            {
                // No vault key is available: only this confirmed process can resume the reset.
                using var journal = new FileLocalVaultEraseJournalStore(
                    _configuration.LocalEraseJournalFile, resetKey);
                journal.Save(LocalVaultEraseState.Confirmed);
                HasUnverifiedLocalEraseJournal = false;
                RecoverLocalEraseForward(journal);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(resetKey);
        }
    }

    public void RecoverInterruptedLocalErase()
    {
        lock (_localEraseLock)
        {
            using var journal = new FileLocalVaultEraseJournalStore(
                _configuration.LocalEraseJournalFile, Key ?? []);
            if (journal.Load() is null) return;
            RecoverLocalEraseForward(journal);
        }
    }

    private void RecoverLocalEraseAfterUnlock()
    {
        try
        {
            RecoverInterruptedLocalErase();
            HasUnverifiedLocalEraseJournal = false;
        }
        catch (LocalVaultEraseException error) when (error.Error == LocalVaultEraseError.InvalidJournal)
        {
            // Preserve the library; only a new authenticated user decision may discard or erase it.
            HasUnverifiedLocalEraseJournal = true;
        }
    }

    private void RecoverLocalEraseForward(ILocalVaultEraseJournalStore journal)
    {
        while (journal.Load() is { } state)
        {
            switch (state)
            {
                case LocalVaultEraseState.Confirmed:
                    QuiesceForLocalErase();
                    journal.Save(LocalVaultEraseState.OperationsQuiesced);
                    break;
                case LocalVaultEraseState.OperationsQuiesced:
                    CleanupRuntimeFileDeliveries();
                    if (HasRuntimeFileCleanupFailures)
                    {
                        throw VaultException.Database(
                            "Temporary credential cleanup must finish before local erase.");
                    }
                    journal.Save(LocalVaultEraseState.DeliveriesCleared);
                    break;
                case LocalVaultEraseState.DeliveriesCleared:
                case LocalVaultEraseState.BackupsStopped:
                    DeleteEncryptedLocalData();
                    journal.Save(LocalVaultEraseState.DataDeleted);
                    break;
                case LocalVaultEraseState.DataDeleted:
                    DeleteAllLocalKeyMaterial();
                    journal.Save(LocalVaultEraseState.KeyDeleted);
                    break;
                case LocalVaultEraseState.KeyDeleted:
                    journal.Clear();
                    break;
                default:
                    throw new LocalVaultEraseException(LocalVaultEraseError.InvalidJournal);
            }
        }
    }

    private void QuiesceForLocalErase()
    {
        var wasPaused = AgentAccessGate.BeginExclusiveChange();
        try
        {
            BrokerRequests.PauseAndCancelAll();
            ApprovalRequests.PauseAndCancelAll();
        }
        finally
        {
            AgentAccessGate.EndExclusiveChange(paused: true);
        }
        _ = wasPaused;
    }

    private void DeleteEncryptedLocalData()
    {
        CloseStoreForLocalErase();
        var directory = _configuration.ApplicationSupportDirectory;
        if (Directory.Exists(directory))
        {
            var info = new DirectoryInfo(directory);
            if (info.LinkTarget is not null)
            {
                info.Delete();
            }
            else
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        else if (File.Exists(directory))
        {
            throw VaultException.Database("The local library path is not a directory.");
        }
    }

    private void DeleteAllLocalKeyMaterial()
    {
        _keyStore.DeleteLegacyKey();
        _keyStore.DeletePendingKey();
        _keyStore.DeleteAppKey();
        FinishLocalErase();
    }
}
