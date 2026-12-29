using System;
using System.IO;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldSnapshotStoreTests
    {
        private readonly byte[] _city = new byte[WorldDownload.HashSize];
        private string _directory;
        private string PathForCity => WorldCacheFiles.PathFor(_directory, _city, true);

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "cs2m-bases-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_directory, true);

        // A single uncompressed Zstd block spanning four transfer blocks and a short tail.
        private static WorldSnapshot Snapshot(byte change)
        {
            const int size = WorldDownload.BlockSize;
            const int raw = 4 * size;
            var blocks = new[] { new byte[size], new byte[size], new byte[size], new byte[size], new byte[24] };
            using (var writer = new BinaryWriter(new MemoryStream(blocks[0])))
            {
                writer.Write(0);
                writer.Write(raw);
                writer.Write(raw + 12);
                writer.Write(0xfd2fb528u);
                writer.Write((byte)0xa0);
                writer.Write(raw);
                writer.Write((byte)1);
                writer.Write((ushort)(raw >> 5));
            }
            blocks[2][34] = change;
            return WorldSnapshot.Capture(blocks, raw + 24, WorldDownload.BuildManifest(blocks, raw + 24));
        }

        [Test]
        public void RestartRestoresAnOldBaseAndCanOfferChanges()
        {
            var source = Snapshot(1);
            new WorldSnapshotStore(_directory).Save(_city, source);
            var old = DateTime.UtcNow.AddYears(-2);
            File.SetLastWriteTimeUtc(PathForCity, old);

            var restored = new WorldSnapshotStore(_directory).Load(_city);
            Assert.That(restored, Is.Not.Null);
            Assert.That(restored.Id, Is.EqualTo(source.Id));
            Assert.That(restored.Bytes, Is.EqualTo(source.Bytes));
            Assert.That(File.GetLastWriteTimeUtc(PathForCity), Is.GreaterThan(old.AddYears(1)));
            Assert.That(WorldDelta.Plan(restored, source), Is.Null);
            Assert.That(WorldDelta.Plan(restored, Snapshot(2)), Is.Not.Null);
        }

        [Test]
        public void ReplacementOnlyChangesTheSelectedCity()
        {
            var store = new WorldSnapshotStore(_directory);
            var other = (byte[])_city.Clone();
            other[31] = 4;
            var first = Snapshot(1);
            var second = Snapshot(2);
            store.Save(_city, first);
            Assert.That(store.Load(other), Is.Null);
            store.Save(other, first);
            File.WriteAllBytes(PathForCity + ".tmp", new byte[100]);
            store.Save(_city, second);
            Assert.That(store.Load(_city).Id, Is.EqualTo(second.Id));
            Assert.That(store.Load(other).Id, Is.EqualTo(first.Id));
            Assert.That(File.Exists(PathForCity + ".tmp"), Is.False);
        }

        [Test]
        public void FailedWritePreservesLastGoodBase()
        {
            var store = new WorldSnapshotStore(_directory);
            var first = Snapshot(1);
            store.Save(_city, first);
            Directory.CreateDirectory(PathForCity + ".tmp");
            store.Save(_city, Snapshot(2));
            Assert.That(store.Load(_city).Id, Is.EqualTo(first.Id));
        }

        [TestCase("magic")]
        [TestCase("key")]
        [TestCase("id")]
        [TestCase("payload")]
        [TestCase("truncated")]
        [TestCase("oversized")]
        public void InvalidDiskBaseIsACacheMiss(string mode)
        {
            var store = new WorldSnapshotStore(_directory);
            store.Save(_city, Snapshot(1));
            using (var file = File.Open(PathForCity, FileMode.Open, FileAccess.ReadWrite))
            {
                switch (mode)
                {
                    case "magic": file.WriteByte(0); break;
                    case "key": file.Position = 4; file.WriteByte(1); break;
                    case "id":
                        file.Position = 4 + WorldDownload.HashSize;
                        int value = file.ReadByte();
                        file.Position--;
                        file.WriteByte((byte)(value ^ 1));
                        break;
                    case "payload": file.Position = file.Length - 1; file.WriteByte(1); break;
                    case "truncated": file.SetLength(2); break;
                    case "oversized": file.SetLength(WorldSnapshot.Limit + 1024); break;
                }
            }
            Assert.That(store.Load(_city), Is.Null);
        }

        [Test]
        public void MissingKeysAndInaccessibleStorageDoNotBlockTransfer()
        {
            string path = Path.Combine(_directory, "not-a-directory");
            File.WriteAllBytes(path, new byte[1]);
            var store = new WorldSnapshotStore(path);
            var snapshot = Snapshot(1);
            store.Save(_city, snapshot);
            Assert.That(store.Load(_city), Is.Null);
            var valid = new WorldSnapshotStore(_directory);
            valid.Save(null, snapshot);
            valid.Save(new byte[3], snapshot);
            valid.Save(_city, null);
            Assert.That(valid.Load(null), Is.Null);
            Assert.That(valid.Load(new byte[3]), Is.Null);
            Assert.That(valid.Load(_city), Is.Null);
            Assert.That(Directory.GetDirectories(_directory), Is.Empty);
        }
    }
}
