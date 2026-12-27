using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace CS2M.Networking
{
    // One optional TCP lane carries changed Zstd frames while ordinary lanes fetch
    // unrelated blocks. Only complete blocks inside a frame are patch candidates.
    internal sealed class WorldDelta
    {
        private const int Block = WorldDownload.BlockSize;
        private const int Hash = WorldDownload.HashSize;
        private const int Header = Hash + WorldTcp.TokenSize;
        internal const int MaxOfferBytes = Header + WorldSnapshot.Limit / Block / 8;
        private const int MaxFrames = 16;
        private const int Budget = 32 * 1024 * 1024;
        private const int MaxPayload = 2 * 1024 * 1024;
        private readonly WorldSnapshot _source;
        private readonly WorldSnapshot _target;
        private readonly List<(int index, WorldFrame frame)> _plan = new();
        internal readonly byte[] Offer;

        private WorldDelta(WorldSnapshot source, WorldSnapshot target, byte[] offer)
        {
            _source = source;
            _target = target;
            Offer = offer;
        }

        internal static WorldDelta Plan(WorldSnapshot source, WorldSnapshot target)
        {
            if (source == null || target == null) return null;
            var offer = new byte[Header + ((target.Bytes.Length - 1) / Block + 8) / 8];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(offer);
            Array.Clear(offer, Header, offer.Length - Header);
            Buffer.BlockCopy(source.Id, 0, offer, 0, Hash);
            var delta = new WorldDelta(source, target, offer);
            int budget = Budget;
            var candidates = (WorldFrame[])target.Frames.Clone();
            Array.Sort(candidates, (a, b) => b.Size.CompareTo(a.Size));
            foreach (var frame in candidates)
            {
                if (frame.Size < 3 * Block || delta._plan.Count == MaxFrames) break;
                if (frame.RawSize > budget) continue;
                // Entity archetypes can move between saves. Prefer a close raw size.
                int best = -1, distance = frame.RawSize / 8 + 1;
                for (int i = 0; i < source.Frames.Length; i++)
                {
                    int diff = Math.Abs(source.Frames[i].RawSize - frame.RawSize);
                    if (diff >= distance || source.Frames[i].RawSize > budget) continue;
                    best = i;
                    distance = diff;
                }
                if (best < 0) continue;
                var previous = source.Frames[best];
                if (previous.Size == frame.Size && Equal(source.Bytes, previous.Offset,
                        target.Bytes, frame.Offset, frame.Size)) continue;
                budget -= Math.Max(previous.RawSize, frame.RawSize);
                delta._plan.Add((best, frame));
                for (int i = First(frame); i < End(frame); i++)
                    offer[Header + (i >> 3)] |= (byte)(1 << (i & 7));
            }
            return delta._plan.Count == 0 ? null : delta;
        }

        private static bool Equal(byte[] a, int start, byte[] b, int offset, int count)
        {
            int diff = 0;
            for (int i = 0; i < count; i++) diff |= a[start + i] ^ b[offset + i];
            return diff == 0;
        }

        private static int First(WorldFrame frame) => (frame.Offset + Block - 1) / Block;
        private static int End(WorldFrame frame) => (frame.Offset + frame.Size) / Block;
        internal bool Covers(int i) => (Offer[Header + (i >> 3)] & (1 << (i & 7))) != 0;

        internal static WorldDelta Restore(WorldDownload download, BinaryReader reader, long length,
            byte[] offer, SHA256 sha)
        {
            if (offer?.Length != Header + (download.Count + 7) / 8 ||
                download.TotalBytes > WorldSnapshot.Limit || download.Complete) return null;
            var source = WorldSnapshot.ReadBase(reader, length, offer, sha);
            return source == null ? null : new WorldDelta(source, null, offer);
        }

        internal bool Authenticate(byte[] request) => Equal(request, 0, Offer, Hash, WorldTcp.TokenSize);

        internal byte[] Request(byte[] have)
        {
            var request = new byte[WorldTcp.TokenSize + have.Length];
            Buffer.BlockCopy(Offer, Hash, request, 0, WorldTcp.TokenSize);
            Buffer.BlockCopy(have, 0, request, WorldTcp.TokenSize, have.Length);
            return request;
        }

        private static bool Missing(byte[] request, int i) =>
            (request[WorldTcp.TokenSize + (i >> 3)] & (1 << (i & 7))) == 0;

        // A patch either describes COPY/LITERAL operations or a compressed XOR
        // mask for fixed-size arrays. Use the smaller of the cheap candidates.
        private static byte[] Encode(byte[] source, byte[] target, int limit, out bool xor)
        {
            xor = false;
            if (source == null || target == null) return null;
            if (source.Length == target.Length)
            {
                for (int i = 0; i < target.Length; i++) target[i] ^= source[i];
                byte[] mask = WorldFrameCodec.Compress(target);
                if (mask != null && mask.Length < limit)
                {
                    xor = true;
                    return mask;
                }
                for (int i = 0; i < target.Length; i++) target[i] ^= source[i];
            }
            var patch = WorldByteDelta.Encode(source, target);
            return patch != null && patch.Length < limit ? patch : null;
        }

        internal void Send(byte[] request, Action<byte[]> send, Func<bool> stopped)
        {
            int remaining = MaxPayload;
            foreach (var (index, frame) in _plan)
            {
                if (stopped()) return;
                int missing = 0;
                for (int i = First(frame); i < End(frame); i++)
                    if (Missing(request, i)) missing += Block;
                if (missing < 2 * Block || missing < frame.Size / 3) continue;
                var patch = Encode(WorldFrameCodec.Decompress(_source.Bytes, _source.Frames[index]),
                    WorldFrameCodec.Decompress(_target.Bytes, frame),
                    Math.Min(remaining, missing / 2), out bool xor);
                if (patch == null) continue;
                remaining -= patch.Length;

                using var buffer = new MemoryStream(20 + patch.Length);
                using var writer = new BinaryWriter(buffer);
                writer.Write(index);
                writer.Write(frame.Offset);
                writer.Write(frame.Size);
                writer.Write(frame.RawSize);
                writer.Write(xor ? -patch.Length : patch.Length);
                writer.Write(patch);
                send(buffer.GetBuffer());
            }
            send(BitConverter.GetBytes(-1));
        }

        internal void Receive(Stream input, byte[] request, int total, Action<int, byte[]> accept,
            Action<int> received)
        {
            using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, true);
            int budget = Budget, remaining = MaxPayload;
            for (int n = 0; n <= MaxFrames; n++)
            {
                int index = reader.ReadInt32();
                received(4);
                if (index == -1) return;
                if (index < 0 || index >= _source.Frames.Length || n == MaxFrames)
                    throw new InvalidDataException("Invalid delta frame.");
                var frame = new WorldFrame(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                int signed = reader.ReadInt32();
                var previous = _source.Frames[index];
                if (frame.Offset < 0 || frame.Size < 3 * Block || frame.Size > total - frame.Offset ||
                    frame.RawSize <= 0 || frame.RawSize > budget || previous.RawSize <= 0 ||
                    previous.RawSize > budget || signed == 0 || signed < -remaining || signed > remaining ||
                    (signed < 0 && previous.RawSize != frame.RawSize))
                    throw new InvalidDataException("Invalid delta lengths.");
                budget -= Math.Max(previous.RawSize, frame.RawSize);
                int length = Math.Abs(signed);
                remaining -= length;
                var patch = reader.ReadBytes(length);
                if (patch.Length != length) throw new EndOfStreamException();
                received(16 + length);
                var source = WorldFrameCodec.Decompress(_source.Bytes, previous);
                if (source == null) return;
                byte[] raw;
                if (signed < 0)
                {
                    raw = WorldFrameCodec.Decompress(patch, new WorldFrame(0, length, frame.RawSize));
                    if (raw == null) return;
                    for (int i = 0; i < raw.Length; i++) raw[i] ^= source[i];
                }
                else if (!WorldByteDelta.TryDecode(source, patch, frame.RawSize, out raw)) return;

                var encoded = WorldFrameCodec.Compress(raw);
                if (encoded?.Length != frame.Size) continue;
                for (int i = First(frame); i < End(frame); i++)
                {
                    if (!Covers(i) || !Missing(request, i)) continue;
                    var block = new byte[Block];
                    Buffer.BlockCopy(encoded, i * Block - frame.Offset, block, 0, Block);
                    accept(i, block); // WorldDownload.Add verifies size and SHA-256.
                }
            }
        }
    }
}
