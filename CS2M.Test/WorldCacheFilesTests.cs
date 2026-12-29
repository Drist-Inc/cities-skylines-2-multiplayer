using System;
using System.IO;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldCacheFilesTests
    {
        private string _directory;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "cs2m-cache-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_directory, true);

        [Test]
        public void CityAndPlayerKeysAreStableAndIndependent()
        {
            var session = Guid.NewGuid();
            var city = WorldCacheFiles.CityKey(session);
            var other = WorldCacheFiles.CityKey(Guid.NewGuid());
            Assert.That(city, Has.Length.EqualTo(WorldDownload.HashSize));
            Assert.That(WorldCacheFiles.CityKey(session), Is.EqualTo(city));
            Assert.That(other, Is.Not.EqualTo(city));

            var player = WorldCacheFiles.HostKey(city, "player");
            Assert.That(player, Has.Length.EqualTo(WorldDownload.HashSize));
            Assert.That(WorldCacheFiles.HostKey(WorldCacheFiles.CityKey(session), "player"), Is.EqualTo(player));
            Assert.That(WorldCacheFiles.HostKey(other, "player"), Is.Not.EqualTo(player));
            Assert.That(WorldCacheFiles.HostKey(city, "guest"), Is.Not.EqualTo(player));

            var key = WorldCacheFiles.HostKey(city, "../other/guest");
            string path = WorldCacheFiles.PathFor(_directory, key, true);
            Assert.That(Path.GetDirectoryName(path), Is.EqualTo(Path.Combine(_directory, "world-cache-v2", "host")));
            Assert.That(Path.GetFileName(path), Does.Match("^[0-9A-F]{64}[.]bin$"));
        }

        [Test]
        public void InvalidIdentitiesDoNotProduceSharedKeysOrPaths()
        {
            Assert.That(WorldCacheFiles.CityKey(Guid.Empty), Is.Null);
            foreach (var key in new[] { null, new byte[WorldDownload.HashSize - 1], new byte[WorldDownload.HashSize + 1] })
            {
                Assert.That(WorldCacheFiles.HostKey(key, "player"), Is.Null);
                Assert.Throws<ArgumentException>(() => WorldCacheFiles.PathFor(_directory, key, false));
            }
        }

        private string Write(byte[] key, bool host, int order)
        {
            string path = WorldCacheFiles.PathFor(_directory, key, host);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, new byte[4]);
            File.SetLastWriteTimeUtc(path, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(order));
            return path;
        }

        [TestCase(true, 8, 64)]
        [TestCase(false, 1024, 2)]
        public void TrimEvictsOldestUntilWithinBothLimitsAndProtectsCurrentFile(bool host, int budget, int limit)
        {
            var city = WorldCacheFiles.CityKey(Guid.NewGuid());
            byte[] Key(string player) => host
                ? WorldCacheFiles.HostKey(city, player)
                : WorldCacheFiles.CityKey(Guid.NewGuid());

            var keep = Write(Key("current"), host, 0);
            var first = Write(Key("first"), host, 1);
            var second = Write(Key("second"), host, 2);
            var latest = Write(Key("latest"), host, 3);
            var oppositeRole = Write(city, !host, 0);
            string unrelated = Path.Combine(Path.GetDirectoryName(keep), new string('z', 64) + ".bin");
            string legacy = Path.Combine(_directory, WorldDownloadCache.FileName);
            foreach (string path in new[] { unrelated, legacy, keep + ".tmp" })
                File.WriteAllBytes(path, new byte[2048]);

            WorldCacheFiles.Trim(keep, budget, limit);

            Assert.That(File.Exists(first), Is.False);
            Assert.That(File.Exists(second), Is.False);
            foreach (string path in new[] { keep, latest, oppositeRole, unrelated, legacy, keep + ".tmp" })
                Assert.That(File.Exists(path), Is.True, path);
        }
    }
}
