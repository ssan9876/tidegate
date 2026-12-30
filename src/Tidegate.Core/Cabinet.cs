using System.Buffers.Binary;
using System.IO.Compression;

namespace Tidegate.Core;

/// <summary>Reads the single-file cabinets that the sync service uses for large metadata documents.
/// Done in managed code so that Linux needs no external tool.</summary>
public static class Cabinet
{
    const int Window = 32 * 1024;
    const int MaxOutput = 256 * 1024 * 1024;

    public static byte[] ExtractFirstFile(byte[] cab)
    {
        try { return Extract(cab); }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or OverflowException)
        { throw new InvalidDataException("The cabinet is damaged.", e); }
    }

    static byte[] Extract(ReadOnlySpan<byte> d)
    {
        if (!d[..4].SequenceEqual("MSCF"u8)) throw new InvalidDataException("Not a cabinet.");
        int filesAt = U32(d, 16), flags = U16(d, 30), pos = 36, dataReserve = 0;
        if (U16(d, 26) != 1 || (flags & 3) != 0) throw new InvalidDataException("Only single-folder cabinets are supported.");
        if ((flags & 4) != 0)
        {
            int header = U16(d, 36);
            dataReserve = d[39];
            pos = 40 + header;
        }
        int dataAt = U32(d, pos), blocks = U16(d, pos + 4), compression = U16(d, pos + 6), method = compression & 0xF;
        if (method is not (0 or 1 or 3)) throw new InvalidDataException($"Cabinet compression method {method} is not supported.");
        int size = U32(d, filesAt), offset = U32(d, filesAt + 4), needed = checked(size + offset);
        if (needed > MaxOutput) throw new InvalidDataException("The cabinet is too large.");

        if (method == 3)
        {
            // LZX is one continuous stream, cut into blocks only for storage.
            var stream = new MemoryStream();
            int total = 0;
            for (int i = 0, at = dataAt; i < blocks; i++)
            {
                int packed = U16(d, at + 4);
                stream.Write(d.Slice(at + 8 + dataReserve, packed));
                total = checked(total + U16(d, at + 6));
                at += 8 + dataReserve + packed;
            }
            if (total < needed) throw new InvalidDataException("The cabinet ends early.");
            if (total > MaxOutput) throw new InvalidDataException("The cabinet is too large.");
            return new Lzx(stream.ToArray(), compression >> 8 & 0x1F).Decode(total).AsSpan(offset, size).ToArray();
        }

        var output = new byte[needed];
        int written = 0;
        pos = dataAt;
        for (int i = 0; i < blocks && written < needed; i++)
        {
            int packed = U16(d, pos + 4), plain = U16(d, pos + 6);
            var block = d.Slice(pos + 8 + dataReserve, packed);
            pos += 8 + dataReserve + packed;
            int take = Math.Min(plain, needed - written);
            if (method == 0) block[..take].CopyTo(output.AsSpan(written));
            else Inflate(block, output, written, take);
            written += take;
        }
        if (written < needed) throw new InvalidDataException("The cabinet ends early.");
        return output.AsSpan(offset, size).ToArray();
    }

    // Each MSZIP block may refer back into the previous 32 KB of output. DeflateStream cannot be given
    // that history, so it is replayed as an uncompressed deflate block in front of the real data.
    static void Inflate(ReadOnlySpan<byte> block, byte[] output, int at, int take)
    {
        if (block[0] != 'C' || block[1] != 'K') throw new InvalidDataException("Bad MSZIP block.");
        int history = Math.Min(at, Window);
        var input = new MemoryStream(history + block.Length + 5);
        if (history > 0)
        {
            Span<byte> head = stackalloc byte[5];
            head[0] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(head[1..], (ushort)history);
            BinaryPrimitives.WriteUInt16LittleEndian(head[3..], (ushort)~history);
            input.Write(head);
            input.Write(output, at - history, history);
        }
        input.Write(block[2..]);
        input.Position = 0;
        using var inflate = new DeflateStream(input, CompressionMode.Decompress);
        if (history > 0) inflate.ReadExactly(new byte[history]);
        inflate.ReadExactly(output, at, take);
    }

    static int U16(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt16LittleEndian(d[at..]);
    static int U32(ReadOnlySpan<byte> d, int at) => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(d[at..]));
}
