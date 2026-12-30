using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CS2M.Helpers;
using NUnit.Framework;
#if NETFRAMEWORK
using System.Reflection.Emit;
#else
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
#endif

namespace CS2M.Test
{
    public class UpdateInstallerTests
    {
        private readonly Dictionary<string, byte[]> _release = new();
        private byte[] _old;
        private string _version, _testRoot, _profile, _mod, _workspace, _zip, _save;

        [OneTimeSetUp]
        public void BuildFixture()
        {
            // Metadata-only fixtures keep these tests independent of the installed
            // game, an old release and the build order of the updater project.
            _old = ManagedFile("CS2M", new Version(0, 1, 0, 0));
            var version = typeof(UpdatePackage).Assembly.GetName().Version;
            _release["CS2M.Updater.exe"] = ManagedFile("CS2M.Updater", version);
            _version = version.ToString(3);
            string directory = Path.GetDirectoryName(typeof(UpdatePackage).Assembly.Location);
            foreach (string file in new[] { "CS2M.dll", "CS2M.API.dll", "CS2M.BaseGame.dll" })
                _release[file] = File.ReadAllBytes(Path.Combine(directory, file));
            foreach (string file in new[] { "CS2M.mjs", "CS2M.css", "lang/en-US.json", "lang/ru-RU.json",
                         "lang/de-DE.json", "lang/pl-PL.json", "LICENSE", "CS2M.mjs.LICENSE.txt" })
                _release[file] = Encoding.UTF8.GetBytes("{}");
        }

