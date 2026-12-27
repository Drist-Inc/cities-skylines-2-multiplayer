using System;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldByteDeltaTests
    {
        private static byte[] RandomBytes(int count, int seed)
        {
            var bytes = new byte[count];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }

        private static byte[] RoundTrip(byte[] source, byte[] target)
        {
            var delta = WorldByteDelta.Encode(source, target);
            Assert.That(delta, Is.Not.Null);
            Assert.That(delta.Length, Is.LessThan(target.Length));
            Assert.That(WorldByteDelta.TryDecode(source, delta, target.Length, out var actual), Is.True);
            Assert.That(actual, Is.EqualTo(target));
            return delta;
        }

        [TestCase(16)]
        [TestCase(64)]
        [TestCase(8192)]
        [TestCase(1048576)]
        public void IdenticalBytesUseASingleCopy(int length)
        {
            var bytes = new byte[length];
            Assert.That(RoundTrip(bytes, bytes).Length, Is.LessThanOrEqualTo(5));
        }

        [Test]
        public void CopiesReorderedAndRepeatedUnalignedRangesWithLiteralGaps()
        {
            var source = RandomBytes(120_000, 17);
            var target = RandomBytes(94_079, 31);
            Buffer.BlockCopy(source, 72_111, target, 0, 40_000);
            Buffer.BlockCopy(source, 7, target, 40_061, 14_000);
            Buffer.BlockCopy(source, 72_111, target, 54_073, 40_000);
            Assert.That(RoundTrip(source, target).Length, Is.LessThan(140));
        }

        [Test]
        public void FindsEachAlignmentAfterALongUnrelatedPrefix()
        {
            var source = RandomBytes(16_384, 55);
            for (int offset = 0; offset < 4; offset++)
            {
                var target = RandomBytes(40_000 + offset, 61);
                Buffer.BlockCopy(source, 0, target, target.Length - source.Length, source.Length);
                Assert.That(RoundTrip(source, target).Length, Is.LessThan(target.Length - source.Length + 16));
            }
        }

        [Test]
        public void HandlesInsertionsDeletionsAndEditsAcrossIntegerBoundaries()
        {
            var source = RandomBytes(120_000, 19);
            foreach (int gap in new[] { 1, 63, 64, 127, 128, 8191, 8192, 16384 })
            {
                var target = RandomBytes(source.Length + gap, gap);
                Buffer.BlockCopy(source, 0, target, 0, 2048);
                Buffer.BlockCopy(source, 2048, target, 2048 + gap, source.Length - 2048);
                target[target.Length - 16] ^= 1;
                RoundTrip(source, target);
                RoundTrip(target, source);
            }
        }

        [Test]
        public void NoUsefulMatchReturnsNull()
        {
            Assert.That(WorldByteDelta.Encode(RandomBytes(64_000, 1), RandomBytes(64_000, 2)), Is.Null);
            Assert.That(WorldByteDelta.Encode(new byte[15], new byte[32]), Is.Null);
        }

        [Test]
        public void RejectsEmptyOversizedAndNegativeLengths()
        {
            var valid = new byte[16];
            var copy = new byte[] { 33, 0 };
            const int limit = 32 * 1024 * 1024;
            foreach (var bad in new[] { null, Array.Empty<byte>(), new byte[limit + 1] })
            {
                Assert.That(WorldByteDelta.Encode(bad, valid), Is.Null);
                Assert.That(WorldByteDelta.Encode(valid, bad), Is.Null);
                Reject(bad, copy, valid.Length);
                Reject(valid, bad, valid.Length);
            }
            foreach (int length in new[] { int.MinValue, -1, 0, limit + 1, int.MaxValue })
                Reject(valid, copy, length);
        }

        [Test]
        public void RejectsTruncatedAndTrailingOperations()
        {
            var source = RandomBytes(300, 75);
            var target = new byte[260];
            Buffer.BlockCopy(source, 131, target, 65, 169);
            var delta = RoundTrip(source, target);
            for (int i = 0; i < delta.Length; i++)
            {
                var truncated = new byte[i];
                Buffer.BlockCopy(delta, 0, truncated, 0, i);
                Reject(source, truncated, target.Length);
            }
            Reject(source, delta, target.Length - 1);
            Reject(source, delta, target.Length + 1);
            Array.Resize(ref delta, delta.Length + 1);
            Reject(source, delta, target.Length);
        }

        [Test]
        public void RejectsInvalidTagsOffsetsAndUnboundedIntegers()
        {
            var source = new byte[32];
            foreach (var delta in new[]
            {
                new byte[] { 0, 65, 0 },                    // empty literal
                new byte[] { 1, 0, 65, 0 },                 // zero length copy
                new byte[] { 3, 0, 63, 0 },                 // short copy
                new byte[] { 65, 1 },                       // exceeds source
                new byte[] { 65, 128, 0 },                  // noncanonical offset
                new byte[] { 65, 255, 255, 255, 127 },      // large offset
                new byte[] { 193, 128, 128, 128, 0, 0 },    // overlong length
                new byte[] { 65, 128, 128, 128, 128, 0 },   // overlong offset
                new byte[] { 2, 0, 2, 0, 61, 0 },           // adjacent literal runs
                new byte[] { 255, 255, 255, 127, 0 },       // output overrun
                new byte[] { 65, 0, 33, 0 }                 // copy after end
            }) Reject(source, delta, 32);
        }

        private static void Reject(byte[] source, byte[] delta, int length)
        {
            Assert.That(WorldByteDelta.TryDecode(source, delta, length, out var result), Is.False);
            Assert.That(result, Is.Null);
        }
    }
}
