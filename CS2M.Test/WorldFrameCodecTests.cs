using System;
using System.IO;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldFrameCodecTests
    {
        // A single-segment Zstd frame containing one raw block with three bytes.
        private static readonly byte[] Payload = { 0x28, 0xb5, 0x2f, 0xfd, 0x20, 3, 25, 0, 0, 1, 2, 3 };

        private static byte[] World(params (int raw, byte[] payload)[] entries)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(2);
            writer.Write((ushort)0x1234);
            foreach (var (raw, payload) in entries)
            {
                writer.Write(raw);
                writer.Write(payload.Length);
                writer.Write(payload);
            }
            return stream.ToArray();
        }

        [Test]
        public void OffsetsPointToPayloadAndIncludeEmptyFrameIndices()
        {
            var world = World((3, Payload), (0, Array.Empty<byte>()), (3, Payload));
            Assert.That(WorldFrameCodec.TryParse(world, out var frames), Is.True);
            Assert.That(frames, Has.Length.EqualTo(3));
            Assert.That(frames[0].Offset, Is.EqualTo(14));
            Assert.That(frames[0].Size, Is.EqualTo(Payload.Length));
            Assert.That(frames[0].RawSize, Is.EqualTo(3));
            Assert.That(frames[1].Offset, Is.EqualTo(34));
            Assert.That(frames[1].Size, Is.Zero);
            Assert.That(frames[1].RawSize, Is.Zero);
            Assert.That(frames[2].Offset, Is.EqualTo(42));
            Assert.That(WorldFrameCodec.Decompress(world, frames[1]), Is.Null);
        }

        [Test]
        public void RejectsEveryTruncationAndTrailingByte()
        {
            Assert.That(WorldFrameCodec.TryParse(null, out _), Is.False);
            Assert.That(WorldFrameCodec.TryParse(new byte[12], out _), Is.False);
            var valid = World((3, Payload));
            for (int length = 0; length < valid.Length; length++)
            {
                var part = new byte[length];
                Buffer.BlockCopy(valid, 0, part, 0, length);
                Assert.That(WorldFrameCodec.TryParse(part, out _), Is.False);
            }
            Array.Resize(ref valid, valid.Length + 1);
            Assert.That(WorldFrameCodec.TryParse(valid, out var partial), Is.False);
            Assert.That(partial, Is.Null);
        }

        [Test]
        public void OversizedFramePreservesPositionsButCannotAllocateOutput()
        {
            const int large = WorldFrameCodec.MaxRawSize + 1;
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(new byte[] { 0x28, 0xb5, 0x2f, 0xfd, 0x80, 0x58 });
            writer.Write(large);
            // Each RLE block expands a single zero into 128 KiB.
            for (int i = 0; i < large - 1; i += 128 * 1024) writer.Write(0x100002);
            writer.Write(11);
            var world = World((large, stream.ToArray()), (3, Payload));
            Assert.That(WorldFrameCodec.TryParse(world, out var frames), Is.True);
            Assert.That(frames, Has.Length.EqualTo(2));
            Assert.That(frames[0].RawSize, Is.EqualTo(large));
            Assert.That(WorldFrameCodec.Decompress(world, frames[0]), Is.Null);
            Assert.That(frames[1].Offset, Is.EqualTo(world.Length - Payload.Length));
        }

        [TestCase(0, -1)]
        [TestCase(0, int.MaxValue)]
        [TestCase(6, -1)]
        [TestCase(6, 0)]
        [TestCase(6, 4)]
        [TestCase(10, -1)]
        [TestCase(10, 0)]
        [TestCase(10, int.MaxValue)]
        public void InvalidHeaderOrFrameSizeNeverReturnsPartialData(int offset, int value)
        {
            var world = World((3, Payload), (3, Payload));
            Buffer.BlockCopy(BitConverter.GetBytes(value), 0, world, offset, 4);
            Assert.That(WorldFrameCodec.TryParse(world, out var frames), Is.False);
            Assert.That(frames, Is.Null);
        }

        [TestCase(0, 0)]
        [TestCase(4, 0xff)]
        [TestCase(5, 4)]
        [TestCase(6, 24)] // no terminating block
        [TestCase(6, 31)] // reserved block type
        [TestCase(6, 33)] // block extends beyond the frame
        [TestCase(6, 17)] // bytes left after last block
        public void InconsistentZstdLayoutIsRejectedBeforeNativeAccess(int index, int value)
        {
            var world = World((3, Payload));
            world[14 + index] = (byte)value;
            Assert.That(WorldFrameCodec.TryParse(world, out _), Is.False);
            Assert.That(WorldFrameCodec.Decompress(world, new WorldFrame(14, Payload.Length, 3)), Is.Null);
        }

        [Test]
        public void CallerCannotBypassBoundsUsingForgedDescriptors()
        {
            var world = World((3, Payload));
            Assert.That(WorldFrameCodec.Decompress(null, new WorldFrame(0, 12, 3)), Is.Null);
            Assert.That(WorldFrameCodec.Decompress(world, new WorldFrame(-1, 12, 3)), Is.Null);
            Assert.That(WorldFrameCodec.Decompress(world, new WorldFrame(int.MaxValue, 12, 3)), Is.Null);
            Assert.That(WorldFrameCodec.Decompress(world, new WorldFrame(14, int.MaxValue, 3)), Is.Null);
            Assert.That(WorldFrameCodec.Decompress(world, new WorldFrame(14, 12, int.MaxValue)), Is.Null);
            Assert.That(WorldFrameCodec.Decompress(world, new WorldFrame(14, 12, 2)), Is.Null);
            Assert.That(WorldFrameCodec.Compress(null), Is.Null);
            Assert.That(WorldFrameCodec.Compress(Array.Empty<byte>()), Is.Null);
            Assert.That(WorldFrameCodec.Compress(new byte[WorldFrameCodec.MaxRawSize + 1]), Is.Null);
        }

        [Test, Explicit("Requires the installed game's PipelinePlugin on PATH and a local save stream.")]
        public void GameCodecReproducesEveryEligibleFrame()
        {
            var world = File.ReadAllBytes(Environment.GetEnvironmentVariable("CS2M_SPEED_NEW"));
            Assert.That(WorldFrameCodec.TryParse(world, out var frames), Is.True);
            int matched = 0;
            foreach (var frame in frames)
            {
                if (frame.RawSize == 0 || frame.RawSize > WorldFrameCodec.MaxRawSize) continue;
                var raw = WorldFrameCodec.Decompress(world, frame);
                Assert.That(raw, Has.Length.EqualTo(frame.RawSize));
                var encoded = WorldFrameCodec.Compress(raw);
                Assert.That(encoded, Has.Length.EqualTo(frame.Size));
                for (int i = 0; i < frame.Size; ++i)
                    if (encoded[i] != world[frame.Offset + i]) Assert.Fail($"Unexpected byte at {frame.Offset + i}");
                matched += frame.Size;
            }
            Assert.That(matched, Is.Positive);
        }
    }
}
