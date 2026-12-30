using System;
using System.Collections.Generic;
using Colossal.AssetPipeline.Native;

namespace CS2M.Networking
{
    internal readonly struct WorldFrame
    {
        public readonly int Offset;
        public readonly int Size;
        public readonly int RawSize;

        public WorldFrame(int offset, int size, int rawSize)
        {
            Offset = offset;
            Size = size;
            RawSize = rawSize;
        }
    }

    internal static class WorldFrameCodec
    {
        internal const int MaxRawSize = 32 * 1024 * 1024;
        private const int MaxFrames = 8192;
        private const int CompressionLevel = 3;
        private const uint Magic = 0xFD2FB528;

        // The game writes a length-prefixed header, then (raw size, compressed size, payload).
        // Keep even empty and oversized entries so subsequent indices remain stable.
        public static bool TryParse(byte[] world, out WorldFrame[] frames)
        {
            frames = null;
            if (world == null || world.Length < 12) return false;
            int header = BitConverter.ToInt32(world, 0);
            if (header < 0 || header > world.Length - 12) return false;

            var result = new List<WorldFrame>();
            bool nonempty = false;
            int offset = 4 + header;
            while (offset < world.Length)
            {
                if (world.Length - offset < 8 || result.Count >= MaxFrames) return false;
                int raw = BitConverter.ToInt32(world, offset);
                int size = BitConverter.ToInt32(world, offset + 4);
                offset += 8;
                // Cache and delta IDs include the document tail, but only
                // the preceding game frames may reach the native Zstd codec.
                if (raw == Mods.ModDocumentSnapshot.Marker && size > 0 &&
                    size <= Mods.ModDocumentSnapshot.Limit - 8 && size == world.Length - offset) break;
                var frame = new WorldFrame(offset, size, raw);
                if (raw != 0 || size != 0)
                {
                    if (!ValidFrame(world, frame)) return false;
                    nonempty = true;
                }
                result.Add(frame);
                offset += size;
            }
            if (!nonempty) return false;
            frames = result.ToArray();
            return true;
        }

        // Validate the game's known Zstd frame layouts before allocating or pinning a buffer.
        // For large frames the window descriptor precedes a four-byte content size.
        private static bool ValidFrame(byte[] world, WorldFrame frame)
        {
            int start = frame.Offset;
            if (world == null || start < 0 || frame.RawSize <= 0 || frame.Size < 9 ||
                frame.Size > world.Length - start || BitConverter.ToUInt32(world, start) != Magic)
                return false;

            int end = start + frame.Size;
            int at = start + 5;
            int length;
            switch (world[start + 4])
            {
                case 0x20:
                    length = world[at++];
                    break;
                case 0x60:
                    length = 256 + BitConverter.ToUInt16(world, at);
                    at += 2;
                    break;
                case 0x80:
                    if (end - at < 5 || world[at++] > 0x78) return false;
                    goto case 0xa0;
                case 0xa0:
                    length = BitConverter.ToInt32(world, at);
                    at += 4;
                    break;
                default:
                    return false;
            }
            if (length != frame.RawSize) return false;

            // Require exactly one complete frame. Block lengths exclude the three-byte
            // block header. RLE stores only one byte regardless of the expanded count.
            int block;
            int remaining = length;
            bool compressed = false;
            do
            {
                if (end - at < 3) return false;
                block = world[at] | world[at + 1] << 8 | world[at + 2] << 16;
                at += 3;
                int type = (block >> 1) & 3;
                int size = block >> 3;
                if (type == 3 || size > 128 * 1024) return false;
                if (type == 2) compressed = true;
                else if ((remaining -= size) < 0) return false;
                if (type == 1) size = 1;
                if (size > end - at) return false;
                at += size;
            } while ((block & 1) == 0);
            return at == end && (compressed || remaining == 0);
        }

        public static unsafe byte[] Compress(byte[] raw)
        {
            if (raw == null || raw.Length == 0 || raw.Length > MaxRawSize) return null;
            try
            {
                long capacity = NativeCompression.CompressCalcBound(raw.Length, CompressionFormat.ZSTD);
                if (capacity <= 0 || capacity > MaxRawSize + 1024 * 1024) return null;
                var output = new byte[(int)capacity];
                long size;
                fixed (byte* src = raw, dst = output)
                    size = NativeCompression.CompressData((IntPtr)src, raw.Length, (IntPtr)dst,
                        capacity, CompressionFormat.ZSTD, CompressionLevel);
                if (size <= 0 || size > capacity) return null;
                Array.Resize(ref output, (int)size);
                return output;
            }
            catch (Exception ex) when (Unavailable(ex)) { return null; }
        }

        public static unsafe byte[] Decompress(byte[] world, WorldFrame frame)
        {
            if (frame.RawSize > MaxRawSize || !ValidFrame(world, frame)) return null;
            try
            {
                var output = new byte[frame.RawSize];
                fixed (byte* src = world, dst = output)
                {
                    long written = NativeCompression.DecompressData((IntPtr)(src + frame.Offset), frame.Size,
                        (IntPtr)dst, output.Length, CompressionFormat.ZSTD);
                    return written == output.Length ? output : null;
                }
            }
            catch (Exception ex) when (Unavailable(ex)) { return null; }
        }

        private static bool Unavailable(Exception ex) =>
            ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or
                TypeInitializationException or NotSupportedException;
    }
}
