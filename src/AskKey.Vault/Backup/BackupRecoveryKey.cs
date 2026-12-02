using System.Security.Cryptography;

namespace AskKey.Vault;

internal sealed class BackupRecoveryKey : IDisposable
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    internal byte[] Secret { get; }
    public string Text { get; }

    private BackupRecoveryKey(byte[] secret)
    {
        Secret = secret;
        var bits = new bool[140];
        for (var bit = 0; bit < 128; bit++) bits[bit] = (secret[bit / 8] & (1 << (7 - bit % 8))) != 0;
        var checksum = Checksum(secret);
        for (var bit = 0; bit < 12; bit++) bits[128 + bit] = (checksum & (1 << (11 - bit))) != 0;
        var symbols = new char[28];
        for (var i = 0; i < symbols.Length; i++)
        {
            var value = 0;
            for (var j = 0; j < 5; j++) value = (value << 1) | (bits[i * 5 + j] ? 1 : 0);
            symbols[i] = Alphabet[value];
        }
        Text = string.Join('-', Enumerable.Range(0, 7).Select(i => new string(symbols, i * 4, 4)));
        Array.Clear(bits);
        Array.Clear(symbols);
    }

    internal static BackupRecoveryKey Generate() => new(RandomNumberGenerator.GetBytes(16));

    internal static BackupRecoveryKey Parse(string text)
    {
        var symbols = text.Where(c => c != '-' && !char.IsWhiteSpace(c)).Select(char.ToUpperInvariant)
            .Select(c => c is 'I' or 'L' ? '1' : c == 'O' ? '0' : c).ToArray();
        if (symbols.Length != 28 || symbols.Any(c => !Alphabet.Contains(c)))
            throw new BackupException(BackupError.InvalidRecoveryKey);
        var bytes = new byte[16];
        var checksum = 0;
        for (var bit = 0; bit < 140; bit++)
        {
            var value = (Alphabet.IndexOf(symbols[bit / 5]) >> (4 - bit % 5)) & 1;
            if (bit < 128) bytes[bit / 8] |= (byte)(value << (7 - bit % 8));
            else checksum = (checksum << 1) | value;
        }
        Array.Clear(symbols);
        if (checksum == Checksum(bytes)) return new(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        throw new BackupException(BackupError.RecoveryKeyTypo);
    }

    private static int Checksum(byte[] secret)
    {
        var register = 0;
        foreach (var value in secret)
        for (var bit = 7; bit >= 0; bit--)
        {
            var feedback = ((register >> 11) ^ (value >> bit)) & 1;
            register = (register << 1) & 0xfff;
            if (feedback != 0) register ^= 0x80f;
        }
        return register;
    }

    public override string ToString() => "BackupRecoveryKey(redacted)";
    public void Dispose() => CryptographicOperations.ZeroMemory(Secret);
}