        private static byte[] ManagedFile(string name, Version version)
        {
#if NETFRAMEWORK
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
            string filename = name + ".dll";
            try
            {
                var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName(name) { Version = version },
                    AssemblyBuilderAccess.Save, directory);
                assembly.DefineDynamicModule(name, filename);
                assembly.Save(filename);
                return File.ReadAllBytes(Path.Combine(directory, filename));
            }
            finally
            {
                File.Delete(Path.Combine(directory, filename));
                Directory.Delete(directory);
            }
#else
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString(name), version, default, default, 0, AssemblyHashAlgorithm.Sha1);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"),
                default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var bytes = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(bytes);
            return bytes.ToArray();
#endif
        }

        [SetUp]
        public void SetUp()
        {
            _testRoot = Path.Combine(Path.GetTempPath(), "cs2m-update-" + Guid.NewGuid().ToString("N"));
            _profile = Path.Combine(_testRoot, "Cities Skylines II");
            _mod = Directory.CreateDirectory(Path.Combine(_profile, "Mods", "CS2M")).FullName;
            File.WriteAllBytes(Path.Combine(_mod, "CS2M.dll"), _old);
            File.WriteAllText(Path.Combine(_mod, "local.txt"), "keep");
            File.WriteAllBytes(Path.Combine(_mod, "CS2M.Updater.exe"), _release["CS2M.Updater.exe"]);
            _save = Path.Combine(Directory.CreateDirectory(Path.Combine(_profile, "Saves")).FullName, "city.cok");
            File.WriteAllText(_save, "city");
            _workspace = UpdatePackage.CreateWorkspace(_profile);
            _zip = Path.Combine(_workspace, "update.zip");
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                Assert.That(File.ReadAllText(_save), Is.EqualTo("city"));
                Assert.That(Directory.GetDirectories(_workspace, "stage-*"), Is.Empty);
            }
            finally
            {
                Directory.Delete(_testRoot, true);
            }
        }

        private string MakeZip(string omit = null, Action<ZipArchive> additional = null, bool windows = false)
        {
            using (var file = File.Create(_zip))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                if (!windows)
                {
                    archive.CreateEntry("CS2M/");
                    archive.CreateEntry("CS2M/lang/");
                }
                foreach (var item in _release)
                {
                    if (item.Key == omit) continue;
                    string path = "CS2M/" + item.Key;
                    var entry = archive.CreateEntry(windows ? path.Replace('/', '\\') : path, CompressionLevel.NoCompression);
                    using var output = entry.Open();
                    output.Write(item.Value, 0, item.Value.Length);
                }
                additional?.Invoke(archive);
            }
            using var sha = SHA256.Create();
            using var source = File.OpenRead(_zip);
            return BitConverter.ToString(sha.ComputeHash(source)).Replace("-", "").ToLowerInvariant();
        }

        private void AssertOriginal(string directory)
        {
            Assert.That(File.ReadAllBytes(Path.Combine(directory, "CS2M.dll")), Is.EqualTo(_old));
            Assert.That(File.ReadAllText(Path.Combine(directory, "local.txt")), Is.EqualTo("keep"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void VerifyThenSwapKeepsBackupAndZipOutsideTheEntireProfile(bool windows)
        {
            string hash = MakeZip(windows: windows);
            UpdatePackage.Validate(_zip, _version, hash);
            AssertOriginal(_mod);
            UpdatePackage.Install(_workspace, _version, hash.ToUpperInvariant());
            AssertOriginal(Path.Combine(_workspace, "backup"));
            Assert.That(Directory.GetFiles(_profile, "CS2M.dll", SearchOption.AllDirectories),
                Is.EqualTo(new[] { Path.Combine(_mod, "CS2M.dll") }));
            Assert.That(Directory.GetFiles(_profile, "update.zip", SearchOption.AllDirectories), Is.Empty);
            Assert.That(Directory.GetDirectories(Path.Combine(_profile, "Mods")), Has.Length.EqualTo(1));
            Assert.That(AssemblyName.GetAssemblyName(Path.Combine(_mod, "CS2M.dll")).Version.ToString(3), Is.EqualTo(_version));
            Assert.That(File.Exists(Path.Combine(_mod, "lang", "ru-RU.json")), Is.True);
            Assert.Throws<IOException>(() => UpdatePackage.Install(_workspace, _version, hash));
        }

        [Test]
        public void SiblingProfilesHaveSeparateStagingAndRollbackDirectories()
        {
            string other = Path.Combine(_testRoot, "Cities Skylines II Client");
            string otherMod = Directory.CreateDirectory(Path.Combine(other, "Mods", "CS2M")).FullName;
            File.Copy(Path.Combine(_mod, "CS2M.dll"), Path.Combine(otherMod, "CS2M.dll"));
            File.Copy(Path.Combine(_mod, "CS2M.Updater.exe"), Path.Combine(otherMod, "CS2M.Updater.exe"));
            string workspace = UpdatePackage.CreateWorkspace(other);
            Assert.That(Path.GetDirectoryName(workspace), Is.Not.EqualTo(Path.GetDirectoryName(_workspace)));
            Assert.That(UpdatePackage.CheckWorkspace(workspace), Is.EqualTo(otherMod));
            Assert.That(UpdatePackage.CheckWorkspace(_workspace), Is.EqualTo(_mod));
            var old = Directory.CreateDirectory(Path.Combine(_profile, "ModsData", "CS2M", "Updates",
                Guid.NewGuid().ToString("N")));
            Assert.Throws<IOException>(() => UpdatePackage.CheckWorkspace(old.FullName));
        }

        [Test]
        public void FailedActivationRestoresOldFolder()
        {
            string hash = MakeZip();
            int calls = 0;
            Assert.Throws<IOException>(() => UpdatePackage.Install(_workspace, _version, hash, (source, destination) =>
            {
                if (++calls == 2) throw new IOException("Simulated lock on new folder");
                Directory.Move(source, destination);
            }));
            Assert.That(calls, Is.EqualTo(2));
            AssertOriginal(_mod);
            Assert.That(Directory.Exists(Path.Combine(_workspace, "backup")), Is.False);
        }

        [Test]
        public void ChangedAfterPreflightIsRejectedBeforeMove()
        {
            string hash = MakeZip();
            UpdatePackage.Validate(_zip, _version, hash);
            File.AppendAllText(_zip, "changed");
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Install(_workspace, _version, hash));
            AssertOriginal(_mod);
        }

        [Test]
        public void AlreadyInstalledAndWrongTargetVersionAreRejected()
        {
            string hash = MakeZip();
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Install(_workspace, "9.0.0", hash));
            AssertOriginal(_mod);
            File.WriteAllBytes(Path.Combine(_mod, "CS2M.dll"), _release["CS2M.dll"]);
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Install(_workspace, _version, hash));
        }

        [TestCase("CS2M.dll")]
        [TestCase("CS2M.API.dll")]
        [TestCase("CS2M.BaseGame.dll")]
        [TestCase("CS2M.Updater.exe")]
        public void MixedReleaseIsRejectedBeforeInstall(string file)
        {
            var stale = ManagedFile(Path.GetFileNameWithoutExtension(file), new Version(0, 1, 0, 0));
            string hash = MakeZip(file, archive =>
            {
                using var output = archive.CreateEntry("CS2M/" + file).Open();
                output.Write(stale, 0, stale.Length);
            });
            var error = Assert.Throws<InvalidDataException>(() => UpdatePackage.Validate(_zip, _version, hash));
            Assert.That(error.Message, Does.Contain(file));
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Install(_workspace, _version, hash));
            AssertOriginal(_mod);
        }

        [TestCase("CS2M.Updater.exe")]
        [TestCase("CS2M.mjs")]
        [TestCase("lang/ru-RU.json")]
        public void MissingComponentIsRejected(string missing)
        {
            string hash = MakeZip(missing);
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Validate(_zip, _version, hash));
            AssertOriginal(_mod);
        }

        [TestCase("../Saves/city.cok")]
        [TestCase("CS2M/../../Saves/city.cok")]
        [TestCase("CS2M/extra.dll")]
        [TestCase("CS2M/C:/CS2M.dll")]
        [TestCase("CS2M/CS2M.dll:stream")]
        [TestCase("CS2M\\CS2M.dll")]
        [TestCase("CS2M/cs2m.dll")]
        public void UnknownOrDuplicatePathsAreNeverExtracted(string name)
        {
            string hash = MakeZip(additional: archive => archive.CreateEntry(name).Open().Dispose());
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Install(_workspace, _version, hash));
            AssertOriginal(_mod);
        }

        [Test]
        public void RejectsSymlinkAndOversizeMembers()
        {
            string hash = MakeZip(additional: archive =>
            {
                var entry = archive.CreateEntry("CS2M/README.md");
                entry.ExternalAttributes = unchecked((int)0xA1FF0000);
                using var output = entry.Open();
                output.WriteByte(1);
            });
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Validate(_zip, _version, hash));
            hash = MakeZip(additional: archive =>
            {
                using var output = archive.CreateEntry("CS2M/README.md").Open();
                byte[] data = new byte[65536];
                for (int i = 0; i <= UpdatePackage.MaxZipBytes / data.Length; i++)
                    output.Write(data, 0, data.Length);
            });
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Validate(_zip, _version, hash));
            AssertOriginal(_mod);
        }

        [Test]
        public void RefusesInvalidLocationOrArguments()
        {
            string hash = MakeZip();
            Assert.Throws<IOException>(() => UpdatePackage.Install(_mod, _version, hash));
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Validate(_zip, "v1.2.3", hash));
            Assert.Throws<InvalidDataException>(() => UpdatePackage.Validate(_zip, _version, new string('x', 64)));
            AssertOriginal(_mod);
        }
    }
}
