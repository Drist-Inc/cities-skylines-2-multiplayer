using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CS2M.Commands.Data.Internal;
using CS2M.Mods;
using CS2M.Util;
using NUnit.Framework;

namespace CS2M.Test
{
    public class PlaysetInventoryTests
    {
        [TestCase("Mods", true)]
        [TestCase(@"\Mods\China", true)]
        [TestCase("CustomAssets/Props", true)]
        [TestCase(".cache/Mods/pdx_mods/100454_1", false)]
        [TestCase("Mods/../Saves", false)]
        [TestCase("Saves/Mods", false)]
        [TestCase("ModsData", false)]
        [TestCase("Maps", false)]
        [TestCase(null, false)]
        public void OnlyManualContentRootsAreEligible(string folder, bool eligible) =>
            Assert.That(PlaysetInventory.IsLocalModFolder(folder), Is.EqualTo(eligible));

        [TestCase("China Pack", ".zip", 100)]
        [TestCase("UI", ".mjs", 50)]
        [TestCase("Traffic", ".dll", 200)]
        public void OtherKindsOfAssetAreNotPackages(string name, string extension, long bytes) =>
            Assert.That(PlaysetInventory.PackageKey(name, extension, bytes), Is.Null);

        [TestCase(@"C:\Users\Name\Mods\Pack", 100)]
        [TestCase("parent/child", 100)]
        [TestCase("asset\nname", 100)]
        [TestCase("", 100)]
        [TestCase(null, 100)]
        [TestCase("Incomplete", 0)]
        [TestCase("Missing", -1)]
        public void InvalidMetadataStopsTheInventoryWithoutSendingPaths(string name, long bytes) =>
            Assert.Throws<InvalidDataException>(() => PlaysetInventory.PackageKey(name, ".cok", bytes));

        [Test]
        public void PackageIdentityIsStableAcrossInstallationsAndPreservesLargeSizes()
        {
            const long size = 7596160802L;
            string key = PlaysetInventory.PackageKey("UK Pack", ".cok", size);
            Assert.That(PlaysetInventory.PackageKey("uk pack", ".COK", size), Is.EqualTo(key));
            Assert.That(PlaysetInventory.PackageKey("UK Pack", ".cok", size - (1L << 32)), Is.Not.EqualTo(key));
            Assert.That(PlaysetInventory.PackageKey("Another pack", ".cok", size), Is.Not.EqualTo(key));
            Assert.That(PlaysetInventory.PackageKey("Cafe\u0301", ".cok", size),
                Is.EqualTo(PlaysetInventory.PackageKey("Caf\u00e9", ".cok", size)));
        }

        [Test]
        public void MissingOrDifferentContentStopsJoinEvenWhenCodeMatches()
        {
            var mods = new[] { (true, typeof(PlaysetInventoryTests)) };
            string pack = PlaysetInventory.PackageKey("China Pack", ".cok", 2169926519);
            var host = ModInventory.BuildInventory(mods, new[] { pack, pack });
            Assert.That(host, Has.Count.EqualTo(2));
            var remote = new PreconditionsCheckCommand { Mods = new() };
            foreach (var packages in new[] { Array.Empty<string>(), new[]
                { PlaysetInventory.PackageKey("China Pack", ".cok", 2169926518) } })
            {
                remote.LoadedMods = ModInventory.BuildInventory(mods, packages);
                var result = new PreconditionsUtil.Result();
                PreconditionsUtil.CheckMods(result, new(), host, remote);
                Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
                Assert.That(result.MissingMods, Is.EqualTo(new[] { pack }));
            }

            remote.LoadedMods = ModInventory.BuildInventory(mods, new[] { pack });
            var matching = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(matching, new(), host, remote);
            Assert.That(matching.Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE));
        }

