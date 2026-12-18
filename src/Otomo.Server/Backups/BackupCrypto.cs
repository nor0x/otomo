using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Otomo.Server.Backups;

/// <summary>
/// The encrypted backup format (spec 20 §6.4, <c>docs/guides/backup-format.md</c>): a header, then the archive in chunks
/// of 1 MiB, each sealed with AES-256-GCM. The key comes from the passphrase with PBKDF2-SHA256 (600,000 iterations,
/// random 16-byte salt). Chunk <c>i</c> uses nonce <c>prefix(8) ‖ i(uint32 BE)</c> and authenticates
/// <c>header ‖ i(uint64 BE) ‖ final(1 byte)</c>, so chunks cannot be reordered, dropped or cut off at the end.
/// The last chunk is the only one shorter than a full chunk (it may be empty) and has the final flag set.
/// </summary>
public static class BackupCrypto
{
    public static ReadOnlySpan<byte> Magic => "OTOMOBK1"u8;
    public const byte FormatVersion = 1;
    public const byte KdfPbkdf2Sha256 = 1;
    public const int Iterations = 600_000;
    public const int SaltLength = 16;
    public const int NoncePrefixLength = 8;
    public const int ChunkSize = 1024 * 1024;
    public const int TagLength = 16;
    public const int KeyLength = 32;

    /// <summary>magic(8) version(1) kdf(1) iterations(4) salt(16) noncePrefix(8) chunkSize(4).</summary>
    public const int HeaderLength = 8 + 1 + 1 + 4 + SaltLength + NoncePrefixLength + 4;

    /// <summary>Whether the stream starts like an encrypted backup; reads and rewinds only seekable streams.</summary>
    public static bool IsEncrypted(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> start = stackalloc byte[8];
        return file.ReadAtLeast(start, 8, throwOnEndOfStream: false) == 8 && start.SequenceEqual(Magic);
    }

