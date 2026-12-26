using System;
using System.IO;
using System.Linq;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class HostCheckpointStoreTests
    {
        private string _directory;
        private HostCheckpointStore _store;

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), "cs2m-host-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _store = new HostCheckpointStore(_directory, "gameA/DLC1");
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_directory, true);

        [Test]
        public void RoundTripRequiresExactCompatibilityAndDoesNotInterpretPaths()
        {
            var blocks = new[] { new byte[WorldDownload.BlockSize], new byte[] { 1, 2, 3 } };
            blocks[0][47] = 123;
            _store.Save(blocks, WorldDownload.BlockSize + 3, 92);
            string label = _store.List().Single();
            Assert.That(label, Does.Contain("#92"));
            var restarted = new HostCheckpointStore(_directory, "gameA/DLC1");
            using var restored = restarted.Read(label);
            Assert.That(restored.GetSlices(), Is.EqualTo(blocks));
            Assert.That(restored.Length, Is.EqualTo(WorldDownload.BlockSize + 3));
            var other = new HostCheckpointStore(_directory, "gameB/DLC1");
            Assert.That(other.List(), Is.Empty);
            Assert.Throws<InvalidDataException>(() => other.Read(label));
            Assert.Throws<InvalidDataException>(() => restarted.Read(Directory.GetFiles(_directory).Single()));
            Assert.Throws<InvalidDataException>(() => restarted.Read("../saves/current"));
        }

        [Test]
        public void RotationRetainsThreeGoodCopiesAcrossFailedWrites()
        {
            string manual = Path.Combine(_directory, "city.cs2mhost");
            File.WriteAllText(manual, "manual save");
            string partial = Path.Combine(_directory, "other.cs2mhost.tmp");
            File.WriteAllText(partial, "manual copy");
            for (byte i = 0; i < 5; i++)
                _store.Save(new[] { new byte[] { i } }, 1, i);
            var labels = _store.List();
            Assert.That(labels, Has.Count.EqualTo(3));
            Assert.That(labels[0], Does.Contain("#4"));
            Assert.That(labels[2], Does.Contain("#2"));
            Assert.Throws<InvalidDataException>(() => _store.Save(new[] { new byte[1] }, 2, 5));
            Assert.Throws<InvalidDataException>(() => _store.Save(new[] { new byte[1] }, HostCheckpointStore.MaxBytes + 1, 6));
            Assert.That(_store.List(), Is.EqualTo(labels));
            Assert.That(File.ReadAllText(manual), Is.EqualTo("manual save"));
            Assert.That(File.ReadAllText(partial), Is.EqualTo("manual copy"));
            Assert.That(Directory.GetFiles(_directory), Has.Length.EqualTo(5));
        }

        [Test]
        public void CorruptOrTornSnapshotsNeverReachTheGame()
        {
            _store.Save(new[] { new byte[] { 1, 2, 3 } }, 3, 45);
            var label = _store.List().Single();
            string path = Directory.GetFiles(_directory).Single();
            byte[] original = File.ReadAllBytes(path);
            foreach (int i in new[] { 0, 5, 26, 40, original.Length - 33, original.Length - 1 })
            {
                var damaged = (byte[])original.Clone();
                damaged[i] ^= 0x80;
                File.WriteAllBytes(path, damaged);
                Assert.Throws<InvalidDataException>(() => _store.Read(label));
            }
            File.WriteAllBytes(path, original.Take(original.Length - 1).ToArray());
            Assert.That(_store.List(), Is.Empty);
            Assert.Throws<InvalidDataException>(() => _store.Read(label));
            File.WriteAllBytes(path + ".tmp", original);
            Assert.That(_store.List(), Is.Empty);
        }
    }
}
