using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace RemoteDesk.Common;

/// <summary>
/// 純 C# 高速無外部相依 LZ4 區塊壓縮與解壓縮器（支援 Span 與 ArrayPool 零配置路徑）。
/// </summary>
internal static unsafe class Lz4Codec
{
    private const int MinMatch = 4;
    private const int LastLiterals = 5;
    private const int MfLimit = 12;
    private const int MaxDistance = 65535;
    private const int HashLog = 12;
    private const int HashTableSize = 1 << HashLog;
    private const int HashMask = HashTableSize - 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int MaxCompressedLength(int inputLength)
    {
        if (inputLength < 0)
            throw new ArgumentOutOfRangeException(nameof(inputLength), "Input length must be non-negative.");
        if (inputLength == 0)
            return 0;
        return checked(inputLength + (inputLength / 255) + 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash4(uint val) => (val * 2654435761u) >> (32 - HashLog);

    public static int Compress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (source.IsEmpty) return 0;
        int maxLen = MaxCompressedLength(source.Length);
        if (destination.Length < maxLen)
            throw new ArgumentException("Destination buffer too small for worst-case LZ4 output.", nameof(destination));

        int* hashTable = stackalloc int[HashTableSize];
        new Span<int>(hashTable, HashTableSize).Fill(-1);

        fixed (byte* srcBase = source)
        fixed (byte* dstBase = destination)
        {
            byte* ip = srcBase;
            byte* anchor = srcBase;
            byte* iEnd = srcBase + source.Length;
            byte* mflimit = iEnd - MfLimit;
            byte* matchLimit = iEnd - LastLiterals;
            byte* op = dstBase;
            byte* oEnd = dstBase + destination.Length;

            if (source.Length >= MfLimit + 1)
            {
                // Skip first byte per LZ4 convention
                hashTable[Hash4(*(uint*)ip)] = 0;
                ip++;

                while (ip < mflimit)
                {
                    int forwardStep = 1;
                    int searchMatchNb = 1 << 6; // 64
                    byte* match = null;

                    while (true)
                    {
                        byte* nextIp = ip + forwardStep;
                        int step = searchMatchNb++ >> 6;
                        if (nextIp > mflimit)
                        {
                            ip = iEnd;
                            break;
                        }

                        uint h = Hash4(*(uint*)ip);
                        int matchIdx = hashTable[h];
                        hashTable[h] = (int)(ip - srcBase);

                        if (matchIdx >= 0)
                        {
                            byte* candidate = srcBase + matchIdx;
                            int dist = (int)(ip - candidate);
                            if (dist > 0 && dist <= MaxDistance && *(uint*)candidate == *(uint*)ip)
                            {
                                match = candidate;
                                break;
                            }
                        }

                        ip = nextIp;
                        forwardStep = step;
                    }

                    if (ip >= mflimit || match == null) break;

                    // Extend match backwards
                    while (ip > anchor && match > srcBase && ip[-1] == match[-1])
                    {
                        ip--;
                        match--;
                    }

                    // Write literal length
                    int litLen = (int)(ip - anchor);
                    byte* token = op++;
                    if (litLen >= 15)
                    {
                        *token = 0xF0;
                        int rem = litLen - 15;
                        while (rem >= 255)
                        {
                            *op++ = 255;
                            rem -= 255;
                        }
                        *op++ = (byte)rem;
                    }
                    else
                    {
                        *token = (byte)(litLen << 4);
                    }

                    // Copy literals
                    if (litLen > 0)
                    {
                        if (op + litLen > oEnd) throw new InvalidOperationException("LZ4 output overflow.");
                        Buffer.MemoryCopy(anchor, op, oEnd - op, litLen);
                        op += litLen;
                    }

                    while (true)
                    {
                        // Write offset
                        ushort offset = (ushort)(ip - match);
                        BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(op, 2), offset);
                        op += 2;

                        // Extend match forwards
                        byte* matchStart = ip;
                        ip += MinMatch;
                        match += MinMatch;
                        while (ip + 8 <= matchLimit && *(ulong*)ip == *(ulong*)match)
                        {
                            ip += 8;
                            match += 8;
                        }
                        while (ip < matchLimit && *ip == *match)
                        {
                            ip++;
                            match++;
                        }

                        int matchLen = (int)(ip - matchStart) - MinMatch;
                        if (matchLen >= 15)
                        {
                            *token |= 0x0F;
                            int rem = matchLen - 15;
                            while (rem >= 255)
                            {
                                *op++ = 255;
                                rem -= 255;
                            }
                            *op++ = (byte)rem;
                        }
                        else
                        {
                            *token |= (byte)matchLen;
                        }

                        anchor = ip;
                        if (ip >= mflimit) break;

                        // Fill table for ip - 2
                        hashTable[Hash4(*(uint*)(ip - 2))] = (int)((ip - 2) - srcBase);

                        // Test next position directly for chained match
                        uint hNext = Hash4(*(uint*)ip);
                        int nextMatchIdx = hashTable[hNext];
                        hashTable[hNext] = (int)(ip - srcBase);
                        if (nextMatchIdx >= 0)
                        {
                            byte* nextCand = srcBase + nextMatchIdx;
                            int dist = (int)(ip - nextCand);
                            if (dist > 0 && dist <= MaxDistance && *(uint*)nextCand == *(uint*)ip)
                            {
                                match = nextCand;
                                token = op++;
                                *token = 0;
                                continue;
                            }
                        }

                        ip++;
                        break;
                    }

                    if (ip >= mflimit) break;
                }
            }

            // Encode remaining tail literals
            int lastLiterals = (int)(iEnd - anchor);
            if (lastLiterals > 0)
            {
                byte* token = op++;
                if (lastLiterals >= 15)
                {
                    *token = 0xF0;
                    int rem = lastLiterals - 15;
                    while (rem >= 255)
                    {
                        *op++ = 255;
                        rem -= 255;
                    }
                    *op++ = (byte)rem;
                }
                else
                {
                    *token = (byte)(lastLiterals << 4);
                }
                if (op + lastLiterals > oEnd) throw new InvalidOperationException("LZ4 output overflow.");
                Buffer.MemoryCopy(anchor, op, oEnd - op, lastLiterals);
                op += lastLiterals;
            }

            return (int)(op - dstBase);
        }
    }