    public static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, iterations, HashAlgorithmName.SHA256, KeyLength);

    /// <summary>A write-only stream that encrypts into <paramref name="destination"/>; dispose it to write the final chunk.</summary>
    public static Stream Encrypt(Stream destination, string passphrase, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        var header = new byte[HeaderLength];
        Magic.CopyTo(header);
        header[8] = FormatVersion;
        header[9] = KdfPbkdf2Sha256;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(10, 4), Iterations);
        RandomNumberGenerator.Fill(header.AsSpan(14, SaltLength));
        RandomNumberGenerator.Fill(header.AsSpan(14 + SaltLength, NoncePrefixLength));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(14 + SaltLength + NoncePrefixLength, 4), ChunkSize);
        var key = DeriveKey(passphrase, header.AsSpan(14, SaltLength), Iterations);
        destination.Write(header);
        return new EncryptingStream(destination, header, key, leaveOpen);
    }

    /// <summary>
    /// A read-only stream of the plain archive. Throws <see cref="BackupPassphraseException"/> on the first chunk that does
    /// not authenticate: a wrong passphrase, or a damaged or truncated file.
    /// </summary>
    public static Stream Decrypt(Stream source, string passphrase, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        var header = new byte[HeaderLength];
        if (source.ReadAtLeast(header, HeaderLength, throwOnEndOfStream: false) != HeaderLength || !header.AsSpan(0, 8).SequenceEqual(Magic))
        {
            throw new BackupFormatException("This is not an encrypted otomo backup.");
        }
        if (header[8] != FormatVersion || header[9] != KdfPbkdf2Sha256)
        {
            throw new BackupFormatException($"Unsupported backup format version {header[8]}.");
        }
        var iterations = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(10, 4));
        var chunkSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(14 + SaltLength + NoncePrefixLength, 4));
        if (iterations is < 100_000 or > 10_000_000 || chunkSize is < 1024 or > 64 * 1024 * 1024)
        {
            throw new BackupFormatException("The backup header is damaged.");
        }
        var key = DeriveKey(passphrase, header.AsSpan(14, SaltLength), (int)iterations);
        return new DecryptingStream(source, header, key, (int)chunkSize, leaveOpen);
    }

    private static void Nonce(ReadOnlySpan<byte> header, long index, Span<byte> nonce)
    {
        header.Slice(14 + SaltLength, NoncePrefixLength).CopyTo(nonce);
        BinaryPrimitives.WriteUInt32BigEndian(nonce[NoncePrefixLength..], checked((uint)index));
    }

    private static byte[] Aad(ReadOnlySpan<byte> header, long index, bool final)
    {
        var aad = new byte[HeaderLength + 9];
        header.CopyTo(aad);
        BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(HeaderLength, 8), (ulong)index);
        aad[^1] = final ? (byte)1 : (byte)0;
        return aad;
    }

    private sealed class EncryptingStream(Stream destination, byte[] header, byte[] key, bool leaveOpen) : Stream
    {
        private readonly AesGcm _aes = new(key, TagLength);
        private readonly byte[] _plain = new byte[ChunkSize];
        private readonly byte[] _cipher = new byte[ChunkSize];
        private readonly byte[] _tag = new byte[TagLength];
        private int _filled;
        private long _index;
        private bool _closed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_closed;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            while (buffer.Length > 0)
            {
                // A full buffer is sealed only once more data arrives: the final chunk must be shorter than a full one.
                if (_filled == ChunkSize)
                {
                    Seal(final: false);
                }
                var take = Math.Min(buffer.Length, ChunkSize - _filled);
                buffer[..take].CopyTo(_plain.AsSpan(_filled));
                _filled += take;
                buffer = buffer[take..];
            }
        }

        private void Seal(bool final)
        {
            Span<byte> nonce = stackalloc byte[12];
            Nonce(header, _index, nonce);
            _aes.Encrypt(nonce, _plain.AsSpan(0, _filled), _cipher.AsSpan(0, _filled), _tag, Aad(header, _index, final));
            destination.Write(_cipher, 0, _filled);
            destination.Write(_tag);
            _index++;
            _filled = 0;
        }

        public override void Flush() => destination.Flush();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                if (_filled == ChunkSize)
                {
                    Seal(final: false);
                }
                Seal(final: true);
                _closed = true;
                destination.Flush();
                _aes.Dispose();
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(_plain);
                if (!leaveOpen)
                {
                    destination.Dispose();
                }
            }
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class DecryptingStream(Stream source, byte[] header, byte[] key, int chunkSize, bool leaveOpen) : Stream
    {
        private readonly AesGcm _aes = new(key, TagLength);
        private readonly byte[] _sealed = new byte[chunkSize + TagLength];
        private readonly byte[] _plain = new byte[chunkSize];
        private int _available;
        private int _offset;
        private long _index;
        private bool _done;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_offset == _available)
            {
                if (_done)
                {
                    return 0;
                }
                Open();
            }
            var take = Math.Min(buffer.Length, _available - _offset);
            _plain.AsSpan(_offset, take).CopyTo(buffer);
            _offset += take;
            return take;
        }

        private void Open()
        {
            var read = source.ReadAtLeast(_sealed, _sealed.Length, throwOnEndOfStream: false);
            if (read < TagLength)
            {
                throw new BackupPassphraseException("The backup is truncated.");
            }
            var final = read < _sealed.Length;
            var length = read - TagLength;
            Span<byte> nonce = stackalloc byte[12];
            Nonce(header, _index, nonce);
            try
            {
                _aes.Decrypt(nonce, _sealed.AsSpan(0, length), _sealed.AsSpan(length, TagLength), _plain.AsSpan(0, length), Aad(header, _index, final));
            }
            catch (AuthenticationTagMismatchException)
            {
                throw new BackupPassphraseException(_index == 0
                    ? "The passphrase is wrong, or the backup is damaged."
                    : "The backup is damaged or truncated.");
            }
            _index++;
            _available = length;
            _offset = 0;
            _done = final;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _aes.Dispose();
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(_plain);
                if (!leaveOpen)
                {
                    source.Dispose();
                }
            }
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>The file is not an otomo backup, or a newer format.</summary>
public sealed class BackupFormatException(string message) : Exception(message);

/// <summary>A chunk did not authenticate: wrong passphrase, or a damaged file.</summary>
public sealed class BackupPassphraseException(string message) : Exception(message);
