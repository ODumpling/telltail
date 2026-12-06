using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TellTail.Migration;

/// <summary>
/// The encrypted envelope of a metadata backup: AES-256-GCM with a key derived from a passphrase by PBKDF2-HMAC-SHA256.
/// Layout (version 1): the magic <c>TTBACKUP</c>, a version byte, a key-derivation byte (1 = PBKDF2-HMAC-SHA256), the
/// iteration count (4 bytes, big-endian), a random 16-byte salt and a random 12-byte nonce, then the ciphertext and the
/// 16-byte tag. The whole header is authenticated (associated data), so changing any of it fails decryption like a
/// wrong passphrase does.
/// </summary>
public static class BackupCipher
{
    public const int Version = 1;

    /// <summary>PBKDF2-HMAC-SHA256 iterations for new archives (OWASP's recommendation).</summary>
    public const int DefaultIterations = 600_000;

    /// <summary>Fewest iterations an archive may ask for (a forged header can't weaken the key derivation below this).</summary>
    public const int MinIterations = 100_000;

    /// <summary>Most iterations an archive may ask for (a forged header can't keep the server busy deriving).</summary>
    public const int MaxIterations = 10_000_000;

    private const byte Pbkdf2Sha256 = 1;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;

    private static readonly byte[] Magic = "TTBACKUP"u8.ToArray();

    private static readonly int HeaderSize = Magic.Length + 1 + 1 + 4 + SaltSize + NonceSize;

    /// <summary>Bytes an archive adds to its plaintext (the header and the tag).</summary>
    public static int Overhead => HeaderSize + TagSize;

    /// <summary>Whether <paramref name="data"/> starts like an archive of any version.</summary>
    public static bool LooksLikeArchive(ReadOnlySpan<byte> data) => data.StartsWith(Magic);

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, string passphrase, int iterations = DefaultIterations)
    {
        var output = new byte[HeaderSize + plaintext.Length + TagSize];
        var header = output.AsSpan(0, HeaderSize);
        Magic.CopyTo(header);
        header[Magic.Length] = Version;
        header[Magic.Length + 1] = Pbkdf2Sha256;
        BinaryPrimitives.WriteInt32BigEndian(header[(Magic.Length + 2)..], iterations);
        var salt = header.Slice(Magic.Length + 6, SaltSize);
        var nonce = header.Slice(Magic.Length + 6 + SaltSize, NonceSize);
        RandomNumberGenerator.Fill(salt);
        RandomNumberGenerator.Fill(nonce);

        var key = DeriveKey(passphrase, salt, iterations);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, output.AsSpan(HeaderSize, plaintext.Length), output.AsSpan(HeaderSize + plaintext.Length, TagSize), header);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return output;
    }

    /// <exception cref="BackupException">Not an archive, an unsupported version, or the passphrase is wrong or the archive was changed.</exception>
    public static byte[] Decrypt(ReadOnlySpan<byte> archive, string passphrase)
    {
        if (!LooksLikeArchive(archive))
        {
            throw new BackupException(BackupError.NotAnArchive, "This isn't a TellTail metadata backup.");
        }

        if (archive.Length < HeaderSize + TagSize)
        {
            throw new BackupException(BackupError.Damaged, "The backup is cut short.");
        }

        var header = archive[..HeaderSize];
        if (header[Magic.Length] > Version)
        {
            throw new BackupException(
                BackupError.NewerFormat, $"The backup's format (version {header[Magic.Length]}) is newer than this server reads; restore it with a newer TellTail.");
        }

        // Version 0 was never written, and version 1 knows one key derivation.
        if (header[Magic.Length] != Version || header[Magic.Length + 1] != Pbkdf2Sha256)
        {
            throw new BackupException(BackupError.Damaged, "The backup's header is damaged.");
        }

        var iterations = BinaryPrimitives.ReadInt32BigEndian(header[(Magic.Length + 2)..]);
        if (iterations is < MinIterations or > MaxIterations)
        {
            throw new BackupException(BackupError.Damaged, "The backup's header is damaged.");
        }

        var salt = header.Slice(Magic.Length + 6, SaltSize);
        var nonce = header.Slice(Magic.Length + 6 + SaltSize, NonceSize);
        var ciphertext = archive[HeaderSize..^TagSize];
        var plaintext = new byte[ciphertext.Length];
        var key = DeriveKey(passphrase, salt, iterations);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, archive[^TagSize..], plaintext, header);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new BackupException(BackupError.WrongPassphrase, "The passphrase is wrong, or the backup was changed or damaged.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return plaintext;
    }

    private static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, KeySize);
}

/// <summary>Why a backup can't be read or restored.</summary>
public enum BackupError
{
    /// <summary>Not a backup file at all.</summary>
    NotAnArchive,

    /// <summary>The passphrase is wrong, or the archive was changed (GCM can't tell these apart).</summary>
    WrongPassphrase,

    /// <summary>Cut short or malformed.</summary>
    Damaged,

    /// <summary>The envelope or document format is newer than this server reads.</summary>
    NewerFormat,

    /// <summary>The metadata schema is newer than this server's (or unknown to it).</summary>
    NewerSchema,

    /// <summary>The metadata schema is older than <see cref="MetadataBackup.RestorableFrom"/>.</summary>
    OlderSchema,

    /// <summary>The rows don't fit the schema (a missing user for a key, a value too long, two rows with one key, ...).</summary>
    Invalid,

    /// <summary>No enabled Admin would be left.</summary>
    NoAdmin,

    /// <summary>Larger than a restore takes (<see cref="MetadataBackup.MaxArchiveBytes"/>, <see cref="MetadataBackup.MaxDocumentBytes"/>).</summary>
    TooLarge,

    /// <summary>Another restore is running, or the database couldn't take its locks (a deadlock): try again.</summary>
    Busy,
}

public sealed class BackupException(BackupError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public BackupError Error { get; } = error;
}
