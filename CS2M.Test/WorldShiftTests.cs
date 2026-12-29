using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class WorldShiftTests
    {
        private const int Size = WorldDownload.BlockSize;
        private string _directory;
        private WorldDownloadCache _cache;
        private string FilePath => Path.Combine(_directory, WorldDownloadCache.FileName);
        private string SeedPath => Path.Combine(_directory, "seed.bin");

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "cs2m-shift-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _cache = new WorldDownloadCache(_directory);
        }

        [TearDown]
        public async Task TearDown()
        {
            await _cache.FlushAsync();
            Directory.Delete(_directory, true);
        }

        private static byte[][] Split(byte[] data)
        {
            var blocks = new byte[(data.Length + Size - 1) / Size][];
            for (int i = 0; i < blocks.Length; i++)
            {
                var block = new byte[Math.Min(Size, data.Length - i * Size)];
                Buffer.BlockCopy(data, i * Size, block, 0, block.Length);
                blocks[i] = block;
            }
            return blocks;
        }

        private static byte[] Original()
        {
            var bytes = new byte[Size * 5 + 200];
            new Random(1357).NextBytes(bytes);
            return bytes;
        }

        private static byte[] Shift(byte[] original, int count)
        {
            var bytes = new byte[original.Length + count];
            new Random(333).NextBytes(bytes);
            Buffer.BlockCopy(original, 0, bytes, count, original.Length);
            return bytes;
        }

        private async Task<WorldDownload> Seed(byte[] source, int missing = -1, byte[] cityKey = null)
        {
            var blocks = Split(source);
            var manifest = WorldDownload.BuildManifest(blocks, source.Length);
            var previous = await _cache.OpenAsync(source.Length, manifest, cityKey: cityKey);
            for (int i = 0; i < blocks.Length; i++)
                if (i != missing) previous.Add(i, blocks[i]);
            await _cache.FlushAsync();
            string path = cityKey == null ? FilePath : WorldCacheFiles.PathFor(_directory, cityKey, false);
            Assert.That(File.Exists(path), Is.True);
            return previous;
        }

        private static void VerifyAndComplete(WorldDownload download, byte[][] expected)
        {
            var bitmap = download.GetHaveBitmap();
            int restored = download.ReceivedBytes;
            int verified = 0;
            for (int i = 0; i < expected.Length; i++)
            {
                bool hit = download.GetBlock(i) != null;
                if (hit != ((bitmap[i >> 3] & (1 << (i & 7))) != 0)) Assert.Fail($"Invalid bitmap at {i}");
                if (hit) verified += expected[i].Length;
                else download.Add(i, expected[i]);
                var block = download.GetBlock(i);
                if (block.Length != expected[i].Length) Assert.Fail($"Invalid length at {i}");
                for (int j = 0; j < block.Length; j++)
                    if (block[j] != expected[i][j]) Assert.Fail($"Invalid byte {j} in block {i}");
            }
            Assert.That(verified, Is.EqualTo(restored));
            Assert.That(download.Complete, Is.True);
        }

        [TestCase(1, false)]
        [TestCase(1, true)]
        [TestCase(25292, false)]
        [TestCase(25292, true)]
        public async Task RestoresCrossSlotWindowsIncludingTail(int shift, bool memory)
        {
            var original = Original();
            var previous = await Seed(original);
            var target = Shift(original, shift);
            var blocks = Split(target);
            var cache = memory ? new WorldDownloadCache(null) : _cache;
            var download = await cache.OpenAsync(target.Length, WorldDownload.BuildManifest(blocks, target.Length),
                memory ? previous : null, WorldDownload.BuildPrefixes(blocks));
            Assert.That(download.GetBlock(0), Is.Null);
            Assert.That(download.ShiftedHits, Is.EqualTo(blocks.Length - 1));
            Assert.That(download.MemoryHits, Is.EqualTo(memory ? blocks.Length - 1 : 0));
            Assert.That(download.DiskHits, Is.EqualTo(memory ? 0 : blocks.Length - 1));
            VerifyAndComplete(download, blocks);
            if (memory) return;
            await _cache.FlushAsync();
            var reopened = await _cache.OpenAsync(target.Length, download.Manifest);
            Assert.That(reopened.Complete, Is.True);
            VerifyAndComplete(reopened, blocks);
        }

        [TestCase("payload")]
        [TestCase("length")]
        [TestCase("missing")]
        public async Task NeverAcceptsUnverifiedDataOrSpansMissingSlots(string damage)
        {
            var original = Original();
            await Seed(original, damage == "missing" ? 1 : -1);
            if (damage != "missing")
            {
                using var file = File.Open(FilePath, FileMode.Open, FileAccess.ReadWrite);
                file.Position = WorldDownloadCache.SlotSize;
                if (damage == "payload")
                {
                    file.Position += sizeof(int) + WorldDownload.HashSize + 42;
                    int old = file.ReadByte();
                    file.Position--;
                    file.WriteByte((byte)(old ^ 1));
                }
                else file.Write(BitConverter.GetBytes(Size - 1), 0, sizeof(int));
            }
            var target = Shift(original, 1);
            var blocks = Split(target);
            var download = await _cache.OpenAsync(target.Length, WorldDownload.BuildManifest(blocks, target.Length),
                prefixes: WorldDownload.BuildPrefixes(blocks));
            Assert.That(download.GetBlock(1), Is.Null);
            Assert.That(download.GetBlock(2) != null, Is.EqualTo(damage == "payload"));
            Assert.That(download.GetBlock(3), Is.Not.Null);
            VerifyAndComplete(download, blocks);
        }

        [Test]
        public async Task HintsAreOptionalAndCannotReplaceHashes()
        {
            var original = Original();
            var previous = await Seed(original);
            var target = Shift(original, 1);
            target[Size + 123] ^= 1;
            var blocks = Split(target);
            var manifest = WorldDownload.BuildManifest(blocks, target.Length);
            var prefixes = WorldDownload.BuildPrefixes(blocks);
            var memory = new WorldDownloadCache(null);
            foreach (byte[] bad in new[] { null, new byte[1], new byte[prefixes.Length + 1] })
            {
                var legacy = await memory.OpenAsync(target.Length, manifest, previous, bad);
                Assert.That(legacy.ReceivedBytes, Is.Zero);
            }
            var download = await memory.OpenAsync(target.Length, manifest, previous, prefixes);
            Assert.That(download.GetBlock(1), Is.Null);
            Assert.That(download.GetBlock(2), Is.Not.Null);
            VerifyAndComplete(download, blocks);
        }

        [Test]
        public void PrefixesPreserveByteOrderAndPadShortTails()
        {
            var block = new byte[Size];
            for (byte i = 0; i < 8; i++) block[i] = i;
            Assert.That(WorldDownload.BuildPrefixes(new[] { block, new byte[] { 9, 8, 7 } }),
                Is.EqualTo(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 9, 8, 7, 0, 0, 0, 0, 0 }));
        }

        [Test, Explicit("Requires two game snapshots and the installed PipelinePlugin on PATH.")]
        public async Task CompareDeltaTransfers()
        {
            var original = File.ReadAllBytes(Environment.GetEnvironmentVariable("CS2M_SPEED_OLD"));
            var updated = File.ReadAllBytes(Environment.GetEnvironmentVariable("CS2M_SPEED_NEW"));
            var cityKey = WorldCacheFiles.CityKey(Guid.NewGuid());
            var hostKey = WorldCacheFiles.HostKey(cityKey, "benchmark");
            string clientPath = WorldCacheFiles.PathFor(_directory, cityKey, false);
            string hostPath = WorldCacheFiles.PathFor(_directory, hostKey, true);
            var prior = await Seed(original, cityKey: cityKey);
            new WorldSnapshotStore(_directory).Save(hostKey,
                WorldSnapshot.Capture(Split(original), original.Length, prior.Manifest));
            File.Move(clientPath, SeedPath);
            int.TryParse(Environment.GetEnvironmentVariable("CS2M_SPEED_CAP_KIB"), out int cap);
            foreach (var (unchanged, delta) in new[] { (true, true), (false, false), (false, true) })
            {
                var target = unchanged ? original : updated;
                var blocks = Split(target);
                File.Copy(SeedPath, clientPath, true);
                var lastSession = DateTime.UtcNow.AddDays(-7);
                File.SetLastWriteTimeUtc(clientPath, lastSession);
                File.SetLastWriteTimeUtc(hostPath, lastSession);
                _cache = new WorldDownloadCache(_directory);
                var upload = new WorldUpload(1);
                var server = WorldTcpBenchmarkTests.FreePort();
                WorldTcpBenchmarkTests.Proxy proxy = null;
                TcpWorldReceiver receiver = null;
                try
                {
                    var clock = Stopwatch.StartNew();
                    var snapshot = delta ? new WorldSnapshotStore(_directory).Load(hostKey) : null;
                    double hostRead = clock.Elapsed.TotalMilliseconds;
                    if (delta) Assert.That(snapshot, Is.Not.Null);
                    var manifest = upload.Prepare(blocks, target.Length, snapshot, enablePatches: delta);
                    Assert.That(upload.OfferTcp(manifest, server.Address, server.Port, blocks), Is.True);
                    var download = await _cache.OpenAsync(target.Length, manifest.Payload, null,
                        manifest.Manifest.Prefixes, upload.DeltaOffer?.Payload, cityKey);
                    double setup = clock.Elapsed.TotalMilliseconds;
                    int missing = target.Length - download.ReceivedBytes;
                    Assert.That(download.CacheStatus, Is.EqualTo("ready"));
                    Assert.That(download.MemoryHits, Is.Zero);
                    if (cap > 0) proxy = new WorldTcpBenchmarkTests.Proxy(server, 120, 128 * 1024, cap * 1024, 0);
                    receiver = new TcpWorldReceiver(proxy?.Endpoint ?? server, manifest.TcpToken, download);
                    while (!receiver.Done && clock.Elapsed.TotalMinutes < 3) await Task.Delay(5);
                    clock.Stop();
                    TestContext.Out.WriteLine(FormattableString.Invariant(
                        $"unchanged={unchanged} delta={delta} limit_KiB={cap} old={original.Length} total={target.Length} reused={target.Length - missing} missing={missing} patched={receiver.PatchedBytes} payload={receiver.PatchPayload} wire={receiver.Transferred} error={receiver.PatchError} host_read_ms={hostRead:F1} setup_ms={setup:F1} total_ms={clock.Elapsed.TotalMilliseconds:F1} {download.CacheSummary}"));
                    Assert.That(receiver.Done, Is.True);
                    Assert.That(receiver.Error, Is.Null);
                    Assert.That(receiver.PatchError, Is.Null);
                    Assert.That(download.Complete, Is.True);
                    if (proxy != null) Assert.That(proxy.Forwarded, Is.EqualTo(receiver.Transferred));
                    if (unchanged)
                    {
                        Assert.That(download.DiskHits, Is.EqualTo(blocks.Length));
                        Assert.That(receiver.Connections, Is.Zero);
                        Assert.That(receiver.Transferred, Is.Zero);
                    }
                    else if (delta) Assert.That(receiver.PatchedBytes, Is.GreaterThan(receiver.PatchPayload));
                    VerifyAndComplete(download, blocks);
                    await _cache.FlushAsync();
                }
                finally
                {
                    receiver?.Stop();
                    upload.Cancel();
                    if (proxy != null) await proxy.StopAsync();
                }
            }
        }

        [Test, Explicit("Supply CS2M_SPEED_OLD and CS2M_SPEED_NEW paths to raw snapshots.")]
        public async Task CompareRealSnapshots()
        {
            var original = File.ReadAllBytes(Environment.GetEnvironmentVariable("CS2M_SPEED_OLD"));
            var target = File.ReadAllBytes(Environment.GetEnvironmentVariable("CS2M_SPEED_NEW"));
            var blocks = Split(target);
            await Seed(original);
            File.Move(FilePath, SeedPath);
            foreach (bool warm in new[] { false, true })
            {
                int baseline = 0;
                foreach (bool usePrefixes in new[] { false, true })
                {
                    File.Delete(FilePath);
                    if (warm) File.Copy(SeedPath, FilePath);
                    var watch = Stopwatch.StartNew();
                    byte[] manifest = WorldDownload.BuildManifest(blocks, target.Length);
                    byte[] prefixes = usePrefixes ? WorldDownload.BuildPrefixes(blocks) : null;
                    double buildMs = watch.Elapsed.TotalMilliseconds;
                    watch.Restart();
                    var download = await _cache.OpenAsync(target.Length, manifest, prefixes: prefixes);
                    watch.Stop();
                    Assert.That(download.CacheStatus, Is.EqualTo(warm ? "ready" : "empty"));
                    if (!warm) Assert.That(download.ReceivedBytes, Is.Zero);
                    if (!usePrefixes) baseline = download.ReceivedBytes;
                    else Assert.That(download.ReceivedBytes, Is.GreaterThanOrEqualTo(baseline));
                    TestContext.Out.WriteLine(FormattableString.Invariant(
                        $"warm={warm} prefixes={usePrefixes} old={original.Length} total={target.Length} reused={download.ReceivedBytes} remaining={target.Length - download.ReceivedBytes} manifest={manifest.Length} hints={prefixes?.Length ?? 0} build_ms={buildMs:F3} open_ms={watch.Elapsed.TotalMilliseconds:F3} {download.CacheSummary}"));
                    VerifyAndComplete(download, blocks);
                    await _cache.FlushAsync();
                }
            }
        }
    }
}
