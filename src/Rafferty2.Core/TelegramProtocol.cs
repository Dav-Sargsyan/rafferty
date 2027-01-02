using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Rafferty2.Core;

/// <summary>AES-256 in counter mode, which .NET does not offer by itself. Keeps its place between calls.</summary>
internal sealed class AesCtr : IDisposable
{
    private const int Block = 16;
    private readonly Aes _aes = Aes.Create();
    private readonly byte[] _counters = new byte[256 * Block];
    private readonly byte[] _pad = new byte[256 * Block];
    private UInt128 _counter;
    private int _used;

    public AesCtr(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        _aes.Key = key.ToArray();
        _counter = BinaryPrimitives.ReadUInt128BigEndian(iv);
        _used = _pad.Length;
    }

    /// <summary>Encrypts or decrypts in place; both are the same operation.</summary>
    public void Apply(Span<byte> data)
    {
        while (data.Length > 0)
        {
            if (_used == _pad.Length) Refill();
            var take = Math.Min(data.Length, _pad.Length - _used);
            Xor(data[..take], _pad.AsSpan(_used, take));
            _used += take;
            data = data[take..];
        }
    }

    private void Refill()
    {
        for (var i = 0; i < _counters.Length; i += Block) BinaryPrimitives.WriteUInt128BigEndian(_counters.AsSpan(i), _counter++);
        _aes.EncryptEcb(_counters, _pad, PaddingMode.None);
        _used = 0;
    }

    private static void Xor(Span<byte> data, ReadOnlySpan<byte> pad)
    {
        var i = 0;
        for (; i <= data.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            (new Vector<byte>(data[i..]) ^ new Vector<byte>(pad[i..])).CopyTo(data[i..]);
        for (; i < data.Length; i++) data[i] ^= pad[i];
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>How Telegram marks the borders of its packets. The value is the tag sent in the opening bytes.</summary>
internal enum TelegramFraming : uint { Abridged = 0xefefefef, Intermediate = 0xeeeeeeee, Padded = 0xdddddddd }

/// <summary>One side of Telegram's "obfuscated" transport: 64 opening bytes, then two AES streams.</summary>
internal sealed class TelegramCipher : IDisposable
{
    public const int OpeningLength = 64;
    public const int TestOffset = 10000;

    private TelegramCipher(AesCtr incoming, AesCtr outgoing, TelegramFraming framing, short dc)
    {
        Incoming = incoming;
        Outgoing = outgoing;
        Framing = framing;
        Dc = dc;
    }

    /// <summary>Decrypts what arrives from the other side.</summary>
    public AesCtr Incoming { get; }

    /// <summary>Encrypts what is sent to the other side.</summary>
    public AesCtr Outgoing { get; }
    public TelegramFraming Framing { get; }

    /// <summary>The data center as the app wrote it: negative for media, above 10000 for the test servers.</summary>
    public short Dc { get; }

    /// <summary>Reads the opening bytes of an app that uses us as its proxy. Null when the secret is wrong or it is not Telegram.</summary>
    public static TelegramCipher? Accept(ReadOnlySpan<byte> opening, ReadOnlySpan<byte> secret)
    {
        var (forward, backward) = Keys(opening, secret);
        Span<byte> plain = stackalloc byte[OpeningLength];
        opening[..OpeningLength].CopyTo(plain);
        forward.Apply(plain);
        var framing = (TelegramFraming)BinaryPrimitives.ReadUInt32LittleEndian(plain[56..]);
        if (framing is TelegramFraming.Abridged or TelegramFraming.Intermediate or TelegramFraming.Padded)
            return new(forward, backward, framing, BinaryPrimitives.ReadInt16LittleEndian(plain[60..]));
        forward.Dispose();
        backward.Dispose();
        return null;
    }

    /// <summary>Makes new opening bytes for a connection to Telegram itself.</summary>
    public static TelegramCipher Open(TelegramFraming framing, short dc, out byte[] opening)
    {
        opening = new byte[OpeningLength];
        do RandomNumberGenerator.Fill(opening); while (LooksLikeAnotherProtocol(opening));
        BinaryPrimitives.WriteUInt32LittleEndian(opening.AsSpan(56), (uint)framing);
        BinaryPrimitives.WriteInt16LittleEndian(opening.AsSpan(60), dc);
        var (forward, backward) = Keys(opening, []);
        var encrypted = opening.ToArray();
        forward.Apply(encrypted);
        encrypted.AsSpan(56).CopyTo(opening.AsSpan(56));
        return new(backward, forward, framing, dc);
    }

    private static (AesCtr Forward, AesCtr Backward) Keys(ReadOnlySpan<byte> opening, ReadOnlySpan<byte> secret)
    {
        Span<byte> reversed = stackalloc byte[48];
        opening.Slice(8, 48).CopyTo(reversed);
        reversed.Reverse();
        return (new(Key(opening.Slice(8, 32), secret), opening.Slice(40, 16)), new(Key(reversed[..32], secret), reversed[32..]));
    }

    private static byte[] Key(ReadOnlySpan<byte> key, ReadOnlySpan<byte> secret) =>
        secret.IsEmpty ? key.ToArray() : SHA256.HashData([.. key, .. secret]);

    private static bool LooksLikeAnotherProtocol(ReadOnlySpan<byte> opening) =>
        opening[0] == 0xef
        || BinaryPrimitives.ReadUInt32LittleEndian(opening) is 0x44414548 or 0x54534f50 or 0x20544547 or 0x4954504f or 0xdddddddd or 0xeeeeeeee or 0x02010316
        || BinaryPrimitives.ReadUInt32LittleEndian(opening[4..]) == 0;

    public void Dispose()
    {
        Incoming.Dispose();
        Outgoing.Dispose();
    }
}

/// <summary>Finds where one Telegram packet ends and the next begins: a WebSocket message must carry whole packets.</summary>
internal static class TelegramPackets
{
    /// <summary>Longer than anything the apps send; a larger number means the stream is not what we think.</summary>
    private const int Limit = 16 * 1024 * 1024;

    /// <summary>Length of the packet at the start of the buffer with its header, or 0 when more bytes are needed.</summary>
    public static int Measure(TelegramFraming framing, ReadOnlySpan<byte> buffer)
    {
        int header, body;
        if (framing == TelegramFraming.Abridged)
        {
            if (buffer.Length < 1) return 0;
            // The top bit asks for a quick answer and is not part of the length.
            var words = buffer[0] & 0x7f;
            header = 1;
            if (words == 0x7f)
            {
                if (buffer.Length < 4) return 0;
                words = buffer[1] | buffer[2] << 8 | buffer[3] << 16;
                header = 4;
            }
            body = words * 4;
        }
        else
        {
            if (buffer.Length < 4) return 0;
            body = (int)(BinaryPrimitives.ReadUInt32LittleEndian(buffer) & 0x7fffffff);
            header = 4;
        }
        if (body is <= 0 or > Limit) throw new InvalidDataException(L.T("Непонятный пакет Telegram.", "Unrecognized Telegram packet."));
        return buffer.Length >= header + body ? header + body : 0;
    }
}
