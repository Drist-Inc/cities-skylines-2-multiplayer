using System;

namespace CS2M.Networking
{
    // COPY reads only from the immutable base. The caller verifies the reconstructed
    // bytes against the new snapshot manifest before accepting any block.
    internal static class WorldByteDelta
    {
        private const int Limit = 32 * 1024 * 1024;
        private const int Stride = 4;
        private const int MinCopy = 16;
        private const int Candidates = 8;

        private static bool Valid(byte[] data) => data != null && data.Length > 0 && data.Length <= Limit;

        public static byte[] Encode(byte[] source, byte[] target)
        {
            if (!Valid(source) || !Valid(target) || source.Length < MinCopy || target.Length < MinCopy)
                return null;

            // Index every fourth position. Store index + 1 so zero means end of chain.
            int slots = (source.Length - 8) / Stride + 1;
            int buckets = 256;
            while (buckets < slots && buckets < 1 << 22) buckets <<= 1;
            var head = new int[buckets];
            var next = new int[slots];
            for (int slot = slots - 1; slot >= 0; slot--)
            {
                int key = Hash(source, slot * Stride, buckets - 1);
                next[slot] = head[key];
                head[key] = slot + 1;
            }

            var output = new byte[Math.Min(4096, target.Length)];
            int written = 0, start = 0, pos = 0;
            while (pos <= target.Length - 8)
            {
                int link = head[Hash(target, pos, buckets - 1)];
                int best = 0, src = 0, dst = 0;
                for (int attempt = 0; link != 0 && attempt < Candidates; attempt++)
                {
                    int index = (link - 1) * Stride;
                    link = next[link - 1];
                    if (BitConverter.ToUInt64(source, index) != BitConverter.ToUInt64(target, pos)) continue;

                    // Extend back into pending literals to recover unaligned matches.
                    int before = 0, after = 8;
                    while (before < index && before < pos - start &&
                           source[index - before - 1] == target[pos - before - 1]) before++;
                    int end = Math.Min(source.Length - index, target.Length - pos);
                    while (after < end && source[index + after] == target[pos + after]) after++;
                    if (before + after <= best) continue;
                    best = before + after;
                    src = index - before;
                    dst = pos - before;
                    if (best >= 4096) break;
                }
                if (best < MinCopy)
                {
                    // Skip most probes in long literal runs. Visit four consecutive
                    // offsets per group so a later copy can start at any alignment.
                    pos += pos - start >= 1024 && (pos & 3) == 3 ? 29 : 1;
                    continue;
                }

                if (!Reserve(ref output, written + (dst - start) + 12, target.Length)) return null;
                WriteLiteral(output, ref written, target, start, dst - start);
                WriteInt(output, ref written, (best << 1) | 1);
                WriteInt(output, ref written, src);
                start = pos = dst + best;
            }
            if (start == 0 || !Reserve(ref output, written + (target.Length - start) + 4, target.Length))
                return null;
            WriteLiteral(output, ref written, target, start, target.Length - start);
            if (written >= target.Length) return null;
            Array.Resize(ref output, written);
            return output;
        }

        private static int Hash(byte[] bytes, int pos, int mask)
        {
            unchecked
            {
                uint h = BitConverter.ToUInt32(bytes, pos) * 0x99775511u ^
                         BitConverter.ToUInt32(bytes, pos + 4) * 0xd201511bu;
                return (int)(h ^ (h >> 16)) & mask;
            }
        }

        private static bool Reserve(ref byte[] data, int needed, int limit)
        {
            if (needed > limit) return false;
            if (needed > data.Length) Array.Resize(ref data, Math.Min(limit, Math.Max(needed, data.Length * 2)));
            return true;
        }

        private static void WriteLiteral(byte[] data, ref int pos, byte[] target, int start, int count)
        {
            if (count == 0) return;
            WriteInt(data, ref pos, count << 1);
            Buffer.BlockCopy(target, start, data, pos, count);
            pos += count;
        }

        // Unsigned base-128 integers. The low bit of each length selects LITERAL (0)
        // followed by bytes, or COPY (1) followed by the absolute base offset.
        private static void WriteInt(byte[] data, ref int pos, int value)
        {
            while (value >= 128)
            {
                data[pos++] = (byte)((value & 127) | 128);
                value >>= 7;
            }
            data[pos++] = (byte)value;
        }

        private static bool ReadInt(byte[] data, ref int pos, out int value)
        {
            value = 0;
            for (int shift = 0; shift < 28 && pos < data.Length; shift += 7)
            {
                byte b = data[pos++];
                value |= (b & 127) << shift;
                if (b < 128) return shift == 0 || b != 0;
            }
            return false;
        }

        public static bool TryDecode(byte[] source, byte[] delta, int targetLength, out byte[] result)
        {
            result = null;
            if (!Valid(source) || !Valid(delta) || targetLength > Limit || targetLength <= delta.Length)
                return false;
            // Validate all ranges before allocating the output for an untrusted patch.
            if (!Apply(source, delta, targetLength, null)) return false;
            var data = new byte[targetLength];
            if (!Apply(source, delta, targetLength, data)) return false;
            result = data;
            return true;
        }

        private static bool Apply(byte[] source, byte[] delta, int length, byte[] output)
        {
            int pos = 0, written = 0;
            bool literal = false;
            while (pos < delta.Length)
            {
                if (!ReadInt(delta, ref pos, out int tag)) return false;
                int count = tag >> 1;
                if (count == 0 || count > length - written) return false;
                if ((tag & 1) != 0)
                {
                    if (count < MinCopy || !ReadInt(delta, ref pos, out int offset) ||
                        offset > source.Length - count) return false;
                    if (output != null) Buffer.BlockCopy(source, offset, output, written, count);
                    literal = false;
                }
                else
                {
                    if (literal || count > delta.Length - pos) return false;
                    if (output != null) Buffer.BlockCopy(delta, pos, output, written, count);
                    pos += count;
                    literal = true;
                }
                written += count;
            }
            return written == length;
        }
    }
}
