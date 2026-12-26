using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using CS2M.Helpers;
using NUnit.Framework;

namespace CS2M.Test
{
    public class LogArchiveTests
    {
        private string _profile;
        private string _zip;

        [SetUp]
        public void CreateProfile()
        {
            _profile = Path.Combine(Path.GetTempPath(), "CS2M-logs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_profile, "Logs"));
            _zip = Path.Combine(_profile, "report.zip");
        }

        [TearDown]
        public void RemoveProfile() => Directory.Delete(_profile, recursive: true);

        [Test]
        public void IncludesOnlyKnownLogsWhileTheGameHasAWriterOpen()
        {
            string[] logs = { "Logs/CS2M.log", "Logs/CS2M-prev.log", "Player.log", "Player-prev.log" };
            foreach (string name in logs) File.WriteAllText(Path.Combine(_profile, name), name);
            File.WriteAllText(Path.Combine(_profile, "Settings.coc"), "private");
            File.WriteAllText(Path.Combine(_profile, "Logs/Other.log"), "private");
            File.WriteAllText(Path.Combine(_profile, "Logs/CS2M.log.bak"), "private");
            Directory.CreateDirectory(Path.Combine(_profile, "Saves"));
            File.WriteAllText(Path.Combine(_profile, "Saves/Player.log"), "private");

            using var writer = new FileStream(Path.Combine(_profile, logs[0]), FileMode.Append, FileAccess.Write,
                FileShare.Read);
            LogArchive.Save(_profile, _zip);
            using var archive = new ZipArchive(File.OpenRead(_zip), ZipArchiveMode.Read);
            Assert.That(archive.Entries.Select(e => e.FullName), Is.EquivalentTo(logs));
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                Assert.That(reader.ReadToEnd(), Is.EqualTo(entry.FullName));
            }
        }

        [Test]
        public void PreservesExactlyTheLastEightMiBAndReplacesTheOldArchive()
        {
            const int limit = 8 * 1024 * 1024;
            using (var stream = File.Create(Path.Combine(_profile, "Player.log")))
            {
                stream.Position = 98;
                stream.WriteByte(11);
                stream.WriteByte(22);
                stream.Position = 99 + limit - 1;
                stream.WriteByte(33);
            }
            File.WriteAllText(_zip, "previous report");
            LogArchive.Save(_profile, _zip);
            using var archive = new ZipArchive(File.OpenRead(_zip), ZipArchiveMode.Read);
            var entry = archive.Entries.Single();
            Assert.That(entry.FullName, Is.EqualTo("Player.log"));
            Assert.That(entry.Length, Is.EqualTo(limit));
            using var log = entry.Open();
            Assert.That(log.ReadByte(), Is.EqualTo(22));
            var buffer = new byte[65536];
            int last = -1;
            int read;
            while ((read = log.Read(buffer, 0, buffer.Length)) != 0) last = buffer[read - 1];
            Assert.That(last, Is.EqualTo(33));
        }

        [Test]
        public void MissingLogsLeaveExistingReportAndNoStagingFile()
        {
            File.WriteAllText(_zip, "keep me");
            Assert.Throws<FileNotFoundException>(() => LogArchive.Save(_profile, _zip));
            Assert.That(File.ReadAllText(_zip), Is.EqualTo("keep me"));
            Assert.That(Directory.GetFiles(_profile), Is.EqualTo(new[] { _zip }));
        }

        [Test]
        public void RefusesToOverwriteASourceAfterOtherLogsHaveBeenCopied()
        {
            File.WriteAllText(Path.Combine(_profile, "Logs/CS2M.log"), "mod");
            string source = Path.Combine(_profile, "Player.log");
            File.WriteAllText(source, "game");
            Assert.Throws<IOException>(() => LogArchive.Save(_profile, source));
            Assert.That(File.ReadAllText(source), Is.EqualTo("game"));
            Assert.That(Directory.GetFiles(_profile), Is.EqualTo(new[] { source }));
        }
    }
}
