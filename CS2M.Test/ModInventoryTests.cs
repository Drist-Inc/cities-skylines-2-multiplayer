using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.Commands.Data.Internal;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Util;
using NUnit.Framework;

// Only the CLR entry point name is used. No game manager or installed mod is needed.
namespace I18NEverywhere
{
    internal sealed class I18NEverywhere { }
}

namespace CS2M.Test
{
    public class ModInventoryTests
    {
        private sealed class Roads { }
        private sealed class Services { }

        [TestCase("Cities: Skylines II - Bridges", "BridgesId", "Bridges")]
        [TestCase("  ", "BridgesId", "BridgesId")]
        [TestCase(null, null, "DLC #64")]
        public void DlcDifferenceRemainsVisibleWithoutLocalizedMetadata(string backend, string name, string expected) =>
            Assert.That(DlcCompat.DisplayName(backend, name, 64), Is.EqualTo(expected));

        [Test]
        public void ExistingBuildIsDistinguishedFromMissingPackagesAndEmptyClientLists()
        {
            string host = ModInventory.CodeKey("Traffic", new Version(1, 0), Guid.NewGuid());
            string client = ModInventory.CodeKey("Traffic", new Version(1, 0), Guid.NewGuid());
            var offer = new PreconditionsCheckCommand { LoadedMods = new() { client }, Mods = new() };
            foreach (bool allow in new[] { false, true })
            {
                var result = new PreconditionsUtil.Result();
                PreconditionsUtil.CheckMods(result, new(), new() { host, "City Pack" }, offer, allow);
                var error = new PreconditionsErrorCommand
                {
                    Errors = result.Errors, MissingMods = result.MissingMods,
                    DifferentBuilds = result.DifferentVersions.Intersect(result.MissingMods).ToList()
                };
                var messages = new List<string>();
                LocalPlayer.AppendModErrors(messages, error, offer.Mods);
                var expected = new List<string> { "precondition:MODS_MISMATCH", "City Pack", "" };
                if (!allow) expected.InsertRange(0, new[] { "precondition:MOD_BUILDS", "Traffic 1.0" });
                Assert.That(messages, Is.EqualTo(expected));
            }
            offer.LoadedMods.Clear();
            var empty = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(empty, new(), new() { host }, offer);
            Assert.That(empty.MissingMods, Is.EqualTo(new[] { "Traffic 1.0" }));
            Assert.That(empty.DifferentVersions, Is.Empty);
        }

