using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class WorldCacheBenchmarkTests
    {
        private const int Bytes = 49_178_214;
        private const int Size = WorldDownload.BlockSize;
        private const int Full = Bytes / Size;
        private const int Count = Full + 1;
        private const int Header = sizeof(int) + WorldDownload.HashSize;
        private const int Slot = Size + Header;
        private const int BadSlot = Full / 2;
        private const int Runs = 5;

        private enum Scenario { Cold, Hot, Replaced, BlockShift, ByteShift, Corrupt, Reconnect }

        private static byte[][] Original()
        {
            var random = new Random(2317);
            var blocks = new byte[Count][];
            for (int i = 0; i < Count; ++i)
            {
                blocks[i] = new byte[Math.Min(Size, Bytes - i * Size)];
                random.NextBytes(blocks[i]);
            }
            return blocks;
        }

        private static byte[][] Target(byte[][] original, Scenario scenario)
        {
            var blocks = (byte[][])original.Clone();
            var random = new Random(105);
            if (scenario == Scenario.Replaced)
            {
                // Every twentieth full block, preserving the short last block.
                for (int i = 19; i < Full; i += 20)
                {
                    blocks[i] = new byte[Size];
                    random.NextBytes(blocks[i]);
                }
            }
            else if (scenario == Scenario.BlockShift)
            {
                blocks[0] = new byte[Size];
                random.NextBytes(blocks[0]);
                Array.Copy(original, 0, blocks, 1, Full - 1);
                blocks[Full] = new byte[Bytes % Size];
                Buffer.BlockCopy(original[Full - 1], 0, blocks[Full], 0, blocks[Full].Length);
            }
            else if (scenario == Scenario.ByteShift)
            {
                for (int i = 0; i < Count; ++i)
                {
                    var block = new byte[original[i].Length];
                    block[0] = i == 0 ? (byte)0x91 : original[i - 1][Size - 1];
                    Buffer.BlockCopy(original[i], 0, block, 1, block.Length - 1);
                    blocks[i] = block;
                }
            }
            return blocks;
        }

        [Test, Explicit("Local world cache benchmark with temporary storage and no network traffic.")]
        public async Task CompareWorldCache()
        {
            var directory = Path.Combine(Path.GetTempPath(), "cs2m-bench-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, WorldDownloadCache.FileName);
            string seed = Path.Combine(directory, "seed.bin");
            Directory.CreateDirectory(directory);
            var cache = new WorldDownloadCache(directory);
            try
            {
                var original = Original();
                var manifest = WorldDownload.BuildManifest(original, Bytes);
                var full = await cache.OpenAsync(Bytes, manifest);
                Assert.That(full.CacheStatus, Is.EqualTo("empty"));
                var intact = new WorldDownload(Bytes, manifest);
                var partial = new WorldDownload(Bytes, manifest);
                var merged = new WorldDownload(Bytes, manifest);
                for (int i = 0; i < Count; ++i)
                {
                    full.Add(i, original[i]);
                    if (i != BadSlot) intact.Add(i, original[i]);
                    if (i >= 300 && i < 1200) partial.Add(i, original[i]);
                    if (i < 1200) merged.Add(i, original[i]);
                }
                await cache.FlushAsync();
                File.Move(path, seed);
                TestContext.Out.WriteLine($"bytes={Bytes} blocks={Count} full={Full} block={Size} tail={Bytes % Size} manifest={manifest.Length} runs={Runs} after one warmup, ms median [min..max]");
                TestContext.Out.WriteLine("Replaced=75 of 1500 full blocks. Shifts prepend and trim to original size. Corrupt=one payload byte. Reconnect=RAM 300..1199 plus disk 0..599.");
                TestContext.Out.WriteLine("hash=host BuildManifest. match=RAM-only lookup over equivalent valid slots. restore=client OpenAsync with disk validation and rewrites. Both include bitmap. Timings are independent, OS file cache not cleared.");
                foreach (Scenario scenario in Enum.GetValues(typeof(Scenario)))
                {
                    var reference = scenario switch
                    {
                        Scenario.Cold => null,
                        Scenario.Corrupt => intact,
                        Scenario.Reconnect => merged,
                        _ => full
                    };
                    await Measure(scenario, Target(original, scenario), reference,
                        scenario == Scenario.Reconnect ? partial : null, seed, path, cache);
                }
            }
            finally
            {
                await cache.FlushAsync();
                File.Delete(seed);
                File.Delete(path);
                Directory.Delete(directory);
            }
        }

        private static void PrepareFile(Scenario scenario, string seed, string path)
        {
            // Restore mutates slots. Always start from the same unmodified fixture.
            if (scenario == Scenario.Cold)
            {
                File.Delete(path);
                return;
            }
            File.Copy(seed, path, true);
            if (scenario == Scenario.Reconnect)
            {
                using var partial = File.OpenWrite(path);
                partial.SetLength(600L * Slot);
            }
            if (scenario == Scenario.Corrupt)
            {
                using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
                file.Position = BadSlot * Slot + Header + 13;
                var value = file.ReadByte();
                Assert.That(value, Is.GreaterThanOrEqualTo(0));
                file.Position--;
                file.WriteByte((byte)(value ^ 1));
            }
        }

        private static async Task Measure(Scenario scenario, byte[][] target, WorldDownload reference,
            WorldDownload previous, string seed, string path, WorldDownloadCache cache)
        {
            var hash = new double[Runs];
            var match = new double[Runs];
            var restore = new double[Runs];
            WorldDownload result = null;
            for (int run = -1; run < Runs; ++run)
            {
                PrepareFile(scenario, seed, path);
                var watch = Stopwatch.StartNew();
                var manifest = WorldDownload.BuildManifest(target, Bytes);
                double hashMs = watch.Elapsed.TotalMilliseconds;

                watch.Restart();
                var memory = new WorldDownload(Bytes, manifest);
                var lookup = new WorldDownload.ReuseIndex(memory);
                if (reference != null) lookup.ReuseMemory(reference);
                var expected = memory.GetHaveBitmap();
                double matchMs = watch.Elapsed.TotalMilliseconds;

                watch.Restart();
                result = await cache.OpenAsync(Bytes, manifest, previous);
                var bitmap = result.GetHaveBitmap();
                double restoreMs = watch.Elapsed.TotalMilliseconds;

                Assert.That(result.CacheStatus, Is.EqualTo(scenario == Scenario.Cold ? "empty" : "ready"));
                Assert.That(bitmap, Is.EqualTo(expected));
                Verify(scenario, result, target, bitmap);
                if (run < 0) continue;
                hash[run] = hashMs;
                match[run] = matchMs;
                restore[run] = restoreMs;
            }
            int reused = result.ReceivedBytes;
            TestContext.Out.WriteLine(FormattableString.Invariant(
                $"{scenario} RAM={result.MemoryHits} disk={result.DiskHits} moved={result.RelocatedHits} damaged={result.DamagedSlots} reused={reused} ({100.0 * reused / Bytes:F3}%) remaining={Bytes - reused} hash={Median(hash)} match={Median(match)} restore={Median(restore)}"));
        }

        private static string Median(double[] ms)
        {
            Array.Sort(ms);
            return FormattableString.Invariant($"{ms[Runs / 2]:F3} [{ms[0]:F3}..{ms[Runs - 1]:F3}]");
        }

        private static void Verify(Scenario scenario, WorldDownload download, byte[][] target, byte[] bitmap)
        {
            int hits = 0, bytes = 0;
            for (int i = 0; i < Count; ++i)
            {
                bool hit = scenario switch
                {
                    Scenario.Cold or Scenario.ByteShift => false,
                    Scenario.Replaced => i % 20 != 19,
                    Scenario.BlockShift => i > 0 && i < Full,
                    Scenario.Corrupt => i != BadSlot,
                    Scenario.Reconnect => i < 1200,
                    _ => true
                };
                var block = download.GetBlock(i);
                if (hit != (block != null) || hit != ((bitmap[i >> 3] & (1 << (i & 7))) != 0))
                    Assert.Fail($"{scenario} incorrect have bit or block at {i}");
                if (!hit) continue;
                hits++;
                bytes += target[i].Length;
                if (block.Length != target[i].Length) Assert.Fail($"{scenario} invalid length at {i}");
                for (int j = 0; j < block.Length; ++j)
                    if (block[j] != target[i][j]) Assert.Fail($"{scenario} invalid byte at {i}:{j}");
            }
            Assert.That(download.ReceivedBytes, Is.EqualTo(bytes));
            Assert.That(download.MemoryHits, Is.EqualTo(scenario == Scenario.Reconnect ? 900 : 0));
            Assert.That(download.DiskHits, Is.EqualTo(hits - download.MemoryHits));
            Assert.That(download.RelocatedHits, Is.EqualTo(scenario == Scenario.BlockShift ? Full - 1 : 0));
            Assert.That(download.DamagedSlots, Is.EqualTo(scenario == Scenario.Corrupt ? 1 : 0));
        }
    }
}
