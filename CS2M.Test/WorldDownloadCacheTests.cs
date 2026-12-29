using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldDownloadCacheTests
    {
        private const int Size = WorldDownload.BlockSize;
        private string _directory;
        private string CacheFile => Path.Combine(_directory, WorldDownloadCache.FileName);

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "cs2m-download-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_directory, true);
        }

        private static byte[] Block(byte marker, int length = Size)
        {
            var data = new byte[length];
            data[length - 1] = marker;
            return data;
        }

        private static Task<WorldDownload> Open(WorldDownloadCache cache, params byte[][] blocks) =>
            OpenCity(cache, null, blocks);

        private static Task<WorldDownload> OpenCity(WorldDownloadCache cache, byte[] key, params byte[][] blocks)
        {
            int totalBytes = Size * (blocks.Length - 1) + blocks[blocks.Length - 1].Length;
            return cache.OpenAsync(totalBytes, WorldDownload.BuildManifest(blocks, totalBytes), cityKey: key);
        }

        [Test]
        public async Task ReorderedShorterManifestReusesOldTailAndPersistsNewOffsets()
        {
            var cache = new WorldDownloadCache(_directory);
            byte[][] blocks = { Block(1), Block(2), Block(3), Block(4), Block(5, 6) };
            WorldDownload first = await Open(cache, blocks);
            for (int i = 0; i < blocks.Length; i++) first.Add(i, blocks[i]);
            byte[][] reordered = { blocks[3], blocks[0], blocks[3], blocks[4] };
            WorldDownload next = await Open(cache, reordered);
            Assert.That(next.Complete, Is.True);
            Assert.That(next.DiskHits, Is.EqualTo(4));
            Assert.That(next.RelocatedHits, Is.EqualTo(4));
            Assert.That(next.UnmatchedSlots, Is.EqualTo(2));
            Assert.That(next.GetBlock(2), Is.SameAs(next.GetBlock(0)));
            using var restored = next.ToStream();
            Assert.That(restored.GetSlices(), Is.EqualTo(reordered));
            var restart = await Open(new WorldDownloadCache(_directory), reordered);
            Assert.That(restart.Complete, Is.True);
            using var result = restart.ToStream();
            Assert.That(result.GetSlices(), Is.EqualTo(reordered));
        }

        [Test]
        public async Task BadRelocatedPayloadCannotBeAdvertisedButAnotherVerifiedCopyCan()
        {
            var cache = new WorldDownloadCache(_directory);
            byte[][] old = { Block(1), Block(2), Block(2) };
            WorldDownload first = await Open(cache, old);
            for (int i = 0; i < old.Length; i++) first.Add(i, old[i]);
            await cache.FlushAsync();
            using (var file = File.OpenWrite(CacheFile))
            {
                for (int i = 0; i < 2; i++)
                {
                    file.Position = i * (Size + sizeof(int) + WorldDownload.HashSize) + sizeof(int) + WorldDownload.HashSize;
                    file.WriteByte(77);
                }
            }
            var next = await Open(cache, old[1], old[0]);
            Assert.That(next.DamagedSlots, Is.EqualTo(2));
            Assert.That(next.GetHaveBitmap(), Is.EqualTo(new byte[] { 1 }));
            Assert.That(next.DiskHits, Is.EqualTo(1));
            Assert.That(next.RelocatedHits, Is.EqualTo(1));
            next.Add(1, old[0]);
            await cache.FlushAsync();
            Assert.That((await Open(cache, old[1], old[0])).Complete, Is.True);
        }

        [Test]
        public async Task InterruptedDownloadUsesBothMovedMemoryAndDiskBlocks()
        {
            var cache = new WorldDownloadCache(_directory);
            byte[][] old = { Block(1), Block(2), Block(3), Block(4, 25) };
            var previous = new WorldDownload(3 * Size + 25, WorldDownload.BuildManifest(old, 3 * Size + 25));
            previous.Add(1, old[1]);
            previous.Add(3, old[3]);
            WorldDownload disk = await Open(cache, old);
            disk.Add(0, old[0]);
            byte[][] fresh = { old[1], old[0], Block(5), old[3] };
            var next = await cache.OpenAsync(3 * Size + 25, WorldDownload.BuildManifest(fresh, 3 * Size + 25), previous);
            Assert.That(next.GetHaveBitmap(), Is.EqualTo(new byte[] { 11 }));
            Assert.That(next.MemoryHits, Is.EqualTo(2));
            Assert.That(next.DiskHits, Is.EqualTo(1));
            Assert.That(next.RelocatedHits, Is.EqualTo(2));
            Assert.That(next.CacheSummary, Does.Contain("missing=1/4"));
            next.Add(2, fresh[2]);
            await cache.FlushAsync();
            Assert.That((await Open(cache, fresh)).Complete, Is.True);
        }

        [Test]
        public async Task RestartAdvertisesOnlyVerifiedBlocksIncludingOutOfOrderTail()
        {
            var cache = new WorldDownloadCache(_directory);
            byte[][] blocks = { Block(1), Block(2), Block(3, 17) };
            WorldDownload first = await Open(cache, blocks);
            first.Add(2, blocks[2]);
            first.Add(0, blocks[0]);
            Assert.Throws<InvalidDataException>(() => first.Add(1, Block(9)));
            await cache.FlushAsync();

            var restarted = new WorldDownloadCache(_directory);
            WorldDownload next = await Open(restarted, blocks);
            Assert.That(next.ReceivedBytes, Is.EqualTo(Size + 17));
            Assert.That(next.GetHaveBitmap(), Is.EqualTo(new byte[] { 5 }));
            next.Add(1, blocks[1]);
            await restarted.FlushAsync();
            WorldDownload complete = await Open(new WorldDownloadCache(_directory), blocks);
            Assert.That(complete.Complete, Is.True);
            using var stream = complete.ToStream();
            Assert.That(stream.GetSlices(), Is.EqualTo(blocks));
            Assert.That(Directory.GetFiles(_directory), Has.Length.EqualTo(1));
        }

        [Test]
        public async Task CorruptPayloadAndTruncatedTailLeaveOtherSlotsUsable()
        {
            var cache = new WorldDownloadCache(_directory);
            byte[][] blocks = { Block(1), Block(2), Block(3, 10) };
            WorldDownload first = await Open(cache, blocks);
            for (int i = 0; i < blocks.Length; i++) first.Add(i, blocks[i]);
            await cache.FlushAsync();
            using (var file = File.OpenWrite(CacheFile))
            {
                file.Position = sizeof(int) + WorldDownload.HashSize + 1;
                file.WriteByte(42);
                file.SetLength(file.Length - 1);
            }

            WorldDownload next = await Open(new WorldDownloadCache(_directory), blocks);
            Assert.That(next.GetHaveBitmap(), Is.EqualTo(new byte[] { 2 }));
            Assert.That(next.ReceivedBytes, Is.EqualTo(Size));
        }

        [Test]
        public async Task NextManifestWaitsForWritesAndRetiresChangedSlots()
        {
            var cache = new WorldDownloadCache(_directory);
            byte[][] old = { Block(1), Block(2), Block(3, 5) };
            WorldDownload first = await Open(cache, old);
            first.Add(0, old[0]);
            first.Add(1, old[1]);

            // Deliberately reconnect without an explicit flush.
            WorldDownload second = await Open(cache, Block(4), Block(2), Block(3, 8));
            Assert.That(second.GetHaveBitmap(), Is.EqualTo(new byte[] { 2 }));
            first.Add(2, old[2]); // a stale writer must not resurrect the previous snapshot
            await cache.FlushAsync();
            WorldDownload next = await Open(new WorldDownloadCache(_directory), old);
            Assert.That(next.GetHaveBitmap(), Is.EqualTo(new byte[] { 2 }));
        }

        [Test]
        public async Task ExistingRamBlocksFillHolesInDiskCache()
        {
            byte[][] blocks = { Block(4), Block(5, 6) };
            byte[] manifest = WorldDownload.BuildManifest(blocks, Size + 6);
            var previous = new WorldDownload(Size + 6, manifest);
            previous.Add(1, blocks[1]);
            var cache = new WorldDownloadCache(_directory);
            WorldDownload current = await Open(cache, blocks);
            current.Add(0, blocks[0]);

            WorldDownload combined = await cache.OpenAsync(Size + 6, manifest, previous);
            Assert.That(combined.Complete, Is.True);
            Assert.That(combined.GetBlock(1), Is.SameAs(blocks[1]));
            Assert.That((await Open(new WorldDownloadCache(_directory), blocks)).Complete, Is.True);
        }

        [TestCase(-365, false)]
        [TestCase(2, false)]
        [TestCase(-365, true)]
        [TestCase(2, true)]
        public async Task VerifiedDataSurvivesLongAbsenceAndClockSkew(int days, bool keyed)
        {
            var cache = new WorldDownloadCache(_directory);
            byte[] key = keyed ? Block(1, WorldDownload.HashSize) : null;
            byte[] block = Block(1, 23);
            (await OpenCity(cache, key, block)).Add(0, block);
            await cache.FlushAsync();
            string path = keyed ? WorldCacheFiles.PathFor(_directory, key, false) : CacheFile;
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(days));
            WorldDownload next = await OpenCity(new WorldDownloadCache(_directory), key, block);
            Assert.That(next.Complete, Is.True);
            Assert.That(next.CacheStatus, Is.EqualTo("ready"));
            Assert.That(next.DiskHits, Is.EqualTo(1));
            if (keyed) Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
        }

        [Test]
        public async Task ChangingCitiesDrainsPendingWritesAndPreservesEachPartialDownload()
        {
            byte[] firstKey = Block(1, WorldDownload.HashSize);
            byte[] secondKey = Block(2, WorldDownload.HashSize);
            byte[][] first = { Block(1), Block(2), Block(3, 5) };
            byte[][] second = { Block(4), Block(5), Block(6, 5) };
            var cache = new WorldDownloadCache(_directory);
            var a = await OpenCity(cache, firstKey, first);
            a.Add(2, first[2]);
            // Switch while a batch is pending, then deliver a stale block.
            var b = await OpenCity(cache, secondKey, second);
            a.Add(0, first[0]);
            b.Add(0, second[0]);
            await cache.FlushAsync();

            var restart = new WorldDownloadCache(_directory);
            var resumed = await OpenCity(restart, firstKey, first);
            Assert.That(resumed.GetHaveBitmap(), Is.EqualTo(new byte[] { 4 }));
            resumed.Add(0, first[0]);
            resumed.Add(1, first[1]);
            Assert.That((await OpenCity(restart, secondKey, second)).GetHaveBitmap(), Is.EqualTo(new byte[] { 1 }));
            Assert.That((await OpenCity(restart, firstKey, first)).Complete, Is.True);
            Assert.That(File.Exists(CacheFile), Is.False);
        }

        [Test]
        public async Task NewCityImportsOnlyVerifiedLegacySlotsAndKeepsThemWhenLegacyChanges()
        {
            var cache = new WorldDownloadCache(_directory);
            byte[] key = Block(1, WorldDownload.HashSize);
            byte[][] blocks = { Block(1), Block(2), Block(3, 11) };
            var legacy = await Open(cache, blocks);
            for (int i = 0; i < blocks.Length; i++) legacy.Add(i, blocks[i]);
            await cache.FlushAsync();
            using (var file = File.OpenWrite(CacheFile))
            {
                file.Position = sizeof(int) + WorldDownload.HashSize;
                file.WriteByte(77);
            }
            File.SetLastWriteTimeUtc(CacheFile, DateTime.UtcNow.AddDays(-7));
            var before = File.ReadAllBytes(CacheFile);

            byte[][] target = { blocks[0], Block(8), blocks[2] };
            var migrated = await OpenCity(cache, key, target);
            Assert.That(migrated.GetHaveBitmap(), Is.EqualTo(new byte[] { 4 }));
            Assert.That(migrated.DamagedSlots, Is.EqualTo(1));
            Assert.That(migrated.UnmatchedSlots, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(CacheFile), Is.EqualTo(before));

            await Open(cache, Block(9));
            var restored = await OpenCity(new WorldDownloadCache(_directory), key, target);
            Assert.That(restored.GetHaveBitmap(), Is.EqualTo(new byte[] { 4 }));
            Assert.That(restored.DamagedSlots, Is.Zero);
            Assert.That(restored.UnmatchedSlots, Is.Zero);
        }

        [Test]
        public async Task InaccessibleLegacyFileDoesNotBlockNewCityWrites()
        {
            var cache = new WorldDownloadCache(_directory);
            byte[] key = Block(1, WorldDownload.HashSize);
            byte[] block = Block(1, 31);
            using var busy = File.Create(CacheFile);
            var first = await OpenCity(cache, key, block);
            first.Add(0, block);
            await cache.FlushAsync();
            Assert.That((await OpenCity(new WorldDownloadCache(_directory), key, block)).Complete, Is.True);
        }

        [Test]
        public async Task DiskBudgetDoesNotLimitAcceptedNetworkData()
        {
            var cache = new WorldDownloadCache(_directory);
            int index = WorldDownloadCache.MaxBlocks;
            byte[] tail = Block(1, 3);
            var manifest = new byte[(index + 1) * WorldDownload.HashSize];
            using SHA256 sha = SHA256.Create();
            sha.ComputeHash(tail).CopyTo(manifest, index * WorldDownload.HashSize);
            WorldDownload download = await cache.OpenAsync(index * Size + tail.Length, manifest);
            Assert.That(download.Add(index, tail), Is.True);
            await cache.FlushAsync();
            Assert.That(new FileInfo(CacheFile).Length, Is.Zero);
        }

        [Test]
        public async Task UnavailableStorageLeavesNetworkAndManifestValidationIntact()
        {
            string path = Path.Combine(_directory, "file");
            File.WriteAllText(path, "occupied");
            var cache = new WorldDownloadCache(path);
            Assert.Throws<InvalidDataException>(() => { _ = cache.OpenAsync(1, new byte[1]); });
            byte[] block = Block(1, 17);
            WorldDownload download = await Open(cache, block);
            Assert.That(download.CacheStatus, Does.StartWith("unavailable:"));
            Assert.That(download.Add(0, block), Is.True);
            Assert.That(download.Complete, Is.True);
            await cache.FlushAsync();
            Assert.That(File.ReadAllText(path), Is.EqualTo("occupied"));
        }
    }
}