        [Test]
        public void DifferentVersionsAreAHostChoiceAndOnlyChangeBuildMatching()
        {
            const string entry = "Traffic Tools 2 (Example.Tools)";
            string host = ModInventory.CodeKey(entry, new Version(1, 0), Guid.NewGuid());
            string client = ModInventory.CodeKey(entry, new Version(2, 1, 3, 5), Guid.NewGuid());
            var message = new PreconditionsCheckCommand { LoadedMods = new() { client }, Mods = new() { "schema" } };
            PreconditionsUtil.Result Check(bool allow, params string[] others)
            {
                var result = new PreconditionsUtil.Result();
                PreconditionsUtil.CheckMods(result, new() { "schema" }, new[] { host }.Concat(others).ToList(), message, allow);
                return result;
            }
            Assert.That(Check(false).Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
            Assert.That(Check(true).Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE));
            Assert.That(Check(true, client).Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
            message.LoadedMods.Add(ModInventory.CodeKey(entry, new Version(1, 1), Guid.NewGuid()));
            Assert.That(Check(true).Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
            message.LoadedMods = new() { client.Replace("Example.Tools", "Example.Other") };
            Assert.That(Check(true).Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
            message.LoadedMods = new() { client };
            message.Mods.Add(ModSupport.UnavailablePrefix + entry);
            Assert.That(Check(true).Errors, Is.EqualTo(PreconditionsUtil.Errors.SYNC_UNAVAILABLE));
            message.LoadedMods = null;
            Assert.That(Check(true).Errors.HasFlag(PreconditionsUtil.Errors.MOD_LIST_UNAVAILABLE), Is.True);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RoadSnapshotsRequireBothPeersEvenWhenDifferentModBuildsAreAllowed(bool newerHost)
        {
            var old = new List<string> { "CS2M edits v3" };
            var current = new List<string> { ModSupport.EditProtocol };
            var client = new PreconditionsCheckCommand { LoadedMods = new(), Mods = newerHost ? old : current };
            var result = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(result, newerHost ? current : old, new(), client, allowDifferentModVersions: true);
            Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
        }

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void DifferentCommandFormatsBlockEvenWithVersionToleranceAndNeverExposeHashes(bool hostWire, bool clientWire)
        {
            var host = new List<string> { "Traffic" };
            if (hostWire) host.Add("wire/v1/" + new string('A', 64));
            var client = new PreconditionsCheckCommand { LoadedMods = new(), Mods = new() { "Traffic" } };
            if (clientWire) client.Mods.Add("wire/v1/" + new string('B', 64));
            var result = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(result, host, new(), client, allowDifferentModVersions: true);
            Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
            var response = new PreconditionsErrorCommand { Errors = result.Errors, Mods = host, MissingMods = result.MissingMods };
            var messages = new List<string>();
            LocalPlayer.AppendModErrors(messages, response, client.Mods);
            Assert.That(messages, Is.EqualTo(new[] { "CS2M.UI.JoinError.COMMANDS_MISMATCH" }));
        }

        [Test]
        public void CommandFormatErrorsPreservePackageAndIntegrationDifferences()
        {
            var response = new PreconditionsErrorCommand
            {
                Errors = PreconditionsUtil.Errors.MODS_MISMATCH,
                Mods = new() { "wire/v1/" + new string('a', 64), "Anarchy" },
                MissingMods = new() { "City Pack" }
            };
            var messages = new List<string>();
            LocalPlayer.AppendModErrors(messages, response, new() { "Traffic", "wire/v1/" + new string('b', 64) });
            Assert.That(messages, Is.EqualTo(new[]
            {
                "CS2M.UI.JoinError.COMMANDS_MISMATCH", "precondition:MODS_MISMATCH", "Anarchy, City Pack", "Traffic"
            }));
        }

        [TestCase("Traffic", 32)]
        [TestCase("Traffic v1.2", 32)]
        [TestCase("Traffic 1.2", 31)]
        [TestCase("Traffic 1.2", 64)]
        [TestCase("a.cok [0 B]", 64)]
        [TestCase("a.cok [-1 B]", 64)]
        [TestCase("a.cok [1 B]", 32)]
        [TestCase("a.cok [ B]", 64)]
        [TestCase(".cok [1 B]", 64)]
        public void UnrecognizedEntriesDoNotQualifyForTheBuildException(string name, int length) =>
            Assert.That(ModInventory.BuildIdentity(name + " |" + new string('a', length)), Is.Null);

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void AFailedHookRejectsEvenIdenticalPlaysetsAndNamesTheAffectedSide(bool hostFailed, bool clientFailed)
        {
            List<string> Integrations(bool failed) =>
                new() { ModSupport.EditProtocol, failed ? ModSupport.UnavailablePrefix + "Traffic" : "Traffic/lanes.v1" };
            var host = Integrations(hostFailed);
            var client = new PreconditionsCheckCommand { LoadedMods = new() { "Traffic" }, Mods = Integrations(clientFailed) };
            var result = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(result, host, new() { "Traffic" }, client);
            Assert.That(result.MissingMods, Is.Empty);
            if (!hostFailed && !clientFailed)
            {
                Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE));
                return;
            }

            Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.SYNC_UNAVAILABLE));
            var response = new PreconditionsErrorCommand { Errors = result.Errors, Mods = host, MissingMods = result.MissingMods };
            var messages = new List<string>();
            LocalPlayer.AppendModErrors(messages, response, client.Mods);
            Assert.That(messages, Is.EqualTo(new[]
            {
                "precondition:SYNC_UNAVAILABLE", hostFailed ? "Traffic" : "", clientFailed ? "Traffic" : ""
            }));
        }

