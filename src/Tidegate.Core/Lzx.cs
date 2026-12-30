namespace Tidegate.Core;

/// <summary>Decoder for the LZX variant used in cabinets, written from the published format description.
/// The whole output is kept in memory, so it doubles as the sliding window.</summary>
sealed class Lzx(byte[] input, int windowBits)
{
    const int Frame = 32768;
    static readonly int[] SlotCount = [30, 32, 34, 36, 38, 42, 50];
    static readonly (int Base, int Extra)[] Slots = BuildSlots();

    int _at, _bitCount;
    uint _bits;

    static (int, int)[] BuildSlots()
    {
        var slots = new (int, int)[50];
        for (int i = 0, start = 0; i < slots.Length; i++)
        {
            int extra = i < 4 ? 0 : Math.Min(i / 2 - 1, 17);
            slots[i] = (start, extra);
            start += 1 << extra;
        }
        return slots;
    }

    public byte[] Decode(int outputSize)
    {
        if (windowBits is < 15 or > 21) throw new InvalidDataException("Bad LZX window size.");
        var output = new byte[outputSize];
        var mainLengths = new byte[256 + SlotCount[windowBits - 15] * 8];
        var longLengths = new byte[249];
        Codes? main = null, longs = null, aligned = null;
        int r0 = 1, r1 = 1, r2 = 1, pos = 0, blockType = 0, blockLeft = 0;
        bool padAfterBlock = false;
        int translateSize = Bits(1) == 1 ? Bits(16) << 16 | Bits(16) : 0;

        while (pos < outputSize)
        {
            int frameEnd = Math.Min(outputSize, (pos / Frame + 1) * Frame);
            while (pos < frameEnd)
            {
                if (blockLeft == 0)
                {
                    if (padAfterBlock) { _at++; padAfterBlock = false; }
                    blockType = Bits(3);
                    blockLeft = Bits(16) << 8 | Bits(8);
                    if (blockLeft == 0) throw new InvalidDataException("Empty LZX block.");
                    if (blockType is 1 or 2)
                    {
                        if (blockType == 2)
                        {
                            var a = new byte[8];
                            for (int i = 0; i < 8; i++) a[i] = (byte)Bits(3);
                            aligned = new Codes(a);
                        }
                        ReadLengths(mainLengths, 0, 256);
                        ReadLengths(mainLengths, 256, mainLengths.Length);
                        ReadLengths(longLengths, 0, longLengths.Length);
                        main = new Codes(mainLengths);
                        longs = new Codes(longLengths);
                    }
                    else if (blockType == 3)
                    {
                        // One to sixteen bits of padding, then three offsets and the raw bytes.
                        if (_bitCount == 0) Bits(1);
                        _bitCount = 0;
                        r0 = Int32(); r1 = Int32(); r2 = Int32();
                        padAfterBlock = (blockLeft & 1) == 1;
                    }
                    else throw new InvalidDataException("Unknown LZX block type.");
                }

                int stop = Math.Min(frameEnd, pos + blockLeft), begin = pos;
                if (blockType == 3)
                {
                    input.AsSpan(_at, stop - pos).CopyTo(output.AsSpan(pos));
                    _at += stop - pos;
                    pos = stop;
                }
                else while (pos < stop)
                {
                    int symbol = Next(main!);
                    if (symbol < 256) { output[pos++] = (byte)symbol; continue; }
                    symbol -= 256;
                    int length = (symbol & 7) + 2, slot = symbol >> 3, offset;
                    if (length == 9) length += Next(longs!);
                    if (slot == 0) offset = r0;
                    else if (slot == 1) { offset = r1; r1 = r0; r0 = offset; }
                    else if (slot == 2) { offset = r2; r2 = r0; r0 = offset; }
                    else
                    {
                        var (start, extra) = Slots[slot];
                        int low = blockType == 2 && extra >= 3 ? (Bits(extra - 3) << 3) + Next(aligned!) : Bits(extra);
                        offset = start + low - 2;
                        r2 = r1; r1 = r0; r0 = offset;
                    }
                    if (offset <= 0 || offset > pos || length > stop - pos) throw new InvalidDataException("Bad LZX match.");
                    for (; length > 0; length--, pos++) output[pos] = output[pos - offset];
                }
                blockLeft -= pos - begin;
            }
            _bitCount = 0; // every frame starts on a 16-bit boundary
        }
        if (translateSize != 0) UndoCallTranslation(output, translateSize);
        return output;
    }

    // The encoder may rewrite x86 call targets (opcode E8) as absolute positions.
    static void UndoCallTranslation(byte[] output, int fileSize)
    {
        for (int start = 0; start < output.Length && start / Frame < 32768; start += Frame)
        {
            int last = Math.Min(output.Length, start + Frame) - 10;
            for (int i = start; i < last; i++)
            {
                if (output[i] != 0xE8) continue;
                int target = BitConverter.ToInt32(output, i + 1);
                if (target >= -i && target < fileSize) BitConverter.TryWriteBytes(output.AsSpan(i + 1), target >= 0 ? target - i : target + fileSize);
                i += 4;
            }
        }
    }

    // Code lengths are stored as differences from the previous block's lengths.
    void ReadLengths(byte[] lengths, int from, int to)
    {
        var pre = new byte[20];
        for (int i = 0; i < 20; i++) pre[i] = (byte)Bits(4);
        var codes = new Codes(pre);
        while (from < to)
        {
            int code = Next(codes), run = 1;
            byte value = 0;
            if (code == 17) run = 4 + Bits(4);
            else if (code == 18) run = 20 + Bits(5);
            else
            {
                if (code == 19) { run = 4 + Bits(1); code = Next(codes); if (code > 16) throw new InvalidDataException("Bad LZX code lengths."); }
                value = (byte)((lengths[from] - code + 17) % 17);
            }
            if (run > to - from) throw new InvalidDataException("Bad LZX code lengths.");
            lengths.AsSpan(from, run).Fill(value);
            from += run;
        }
    }

    int Bits(int n)
    {
        int value = 0;
        while (n > 0)
        {
            if (_bitCount == 0)
            {
                // A decoder may look one word past the end while finishing the last frame.
                _bits = _at + 1 < input.Length ? (uint)(input[_at] | input[_at + 1] << 8) : 0;
                if (_at > input.Length + 4) throw new InvalidDataException("The LZX data ends early.");
                _at += 2;
                _bitCount = 16;
            }
            int take = Math.Min(n, _bitCount);
            value = value << take | (int)(_bits >> (_bitCount - take)) & ((1 << take) - 1);
            _bitCount -= take;
            n -= take;
        }
        return value;
    }

    int Int32() { int v = BitConverter.ToInt32(input, _at); _at += 4; return v; }

    int Next(Codes codes)
    {
        int code = 0, first = 0, index = 0;
        for (int length = 1; length <= 16; length++)
        {
            code |= Bits(1);
            int count = codes.Count[length];
            if (code - first < count) return codes.Symbols[index + code - first];
            index += count;
            first = (first + count) << 1;
            code <<= 1;
        }
        throw new InvalidDataException("Bad LZX code.");
    }

    /// <summary>A canonical prefix code: how many codes have each length, and the symbols in code order.</summary>
    sealed class Codes
    {
        public readonly int[] Count = new int[17];
        public readonly int[] Symbols;
        public Codes(byte[] lengths)
        {
            foreach (var l in lengths) Count[l]++;
            Count[0] = 0;
            Symbols = [.. Enumerable.Range(0, lengths.Length).Where(i => lengths[i] > 0).OrderBy(i => lengths[i]).ThenBy(i => i)];
        }
    }
}
