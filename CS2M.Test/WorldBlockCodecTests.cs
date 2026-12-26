extern alias MsgPack;
using System;
using System.IO;
using CS2M.Networking;
using MsgPack::MessagePack;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldBlockCodecTests
    {
        [TestCase(255)]
        [TestCase(256)]
        [TestCase(12345)]
        [TestCase(WorldDownload.BlockSize)]
        public void RepeatedDataRoundTrips(int length)
        {
            var block = new byte[length];
            for (int i = 0; i < length; i++)
            {
                block[i] = (byte)(i % 7);
            }

            byte[] payload = WorldBlockCodec.Encode(block, out bool compressed);
            Assert.That(compressed, Is.True);
            Assert.That(payload.Length, Is.LessThan(block.Length));
            Assert.That(WorldBlockCodec.Decode(payload, compressed), Is.EqualTo(block));
        }

        [Test]
        public void ZeroBlockShrinksByAtLeastNinetyPercent()
        {
            var block = new byte[WorldDownload.BlockSize];
            byte[] payload = WorldBlockCodec.Encode(block, out bool compressed);
            Assert.That(compressed, Is.True);
            Assert.That(payload.Length, Is.LessThan(block.Length / 10));
            Assert.That(WorldBlockCodec.Decode(payload, compressed), Is.EqualTo(block));
        }

        [TestCase(1)]
        [TestCase(12)]
        [TestCase(WorldDownload.BlockSize)]
        public void IncompressibleDataReusesOriginalBuffer(int length)
        {
            var block = new byte[length];
            new Random(731).NextBytes(block);
            byte[] payload = WorldBlockCodec.Encode(block, out bool compressed);
            Assert.That(compressed, Is.False);
            Assert.That(payload, Is.SameAs(block));
            Assert.That(WorldBlockCodec.Decode(payload, compressed), Is.SameAs(block));
        }

        [Test]
        public void InvalidInputSizesAreRejected()
        {
            foreach (byte[] invalid in new[] { null, Array.Empty<byte>(), new byte[WorldDownload.BlockSize + 1] })
            {
                Assert.Throws<InvalidDataException>(() => WorldBlockCodec.Encode(invalid, out _));
                Assert.Throws<InvalidDataException>(() => WorldBlockCodec.Decode(invalid, false));
                Assert.Throws<InvalidDataException>(() => WorldBlockCodec.Decode(invalid, true));
            }
        }

        [Test]
        public void RejectsCompressedBlockAboveDecompressionLimit()
        {
            byte[] payload = MessagePackSerializer.Serialize(new byte[WorldDownload.BlockSize + 1],
                MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4Block));
            Assert.That(payload.Length, Is.LessThan(WorldDownload.BlockSize));
            Assert.Throws<InvalidDataException>(() => WorldBlockCodec.Decode(payload, true));
        }

        [Test]
        public void RejectsInvalidFraming()
        {
            byte[] raw = MessagePackSerializer.Serialize(new byte[200]);
            Assert.Throws<InvalidDataException>(() => WorldBlockCodec.Decode(raw, true));

            // An LZ4 extension containing only the expected decompressed length.
            byte[] emptyFrame = { 0xc7, 5, 99, 0xd2, 0, 0, 1, 0 };
            Assert.Throws<InvalidDataException>(() => WorldBlockCodec.Decode(emptyFrame, true));

            byte[] payload = WorldBlockCodec.Encode(new byte[WorldDownload.BlockSize], out _);
            var truncated = new byte[payload.Length - 1];
            var padded = new byte[payload.Length + 1];
            Array.Copy(payload, truncated, truncated.Length);
            Array.Copy(payload, padded, payload.Length);
            Assert.Throws<InvalidDataException>(() => WorldBlockCodec.Decode(truncated, true));
            Assert.Throws<InvalidDataException>(() => WorldBlockCodec.Decode(padded, true));
        }
    }
}
