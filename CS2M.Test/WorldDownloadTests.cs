using System;
using System.IO;
using System.Security.Cryptography;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldDownloadTests
    {
        private const int Size = WorldDownload.BlockSize;

        private static byte[] Block(byte marker, int length = Size)
        {
            var bytes = new byte[length];
            bytes[length - 1] = marker;
            return bytes;
        }

        [Test]
        public void ManifestContainsConsecutiveSha256Digests()
        {
            byte[][] blocks = { Block(1), Block(2, 7) };
            byte[] manifest = WorldDownload.BuildManifest(blocks, Size + 7);

            using SHA256 sha = SHA256.Create();
            var expected = new byte[64];
            sha.ComputeHash(blocks[0]).CopyTo(expected, 0);
            sha.ComputeHash(blocks[1]).CopyTo(expected, 32);
            Assert.That(manifest, Is.EqualTo(expected));
        }

        [Test]
        public void OutOfOrderBlocksAndDuplicatesProduceOneOrderedStreamWithoutCopies()
        {
            const int total = 2 * Size + 7;
            byte[][] blocks = { Block(1), Block(2), Block(3, 7) };
            var download = new WorldDownload(total, WorldDownload.BuildManifest(blocks, total));

            Assert.That(download.Add(2, blocks[2]), Is.True);
            Assert.That(download.Add(0, blocks[0]), Is.True);
            Assert.That(download.Add(0, Block(1)), Is.False);
            Assert.That(download.ReceivedBytes, Is.EqualTo(Size + 7));
            Assert.That(download.Complete, Is.False);
            Assert.Throws<InvalidOperationException>(() => download.ToStream());
            Assert.That(download.Add(1, blocks[1]), Is.True);
            Assert.That(download.Complete, Is.True);
            Assert.That(download.ReceivedBytes, Is.EqualTo(total));

            using var stream = download.ToStream();
            Assert.That(stream.Length, Is.EqualTo(total));
            Assert.That(stream.GetSlices(), Has.Count.EqualTo(blocks.Length));
            for (int i = 0; i < blocks.Length; i++)
            {
                Assert.That(stream.GetSlices()[i], Is.SameAs(blocks[i]));
            }
        }

        [Test]
        public void BitmapUsesLowBitFirstAndZeroPadding()
        {
            var blocks = new byte[10][];
            for (byte i = 0; i < blocks.Length; i++)
            {
                blocks[i] = Block(i);
            }

            var download = new WorldDownload(10 * Size, WorldDownload.BuildManifest(blocks, 10 * Size));
            foreach (int i in new[] { 1, 7, 8 })
            {
                download.Add(i, blocks[i]);
            }

            Assert.That(download.GetHaveBitmap(), Is.EqualTo(new byte[] { 0x82, 0x01 }));
        }

        [Test]
        public void ReconnectReusesOnlyVerifiedBlocksThatStillMatch()
        {
            const int total = 3 * Size + 1;
            byte[][] original = { Block(1), Block(2), Block(3), Block(4, 1) };
            var previous = new WorldDownload(total, WorldDownload.BuildManifest(original, total));
            previous.Add(0, original[0]);
            previous.Add(1, original[1]);
            previous.Add(3, original[3]);

            byte[][] updated = { Block(1), Block(5), Block(3), Block(4, 1) };
            byte[] manifest = WorldDownload.BuildManifest(updated, total);
            var resumed = new WorldDownload(total, manifest, previous);
            Assert.That(resumed.GetHaveBitmap(), Is.EqualTo(new byte[] { 0x09 }));
            Assert.That(resumed.ReceivedBytes, Is.EqualTo(Size + 1));
            resumed.Add(1, updated[1]);
            resumed.Add(2, updated[2]);
            Assert.That(resumed.Complete, Is.True);

            using var stream = resumed.ToStream();
            Assert.That(stream.GetSlices()[0], Is.SameAs(original[0]));
            Assert.That(stream.GetSlices()[1], Is.SameAs(updated[1]));
            Assert.That(stream.GetSlices()[3], Is.SameAs(original[3]));
            stream.Clear();
            Assert.That(new WorldDownload(total, manifest, resumed).Complete, Is.True);
        }

        [Test]
        public void ReconnectRequiresCorrectLengthEvenWithSameManifest()
        {
            byte[] block = Block(1, 7);
            byte[] manifest = WorldDownload.BuildManifest(new[] { block }, 7);
            var previous = new WorldDownload(7, manifest);
            previous.Add(0, block);

            var resumed = new WorldDownload(8, manifest, previous);
            Assert.That(resumed.ReceivedBytes, Is.Zero);
            Assert.That(resumed.Complete, Is.False);
        }

        [Test]
        public void InvalidOrCorruptBlocksDoNotAdvanceProgress()
        {
            byte[][] blocks = { Block(1), Block(2, 4) };
            var download = new WorldDownload(Size + 4, WorldDownload.BuildManifest(blocks, Size + 4));
            Assert.Throws<InvalidDataException>(() => download.Add(-1, blocks[0]));
            Assert.Throws<InvalidDataException>(() => download.Add(2, blocks[0]));
            Assert.Throws<InvalidDataException>(() => download.Add(0, null));
            Assert.Throws<InvalidDataException>(() => download.Add(0, Block(1, Size - 1)));
            Assert.Throws<InvalidDataException>(() => download.Add(1, Block(2, 5)));
            Assert.Throws<InvalidDataException>(() => download.Add(1, Block(3, 4)));
            Assert.That(download.ReceivedBytes, Is.Zero);
            Assert.That(download.GetHaveBitmap(), Is.EqualTo(new byte[] { 0 }));
            Assert.That(download.Add(1, blocks[1]), Is.True);
            Assert.Throws<InvalidDataException>(() => download.Add(1, Block(3, 4)));
            Assert.That(download.ReceivedBytes, Is.EqualTo(4));
        }

        [Test]
        public void RejectsMalformedManifestAndInconsistentSaveSizes()
        {
            Assert.Throws<InvalidDataException>(() => new WorldDownload(0, Array.Empty<byte>()));
            Assert.Throws<InvalidDataException>(() => new WorldDownload(int.MinValue, new byte[32]));
            Assert.Throws<InvalidDataException>(() => new WorldDownload(1, null));
            Assert.Throws<InvalidDataException>(() => new WorldDownload(Size, new byte[33]));
            Assert.Throws<InvalidDataException>(() => new WorldDownload(Size + 1, new byte[32]));
            Assert.Throws<InvalidDataException>(() => WorldDownload.BuildManifest(null, 1));
            Assert.Throws<InvalidDataException>(() => WorldDownload.BuildManifest(Array.Empty<byte[]>(), 0));
            Assert.Throws<InvalidDataException>(() => WorldDownload.BuildManifest(new byte[1][], 1));
            Assert.Throws<InvalidDataException>(() => WorldDownload.BuildManifest(new[] { Block(1) }, Size + 1));
            Assert.Throws<InvalidDataException>(() => WorldDownload.BuildManifest(new[] { Block(1) }, Size - 1));
        }

        [Test]
        public void MaximumSizeAcceptsLastBlockWithoutAllocatingTheEntireSave()
        {
            const int count = 65536;
            byte[] tail = Block(9, Size - 1);
            var manifest = new byte[count * 32];
            using SHA256 sha = SHA256.Create();
            sha.ComputeHash(tail).CopyTo(manifest, manifest.Length - 32);

            var download = new WorldDownload(int.MaxValue, manifest);
            Assert.That(download.TotalBytes, Is.EqualTo(int.MaxValue));
            Assert.That(download.Add(count - 1, tail), Is.True);
            Assert.That(download.GetHaveBitmap()[count / 8 - 1], Is.EqualTo(0x80));
            Assert.That(download.ReceivedBytes, Is.EqualTo(tail.Length));
        }
    }
}