        [Test]
        public void FailedHooksKeepMissingPackagesSeparateAndDoNotEchoClientMetadata()
        {
            var host = new List<string> { "Traffic/lanes.v1" };
            var client = new PreconditionsCheckCommand
            {
                LoadedMods = new() { "Traffic" },
                Mods = new() { ModSupport.UnavailablePrefix + "bad\nname", ModSupport.UnavailablePrefix + "Paths Enhanced" }
            };
            var result = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(result, host, new() { "Traffic", "City Pack" }, client);
            Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.SYNC_UNAVAILABLE | PreconditionsUtil.Errors.MODS_MISMATCH));
            Assert.That(result.MissingMods, Is.EqualTo(new[] { "City Pack" }));
            var response = new PreconditionsErrorCommand { Errors = result.Errors, Mods = host, MissingMods = result.MissingMods };
            var messages = new List<string>();
            LocalPlayer.AppendModErrors(messages, response, client.Mods);
            Assert.That(messages, Is.EqualTo(new[]
            {
                "precondition:SYNC_UNAVAILABLE", "", "Paths Enhanced",
                "precondition:MODS_MISMATCH", "City Pack", ""
            }));
        }

        [Test]
        public void HandshakeCoversActiveCodeBuildsAndPackagesWithoutSendingPaths()
        {
            var mods = new[] { (true, typeof(Roads)), (true, typeof(Roads)), (false, typeof(Services)),
                (true, typeof(I18NEverywhere.I18NEverywhere)), (true, typeof(Mod)) };
            var inventory = ModInventory.BuildInventory(mods, new[] { "City Pack", "City Pack" });
            Assert.That(inventory, Has.Count.EqualTo(2));
            Assert.That(inventory, Does.Contain("City Pack"));
            string code = inventory.Single(s => s.Contains("Roads"));
            Assert.That(code, Does.EndWith(typeof(Roads).Module.ModuleVersionId.ToString("N")));
            var remote = new Commands.Data.Internal.PreconditionsCheckCommand
            {
                Mods = new(), LoadedMods = new() { ModInventory.DisplayName(code) + " |" + Guid.Empty.ToString("N") }
            };
            var result = new Util.PreconditionsUtil.Result();
            Util.PreconditionsUtil.CheckMods(result, new(), inventory, remote);
            Assert.That(result.Errors, Is.EqualTo(Util.PreconditionsUtil.Errors.MODS_MISMATCH));
            Assert.That(result.MissingMods, Is.EquivalentTo(new[] { "City Pack", ModInventory.DisplayName(code) }));
            Assert.That(ModInventory.DisplayName(code), Does.Not.Contain("|"));
        }

        [Test]
        public void RequiredIncludesUnknownActiveModsWithoutAnApiConnection()
        {
            var mods = new (bool, Type)[]
            {
                (true, typeof(Mod)), (true, null), (false, typeof(Services)),
                (true, typeof(I18NEverywhere.I18NEverywhere)), (true, typeof(Roads))
            };
            var required = ModInventory.BuildInventory(mods, Array.Empty<string>());
            Assert.That(ModInventory.DisplayName(required.Single()),
                Is.EqualTo($"CS2M.Test ({typeof(Roads).FullName}) {typeof(Roads).Assembly.GetName().Version}"));
            var visible = ModInventory.Visible(mods).ToArray();
            Assert.That(visible.Select(m => m.Entry), Is.EqualTo(new[] { typeof(I18NEverywhere.I18NEverywhere), typeof(Roads) }));
            Assert.That(visible.Select(m => m.ClientSide), Is.EqualTo(new[] { true, false }));
        }

        [Test]
        public void RepeatedInstancesAndLoadOrderDoNotChangeTheList()
        {
            var mods = new[] { (true, typeof(Services)), (true, typeof(Roads)), (true, typeof(Services)) };
            var required = ModInventory.BuildInventory(mods, Array.Empty<string>());
            Assert.That(required, Has.Count.EqualTo(2));
            Assert.That(required, Is.EqualTo(ModInventory.BuildInventory(mods.Reverse(), Array.Empty<string>())));
            Assert.That(required, Is.EqualTo(required.OrderBy(s => s, StringComparer.Ordinal)));
        }

        [Test]
        public void CommonEntryPointHasAShortNameWithoutLosingOtherIdentities()
        {
            Assert.That(ModInventory.Identifier("Traffic", "Traffic.Mod"), Is.EqualTo("Traffic"));
            string another = ModInventory.Identifier("Traffic", "Tools.Mod");
            Assert.That(another, Is.EqualTo("Traffic (Tools.Mod)"));
            Assert.That(another, Is.Not.EqualTo(ModInventory.Identifier("Services", "Tools.Mod")));
        }

        [Test]
        public void TypeNamesDoNotExposeGenericAssemblyVersionDetails()
        {
            string name = ModInventory.BuildInventory(new[] { (true, typeof(Tuple<Roads>)) }, Array.Empty<string>()).Single();
            Assert.That(name, Does.Contain("System.Tuple`1"));
            Assert.That(name, Does.Not.Contain("Version="));
            Assert.That(name, Does.Not.Contain("PublicKeyToken="));
        }

        [TestCase(@"C:\Users\Alice\Traffic.dll", "Traffic.Mod")]
        [TestCase("Traffic", "/home/Alice/Traffic")]
        [TestCase("Traffic", "Traffic.Mod, Version=1.2.3.4")]
        [TestCase("Traffic", "Alice\nTraffic.Mod")]
        public void UnusualMetadataIsNeverSentAsAPathOrDropped(string assembly, string entry)
        {
            var identifier = ModInventory.Identifier(assembly, entry);
            Assert.That(identifier, Does.Match(@"^Mod \[[0-9A-F]{64}\]$"));
            Assert.That(identifier, Is.EqualTo(ModInventory.Identifier(assembly, entry)));
            Assert.That(identifier, Is.Not.EqualTo(ModInventory.Identifier(assembly, entry + "x")));
        }
    }
}