    public static int Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (source.IsEmpty)
        {
            if (!destination.IsEmpty) throw new InvalidDataException("Empty LZ4 stream for non-empty destination.");
            return 0;
        }

        fixed (byte* srcBase = source)
        fixed (byte* dstBase = destination)
        {
            byte* ip = srcBase;
            byte* iEnd = srcBase + source.Length;
            byte* op = dstBase;
            byte* oEnd = dstBase + destination.Length;

            while (ip < iEnd)
            {
                byte token = *ip++;
                int litLen = token >> 4;
                if (litLen == 15)
                {
                    int maxLit = (int)Math.Min(iEnd - ip, oEnd - op);
                    if (litLen > maxLit) throw new InvalidDataException("Invalid LZ4 literal length or buffer overrun.");
                    byte s;
                    do
                    {
                        if (ip >= iEnd) throw new InvalidDataException("Truncated LZ4 literal length.");
                        s = *ip++;
                        if (s > maxLit - litLen) throw new InvalidDataException("Invalid LZ4 literal length or buffer overrun.");
                        litLen += s;
                    } while (s == 255);
                }

                if (litLen < 0 || ip + litLen > iEnd || op + litLen > oEnd)
                    throw new InvalidDataException("Invalid LZ4 literal length or buffer overrun.");

                if (litLen > 0)
                {
                    Buffer.MemoryCopy(ip, op, oEnd - op, litLen);
                    ip += litLen;
                    op += litLen;
                }

                if (ip >= iEnd)
                {
                    if ((token & 0x0F) != 0)
                        throw new InvalidDataException("Invalid LZ4 final sequence: trailing match length must be zero.");
                    break;
                }

                if (ip + 2 > iEnd) throw new InvalidDataException("Truncated LZ4 match offset.");
                int offset = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(ip, 2));
                ip += 2;
                if (offset <= 0 || op - offset < dstBase)
                    throw new InvalidDataException($"Invalid LZ4 back-reference offset: {offset}.");

                int matchLen = (token & 0x0F) + MinMatch;
                if ((token & 0x0F) == 15)
                {
                    int maxMatch = (int)Math.Min(int.MaxValue, oEnd - op);
                    if (matchLen > maxMatch) throw new InvalidDataException("Invalid LZ4 match length or buffer overrun.");
                    byte s;
                    do
                    {
                        if (ip >= iEnd) throw new InvalidDataException("Truncated LZ4 match length.");
                        s = *ip++;
                        if (s > maxMatch - matchLen) throw new InvalidDataException("Invalid LZ4 match length or buffer overrun.");
                        matchLen += s;
                    } while (s == 255);
                }

                if (matchLen < MinMatch || op + matchLen > oEnd)
                    throw new InvalidDataException("Invalid LZ4 match length or buffer overrun.");

                byte* match = op - offset;
                if (offset >= 8)
                {
                    while (matchLen >= 8)
                    {
                        *(ulong*)op = *(ulong*)match;
                        op += 8;
                        match += 8;
                        matchLen -= 8;
                    }
                    while (matchLen-- > 0)
                    {
                        *op++ = *match++;
                    }
                }
                else
                {
                    while (matchLen-- > 0)
                    {
                        *op++ = *match++;
                    }
                }
            }

            return (int)(op - dstBase);
        }
    }
}
