using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CS2M.Networking;
using CS2M.Settings;
using NUnit.Framework;

namespace CS2M.Test
{
    public class SavedServersTests
    {
        private string _profile;
        private string ServerFile => Path.Combine(_profile, "ModsData", "CS2M", "servers.dat");
        private SavedServers Store => new SavedServers(_profile);

        [SetUp]
        public void SetUp()
        {
            _profile = Path.Combine(Path.GetTempPath(), "cs2m-servers-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_profile);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_profile, true);

        private static SavedServer Entry(int port, string user = "Игрок", string password = "") =>
            new SavedServer(new ConnectionConfig("127.0.0.1", port, password), user);

        [Test]
        public void EmptyProfileDoesNotCreateFiles()
        {
            Assert.That(Store.Labels(), Is.Empty);
            Assert.That(Directory.GetFileSystemEntries(_profile), Is.Empty);
        }

        [TestCase("127.1", 4230, "Player")]
        [TestCase("127.0.0.1", 0, "Player")]
        [TestCase("127.0.0.1", 65536, "Player")]
        [TestCase("127.0.0.1", 4230, " ")]
        [TestCase("127.0.0.1", 4230, "Player\tName")]
        public void RejectsInvalidEntries(string address, int port, string user)
        {
            Assert.Throws<ArgumentException>(() => new SavedServer(new ConnectionConfig(address, port, ""), user));
        }

        [Test, Platform("Win")]
        public void RestartPreservesSeparateLoginsAndDoesNotExposePasswords()
        {
            const string fake = "  fake-test-secret  ";
            var first = Entry(4230, "Мэр", fake);
            var second = Entry(4231);
            Store.Save(first);
            var labels = Store.Save(second);
            Assert.That(labels, Is.EqualTo(new[] { "127.0.0.1:4231\tИгрок", "127.0.0.1:4230\tМэр" }));
            Assert.That(Store.Labels(), Is.EqualTo(labels));
            Assert.That(Directory.GetFiles(_profile, "*", SearchOption.AllDirectories), Is.EqualTo(new[] { ServerFile }));
            Assert.That(Encoding.UTF8.GetString(File.ReadAllBytes(ServerFile)), Does.Not.Contain(fake.Trim()));
            Assert.That(Store.Find(first.Label).Connection.Password, Is.EqualTo(fake));
            Assert.That(Store.Find(second.Label).Connection.Password, Is.Empty);
            Assert.That(new SavedServers(Path.Combine(_profile, "Other")).Labels(), Is.Empty);

            var replacement = Entry(4230, "Другой", "new-fake");
            Assert.That(Store.Save(replacement), Is.EqualTo(new[] { replacement.Label, second.Label }));
            Assert.That(Store.Find(first.Label), Is.Null);
            Assert.That(Store.Find(replacement.Label).Connection.Password, Is.EqualTo("new-fake"));
            Store.Forget(replacement.Label);
            Assert.That(Store.Labels(), Is.EqualTo(new[] { second.Label }));
        }

        [Test, Platform("Win")]
        public void CapacityAllowsChangingAnExistingPassword()
        {
            for (int i = 0; i < SavedServers.Limit; i++) Store.Save(Entry(4230 + i));
            Assert.Throws<InvalidOperationException>(() => Store.Save(Entry(6000)));
            var changed = Entry(4230, password: "fake-update");
            Assert.That(Store.Save(changed), Has.Count.EqualTo(SavedServers.Limit));
            Assert.That(Store.Find(changed.Label).Connection.Password, Is.EqualTo("fake-update"));
        }

        [Test]
        public void InvalidOrOversizedStoreIsNeverOverwritten()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ServerFile));
            byte[] damaged = { 1, 2, 3 };
            File.WriteAllBytes(ServerFile, damaged);
            Assert.Throws<CryptographicException>(() => Store.Save(Entry(4230)));
            Assert.That(File.ReadAllBytes(ServerFile), Is.EqualTo(damaged));
            byte[] oversized = new byte[65537];
            File.WriteAllBytes(ServerFile, oversized);
            Assert.Throws<InvalidDataException>(() => Store.Save(Entry(4230)));
            Assert.That(File.ReadAllBytes(ServerFile), Is.EqualTo(oversized));
        }
    }
}