        private static byte[] Archive(byte content, bool zip64 = false, string comment = "")
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            {
                var entry = zip.CreateEntry("Building.Prefab", CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);
                using var data = entry.Open();
                data.WriteByte(content);
            }
            var bytes = stream.ToArray();
            int end = bytes.Length - 22;
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            if (zip64)
            {
                stream.Position = end;
                writer.Write(0x06064b50);
                writer.Write(44L);
                writer.Write((ushort)45);
                writer.Write((ushort)45);
                writer.Write(0L);
                writer.Write(1L);
                writer.Write(1L);
                writer.Write((long)BitConverter.ToUInt32(bytes, end + 12));
                writer.Write((long)BitConverter.ToUInt32(bytes, end + 16));
                writer.Write(0x07064b50);
                writer.Write(0);
                writer.Write((long)end);
                writer.Write(1);
                writer.Write(bytes, end, 16);
                writer.Write(uint.MaxValue);
            }
            else stream.Position = end + 20;
            var text = Encoding.UTF8.GetBytes(comment);
            writer.Write((ushort)text.Length);
            writer.Write(text);
            return stream.ToArray();
        }

        private static string Digest(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes, false);
            return PlaysetInventory.DirectoryDigest(stream, bytes.Length);
        }

        [TestCase(false, "")]
        [TestCase(true, "")]
        [TestCase(true, "archive comment")]
        [TestCase(false, "archive comment")]
        public void FingerprintCoversExactlyTheDirectoryAndFooter(bool zip64, string comment)
        {
            var bytes = Archive(1, zip64, comment);
            int end = bytes.Length - 22 - Encoding.UTF8.GetByteCount(comment) - (zip64 ? 76 : 0);
            int start = end - BitConverter.ToInt32(bytes, end + (zip64 ? 40 : 12));
            using var sha = SHA256.Create();
            string expected = BitConverter.ToString(sha.ComputeHash(bytes, start, bytes.Length - start))
                .Replace("-", "").ToLowerInvariant();
            Assert.That(Digest(bytes), Is.EqualTo(expected));
            var changed = Archive(2, zip64, comment);
            Assert.That(changed.Length, Is.EqualTo(bytes.Length));
            Assert.That(Digest(changed), Is.Not.EqualTo(expected));
        }

        [Test]
        public void RejectsBrokenIndexesAndStaleLengths()
        {
            var bytes = Archive(1);
            int end = bytes.Length - 22;
            int start = BitConverter.ToInt32(bytes, end + 16);
            foreach (int i in new[] { start, start + 28, end, end + 4, end + 8, end + 12, end + 16, end + 20 })
            {
                var invalid = bytes.ToArray();
                invalid[i] ^= 0x40;
                Assert.Throws<InvalidDataException>(() => Digest(invalid));
            }
            var large = Archive(1, true);
            foreach (int i in new[] { 98, 94, 82, 74, 58, 50, 42, 34, 26 })
            {
                var invalid = large.ToArray();
                invalid[invalid.Length - i] ^= 0x10;
                Assert.Throws<InvalidDataException>(() => Digest(invalid));
            }
            using var stream = new MemoryStream(bytes);
            Assert.Throws<InvalidDataException>(() => PlaysetInventory.DirectoryDigest(stream, stream.Length + 1));
            Assert.Throws<InvalidDataException>(() => Digest(Array.Empty<byte>()));
        }

        [Test]
        public void CacheReusesOnlyUnchangedRegisteredFilesAndDoesNotCacheErrors()
        {
            var cache = new PlaysetInventory.PackageCache();
            var bytes = Archive(1);
            var time = new DateTime(2026, 1, 2);
            int reads = 0;
            Stream Open() { reads++; return new MemoryStream(bytes, false); }
            string Get(string path) => cache.GetDigest(path, bytes.Length, time, Open);
            string initial = Get("local");
            Assert.That(Get("local"), Is.EqualTo(initial));
            Assert.That(reads, Is.EqualTo(1));
            bytes = Archive(2);
            time = time.AddSeconds(1);
            Assert.That(Get("local"), Is.Not.EqualTo(initial));
            Assert.That(reads, Is.EqualTo(2));
            bytes = Archive(1);
            Assert.That(Get("new"), Is.EqualTo(initial));
            Assert.That(reads, Is.EqualTo(3));
            bytes = Archive(2, true);
            Assert.That(Get("new"), Is.Not.EqualTo(initial));
            Assert.That(reads, Is.EqualTo(4));
            time = time.AddSeconds(1);
            bytes[bytes.Length - 22] = 0;
            Assert.Throws<InvalidDataException>(() => Get("new"));
            bytes = Archive(2, true);
            Assert.That(Get("new"), Is.EqualTo(Digest(bytes)));
            Assert.That(reads, Is.EqualTo(6));
            time = default;
            Get("new");
            Get("new");
            Assert.That(reads, Is.EqualTo(8));
        }

        [Test]
        public void RegisteredCokIndexesMatchThePinnedPlayset()
        {
            string root = Environment.GetEnvironmentVariable("CS2M_TEST_PDX_MODS");
            string fixture = Environment.GetEnvironmentVariable("CS2M_TEST_PACKAGE_FIXTURE");
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(fixture))
                Assert.Ignore("Set CS2M_TEST_PDX_MODS and CS2M_TEST_PACKAGE_FIXTURE for the local playset check.");
            int count = 0;
            long total = 0, directoryBytes = 0;
            foreach (var line in File.ReadLines(fixture).Skip(1))
            {
                var row = line.Split(',');
                Assert.That(row, Has.Length.EqualTo(5));
                if (!row[1].EndsWith(".cok", StringComparison.OrdinalIgnoreCase)) continue;
                Assert.That(row[0], Does.Match("^[0-9]+_[0-9]+$"));
                Assert.That(Path.GetFileName(row[1]), Is.EqualTo(row[1]));
                using var file = File.OpenRead(Path.Combine(root, row[0], row[1]));
                Assert.That(PlaysetInventory.DirectoryDigest(file, file.Length), Is.EqualTo(row[4]), row[1]);
                count++;
                total += file.Length;
                directoryBytes += long.Parse(row[3], CultureInfo.InvariantCulture);
            }
            Assert.That(count, Is.EqualTo(24));
            TestContext.Out.WriteLine($"COK archives {count}, file bytes {total}, directory and footer bytes {directoryBytes}");
        }
    }
}
