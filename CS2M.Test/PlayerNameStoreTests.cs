using System;
using System.IO;
using System.Text;
using CS2M.Settings;
using NUnit.Framework;

namespace CS2M.Test
{
    public class PlayerNameStoreTests
    {
        private string _profile;
        private string NameFile => Path.Combine(_profile, "ModsData", "CS2M", "player-name.txt");

        [SetUp]
        public void SetUp()
        {
            _profile = Path.Combine(Path.GetTempPath(), "cs2m-name-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_profile);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_profile, true);

        [Test]
        public void FirstLoadDoesNotWriteToTheProfile()
        {
            Assert.That(new PlayerNameStore(_profile).Load(), Is.EqualTo("Player"));
            Assert.That(Directory.GetFileSystemEntries(_profile), Is.Empty);
        }

        [Test]
        public void LocalWindowsKeepSeparateNamesAcrossRestarts()
        {
            string host = Path.Combine(_profile, "Server");
            string client = Path.Combine(_profile, "Client");
            new PlayerNameStore(host).Save("Мэр");
            Assert.That(new PlayerNameStore(client).Load(), Is.EqualTo("Player"));
            new PlayerNameStore(client).Save("Архитектор");

            Assert.That(new PlayerNameStore(host).Load(), Is.EqualTo("Мэр"));
            Assert.That(new PlayerNameStore(client).Load(), Is.EqualTo("Архитектор"));
        }

        [Test]
        public void UpdatingNamePersistsOnlyTrimmedUtf8Text()
        {
            new PlayerNameStore(_profile).Save("Прежнее имя");
            var store = new PlayerNameStore(_profile);
            Assert.That(store.Load(), Is.EqualTo("Прежнее имя"));
            Assert.That(store.Save("  Пётр Первый  "), Is.EqualTo("Пётр Первый"));

            Assert.That(new PlayerNameStore(_profile).Load(), Is.EqualTo("Пётр Первый"));
            Assert.That(Directory.GetFiles(_profile, "*", SearchOption.AllDirectories), Is.EqualTo(new[] { NameFile }));
            Assert.That(File.ReadAllBytes(NameFile), Is.EqualTo(Encoding.UTF8.GetBytes("Пётр Первый")));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" \t ")]
        [TestCase("Мэр\rpassword=secret")]
        [TestCase("Мэр\npassword=secret")]
        [TestCase("Мэр\0password=secret")]
        public void EmptyOrCompoundInputResetsNameWithoutPersistingCredentials(string input)
        {
            var store = new PlayerNameStore(_profile);
            store.Save("Мэр");
            Assert.That(store.Save(input), Is.EqualTo("Player"));
            Assert.That(new PlayerNameStore(_profile).Load(), Is.EqualTo("Player"));
            Assert.That(File.ReadAllText(NameFile), Is.EqualTo("Player"));
        }
    }
}
