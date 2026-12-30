extern alias MsgPack;
extern alias ModAssembly;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Mods;
using CS2M.Helpers;
using CS2M.Systems;
using CS2M.Util;
using MsgPack::MessagePack;
using ModAssembly::HarmonyLib;
using NUnit.Framework;

namespace CS2M.Test
{
    // Normal runs use frozen metadata. The explicit local test uses a dedicated
    // test host, resolves the installed assemblies and never activates an IMod.
    public class PlaysetHandshakeTests
    {
        private readonly List<string> _required = new();
        private readonly Dictionary<Guid, string> _entryPoints = new();
        private readonly List<(string Category, string Key, string Build)> _pinned = new();
        private MessagePackSerializerOptions _model;

        private sealed class ExampleTools : IToolAdapter
        {
            public string AssemblyName { get; set; }
            public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities) =>
                capabilities.Add(assembly.GetName().Name + "/test.v1");
        }

        [Test]
        public void ToolDiscoveryDoesNotDependOnAPlaysetOrPermitAmbiguousMatches()
        {
            var sample = typeof(ExampleTools).Assembly;
            var name = sample.GetName().Name;
            var tools = new[] { new ExampleTools { AssemblyName = name }, new ExampleTools { AssemblyName = "absent" } };
            var active = new List<string> { "stale" };
            var bound = new HashSet<Guid> { Guid.Empty };
            ModSupport.BindTools(tools, new[] { sample }, null, active, bound: bound);
            Assert.That(active, Is.EqualTo(new[] { name + "/test.v1" }));
            Assert.That(bound, Is.EquivalentTo(new[] { sample.ManifestModule.ModuleVersionId }));
            ModSupport.BindTools(tools, new[] { sample, sample }, null, active, bound: bound);
            Assert.That(active, Is.EqualTo(new[] { ModSupport.UnavailablePrefix + name }));
            Assert.That(bound, Is.Empty);
            ModSupport.BindTools(tools, Array.Empty<Assembly>(), null, active, bound: bound);
            Assert.That(active, Is.Empty);
            Assert.That(bound, Is.Empty);
        }

#if NET8_0_OR_GREATER
        private sealed class BindingCheck : IToolHooks
        {
            internal readonly HashSet<MethodInfo> Targets = new();
            internal int Transpilers;

            public Unity.Entities.ComponentType Component(Type type)
            {
                if (!typeof(Unity.Entities.IComponentData).IsAssignableFrom(type) &&
                    !typeof(Unity.Entities.IBufferElementData).IsAssignableFrom(type))
                    throw new InvalidDataException("Invalid component " + type.FullName);
                // Resolving a live ComponentType requires a Unity TypeManager.
                return default;
            }

            public void Patch(MethodInfo target, HarmonyMethod prefix = null, HarmonyMethod postfix = null,
                HarmonyMethod transpiler = null)
            {
                if (!Targets.Add(target) || target.GetMethodBody() == null)
                    throw new InvalidOperationException("Duplicate or missing target " + target);
                foreach (var hook in new[] { prefix, postfix })
                {
                    if (hook == null) continue;
                    var parameters = target.GetParameters();
                    foreach (var arg in hook.method.GetParameters())
                    {
                        Type source = arg.Name switch
                        {
                            "__originalMethod" => typeof(MethodInfo),
                            "__instance" when !target.IsStatic => target.DeclaringType,
                            "__result" => target.ReturnType,
                            _ when arg.Name.StartsWith("__", StringComparison.Ordinal) &&
                                int.TryParse(arg.Name.Substring(2), out int index) && index >= 0 &&
                                index < parameters.Length => parameters[index].ParameterType,
                            _ => parameters.SingleOrDefault(p => p.Name == arg.Name)?.ParameterType
                        };
                        var argument = arg.ParameterType;
                        if (argument.IsByRef) argument = argument.GetElementType();
                        if (source?.IsByRef == true) source = source.GetElementType();
                        if (source == null || !argument.IsAssignableFrom(source))
                            throw new InvalidOperationException($"Incompatible {hook.method.Name}.{arg.Name} on {target}");
                    }
                }
                if (transpiler == null) return;
                var code = ReadInstructions(target).ToList();
                var args = transpiler.method.GetParameters().Select(p =>
                    p.ParameterType == typeof(MethodBase) ? (object)target : code).ToArray();
                var result = (IEnumerable<CodeInstruction>)transpiler.method.Invoke(null, args);
                if (!result.ToList().Any()) throw new InvalidOperationException("Empty method " + target);
                Transpilers++;
            }

            // Harmony 2.2 initializes runtime detours even when reading IL.
            // These transforms only inspect the opcode and method operands.
            // Never install a patch or invoke any method of the selected mod.
            private static IEnumerable<CodeInstruction> ReadInstructions(MethodInfo target)
            {
                var codes = typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public)
                    .Select(f => (OpCode)f.GetValue(null)).ToDictionary(op => op.Value);
                using var input = new BinaryReader(new MemoryStream(target.GetMethodBody().GetILAsByteArray()));
                while (input.BaseStream.Position < input.BaseStream.Length)
                {
                    int first = input.ReadByte();
                    var op = codes[unchecked((short)(first == 0xfe ? 0xfe00 | input.ReadByte() : first))];
                    if (op.OperandType == OperandType.InlineMethod)
                    {
                        var method = target.Module.ResolveMethod(input.ReadInt32(),
                            target.DeclaringType.GetGenericArguments(), target.GetGenericArguments());
                        yield return new CodeInstruction(op, method);
                        continue;
                    }
                    int bytes = op.OperandType switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        OperandType.InlineSwitch => checked(input.ReadInt32() * 4),
                        _ => 4
                    };
                    if (bytes < 0 || bytes > input.BaseStream.Length - input.BaseStream.Position)
                        throw new InvalidDataException("Invalid instruction in " + target);
                    input.BaseStream.Position += bytes;
                    yield return new CodeInstruction(op);
                }
            }
        }

        [Test, Explicit("Uses the installed playset in a separate test host"), NonParallelizable]
        public void BindInstalledPlaysetWithoutStartingUnity()
        {
            string root = Environment.GetEnvironmentVariable("CS2M_TEST_PDX_MODS");
            Assert.That(root, Is.Not.Null.And.Not.Empty, "Set CS2M_TEST_PDX_MODS to the installed playset directory.");
            var assemblies = new List<Assembly>();
            var packages = new List<string>();
            var installed = new List<ModCompat.Package>();
            foreach (var row in PackageFiles())
            {
                string path = Path.Combine(root, row.Folder, row.File);
                if (row.File.EndsWith(".cok", StringComparison.OrdinalIgnoreCase))
                {
                    using var stream = File.OpenRead(path);
                    var digest = PlaysetInventory.DirectoryDigest(stream, stream.Length);
                    Assert.That(digest, Is.EqualTo(row.Digest), row.File);
                    var key = PlaysetInventory.PackageKey(Path.GetFileNameWithoutExtension(row.File), ".cok", stream.Length);
                    packages.Add(key + " |" + digest);
                    installed.Add(new ModCompat.Package("Content", row.File.ToLowerInvariant(), digest,
                        row.File, "", ModSupportType.Unknown));
                    continue;
                }
                var assembly = Assembly.LoadFrom(path);
                Assert.That(_entryPoints.ContainsKey(assembly.ManifestModule.ModuleVersionId), Is.True, row.File);
                Assert.That(assembly.GetName().Name, Is.EqualTo(Path.GetFileNameWithoutExtension(row.File)));
                assemblies.Add(assembly);
            }
            Assert.That(assemblies.Select(a => a.ManifestModule.ModuleVersionId), Is.EquivalentTo(_entryPoints.Keys));
            var entries = assemblies.Select(a => a.GetType(_entryPoints[a.ManifestModule.ModuleVersionId], true)).ToList();
            Assert.That(entries.All(typeof(Game.Modding.IMod).IsAssignableFrom), Is.True);
            var inventory = ModInventory.BuildInventory(entries.Select(t => (true, t)), packages);
            Assert.That(inventory, Is.EquivalentTo(_required));
            var providers = AssemblyHelper.FindClassesInCSM(typeof(IToolAdapter))
                .Select(t => (IToolAdapter)Activator.CreateInstance(t, true)).ToArray();
            Assert.That(providers, Is.Not.Empty);
            var checks = new BindingCheck();
            var active = new List<string>();
            var errors = new List<string>();
            var bound = new HashSet<Guid>();
            ModSupport.BindTools(providers, assemblies, checks, active, errors.Add, bound);
            TestContext.Out.WriteLine($"{assemblies.Count} assemblies, {packages.Count} archives, " +
                $"{providers.Length} providers, {bound.Count} bound modules, " +
                $"{checks.Targets.Count} methods, {checks.Transpilers} transpilers");
            TestContext.Out.WriteLine(string.Join(", ", active.Concat(ModChanges.RequiredSchemas)
                .Concat(ModDocuments.RequiredSchemas)));
            Assert.That(errors, Is.Empty, string.Join(Environment.NewLine, errors));
            Assert.That(active.Any(s => s.StartsWith("transform/", StringComparison.Ordinal)), Is.True);
            Assert.That(checks.Transpilers, Is.Positive);
            Assert.That(ModChanges.RequiredSchemas, Is.Not.Empty);
            Assert.That(ModDocuments.RequiredSchemas, Is.Not.Empty);

            // Optional selection readers are deliberately independent of the
            // handshake. Check their field contracts against the real tools.
            int selections = 0;
            foreach (var assembly in assemblies)
            foreach (var tool in AssemblyHelper.FindImplementationsInAssembly(assembly, typeof(Game.Tools.ToolBaseSystem)))
            {
                var source = ToolSelection.PreviewSelection.Identify(assembly.GetName().Name, tool.FullName);
                if (source == ToolSelection.PreviewSelection.Source.Unknown) continue;
                Assert.DoesNotThrow(() => new ToolSelection.PreviewSelection(tool, source), tool.FullName);
                selections++;
            }
            Assert.That(selections, Is.EqualTo(5), "Expected both Traffic tools, markings, road editor and gizmo");

            var catalog = ModCompat.ReadCatalog().ToArray();
            Assert.That(bound, Has.Count.EqualTo(10));
            Assert.That(bound, Is.EquivalentTo(catalog.Where(p => p.Status == ModSupportType.Synced)
                .Select(p => Guid.ParseExact(p.Build, "N"))));
            foreach (var mod in ModInventory.Visible(entries.Select(t => (true, t))))
            {
                var assembly = mod.Entry.Assembly.GetName();
                var id = mod.Entry.Module.ModuleVersionId;
                installed.Add(new ModCompat.Package("Mod", assembly.Name, id.ToString("N"), mod.Name,
                    assembly.Version.ToString(), bound.Contains(id) ? ModSupportType.Synced : ModSupportType.Unknown,
                    clientSide: mod.ClientSide));
            }
            Assert.That(installed.Count(p => p.Category == "Mod"), Is.EqualTo(26));
            Assert.That(installed.Count(p => p.Category == "Content"), Is.EqualTo(24));
            Assert.That(installed.Select(p => (p.Category, p.Key, p.Build)),
                Is.EquivalentTo(catalog.Select(p => (p.Category, p.Key, p.Build))));
            var descriptions = ModCompat.Describe(installed).ToArray();
            Assert.That(descriptions.All(p => p.Installed), Is.True);
            Assert.That(descriptions.Count(p => p.Type == ModSupportType.Synced), Is.EqualTo(10));
            Assert.That(descriptions.Where(p => p.ClientSide).Select(p => p.Name),
                Is.EqualTo(new[] { "I18n Everywhere" }));
            Assert.That(descriptions.Select(p => (p.Name, p.Version, p.Type, p.Detail)),
                Is.EquivalentTo(catalog.Select(p => (p.Name, p.Version, p.Status, p.Detail))));
        }

#endif
        private static IEnumerable<(string Folder, string File, string Digest)> PackageFiles()
        {
            using var file = typeof(PlaysetHandshakeTests).Assembly.GetManifestResourceStream("playset-12425800.packages.csv");
            using var reader = new StreamReader(file);
            Assert.That(reader.ReadLine(), Is.EqualTo("Package,File,Entries,DirectoryBytes,DirectorySHA256"));
            while (reader.ReadLine() is { } line)
            {
                var row = line.Split(',');
                Assert.That(row, Has.Length.EqualTo(5));
                Assert.That(row[0], Does.Match("^[0-9]+_[0-9]+$"));
                Assert.That(Path.GetFileName(row[1]), Is.EqualTo(row[1]));
                if (row[1].EndsWith(".cok", StringComparison.OrdinalIgnoreCase))
                    Assert.That(row[4], Does.Match("^[0-9a-f]{64}$"));
                else
                    Assert.That(row[1], Does.EndWith(".dll"));
                yield return (row[0], row[1], row[4]);
            }
        }

        [OneTimeSetUp]
        public void ReadSnapshot()
        {
            _model = CoreTests.HandshakeModel();
            var hashes = PackageFiles().Where(p => p.File.EndsWith(".cok", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(p => p.File, p => p.Digest, StringComparer.OrdinalIgnoreCase);
            Assert.That(hashes, Has.Count.EqualTo(24));
            using var file = GetType().Assembly.GetManifestResourceStream("playset-12425800.txt");
            using var reader = new StreamReader(file);
            while (reader.ReadLine() is { } line)
            {
                var row = line.Split('|');
                if (row[0] == "cok")
                {
                    string name = row[1].ToLowerInvariant() + ".cok";
                    string key = PlaysetInventory.PackageKey(row[1], ".cok", long.Parse(row[2], CultureInfo.InvariantCulture));
                    _required.Add(key + " |" + hashes[name]);
                    _pinned.Add(("Content", name, hashes[name]));
                }
                else
                {
                    var id = Guid.Parse(row[4]);
                    _entryPoints.Add(id, row[2]);
                    _pinned.Add(("Mod", row[1], id.ToString("N")));
                    if (!ModCompat.IsClientSide(row[2]) && !ModCompat.IsIgnored(row[2]))
                        _required.Add(ModInventory.CodeKey(ModInventory.Identifier(row[1], row[2]), Version.Parse(row[3]), id));
                }
            }
            Assert.That(_entryPoints, Has.Count.EqualTo(26));
            Assert.That(_required, Is.Unique);
            Assert.That(_required.Count(s => s.Contains(".cok [")), Is.EqualTo(24));
            Assert.That(_required, Has.Count.EqualTo(49));
        }

        [Test]
        public void CatalogMatchesEveryPinnedBuildAndListsInactivePackagesSeparately()
        {
            var catalog = ModCompat.ReadCatalog().ToArray();
            Assert.That(catalog.Select(p => (p.Category, p.Key, p.Build)), Is.EquivalentTo(_pinned));
            Assert.That(catalog.Count(p => p.Status == ModSupportType.Synced), Is.EqualTo(10));
            Assert.That(catalog.Count(p => p.Status == ModSupportType.Standard), Is.EqualTo(4));
            Assert.That(catalog.Count(p => p.Status == ModSupportType.Local), Is.EqualTo(5));
            Assert.That(catalog.Count(p => p.Status == ModSupportType.Simulation), Is.EqualTo(2));
            Assert.That(catalog.Count(p => p.Status == ModSupportType.Content), Is.EqualTo(29));
            var inactive = ModCompat.Describe(Array.Empty<ModCompat.Package>()).ToArray();
            Assert.That(inactive.Any(p => p.Installed), Is.False);
            Assert.That(inactive.Select(p => (p.Name, p.Version, p.Type, p.Detail)),
                Is.EquivalentTo(catalog.Select(p => (p.Name, p.Version, p.Status, p.Detail))));
        }

        [Test]
        public void CatalogShowsPackageVersionsAndRequiresABoundAdapterForSync()
        {
            var hover = _pinned.Single(p => p.Key == "HoverColors");
            ModSupportStatus Describe(ModSupportType status)
            {
                var active = new ModCompat.Package(hover.Category, hover.Key, hover.Build, hover.Key, "1.0.0.0", status);
                var rows = ModCompat.Describe(new[] { active, active }).ToArray();
                Assert.That(rows, Has.Length.EqualTo(50));
                return rows.Single(p => p.Installed);
            }

            var synced = Describe(ModSupportType.Synced);
            Assert.That(synced.Name, Is.EqualTo("Hover Colors Highlights"));
            Assert.That(synced.Version, Is.EqualTo("2.0.1"));
            Assert.That(synced.Type, Is.EqualTo(ModSupportType.Synced));
            Assert.That(synced.Detail, Is.EqualTo("CS2M.UI.ModDetail.HoverColors"));
            foreach (var status in new[] { ModSupportType.Unknown, ModSupportType.Unsupported })
            {
                var unavailable = Describe(status);
                Assert.That(unavailable.Type, Is.EqualTo(status));
                Assert.That(unavailable.Detail, Is.Empty);
            }
        }

        [TestCase("MoveIt")]
        [TestCase("ExtraLib")]
        [TestCase("china pack.cok")]
        public void DifferentBuildDoesNotInheritCatalogSupportOrVersion(string key)
        {
            var target = _pinned.Single(p => p.Key == key);
            var changed = new ModCompat.Package(target.Category, key, new string('0', target.Build.Length),
                key, "9.8.7", ModSupportType.Unknown);
            var row = ModCompat.Describe(new[] { changed }).Single(p => p.Installed);
            Assert.That(row.Type, Is.EqualTo(ModSupportType.Unknown));
            Assert.That(row.Version, Is.EqualTo("9.8.7"));
            Assert.That(row.Detail, Is.Empty);
        }

        [Test]
        public void UnknownModuleHasItsOwnRowAndDoesNotActivateAnUnrelatedPackage()
        {
            var other = new ModCompat.Package("Mod", "Example", Guid.Empty.ToString("N"),
                "Example Tools", "8.0", ModSupportType.Unknown);
            var rows = ModCompat.Describe(new[] { other }).ToArray();
            Assert.That(rows, Has.Length.EqualTo(51));
            var row = rows.Single(p => p.Installed);
            Assert.That(row.Name, Is.EqualTo("Example Tools"));
            Assert.That(row.Category, Is.EqualTo("Mod"));
            Assert.That(row.Type, Is.EqualTo(ModSupportType.Unknown));
            Assert.That(row.Version, Is.EqualTo("8.0"));
            Assert.That(row.Detail, Is.Empty);
        }

        private PreconditionsUtil.Result Exchange(IEnumerable<string> client, bool oldSchema = false, bool allowVersions = false)
        {
            var integrations = ModSupport.Instance.RequiredModsForSync;
            var message = new PreconditionsCheckCommand
            {
                LoadedMods = client.ToList(), Mods = oldSchema ? new() : integrations,
                Username = "guest", ModVersion = new Version(1, 4, 0), DlcIds = new()
            };
            byte[] data = MessagePackSerializer.Serialize<CommandBase>(message, _model);
            var received = (PreconditionsCheckCommand)MessagePackSerializer.Deserialize<CommandBase>(data, _model);
            var result = new PreconditionsUtil.Result();
            PreconditionsUtil.CheckMods(result, integrations, _required, received, allowVersions);
            return result;
        }

        [Test]
        public void SamePlaysetInDifferentOrderConnectsOnlyWithMatchingProtocol()
        {
            var reverse = _required.AsEnumerable().Reverse();
            Assert.That(Exchange(reverse).Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE));
            Assert.That(Exchange(reverse, true).Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
        }

        [Test]
        [NonParallelizable]
        public void SameDllWithOneSidedCaptureFailsBeforeTransferringTheCity()
        {
            var support = ModSupport.Instance;
            var remote = new PreconditionsCheckCommand { LoadedMods = _required, Mods = support.RequiredModsForSync };
            const string adapter = "Move It/transform.v2";
            try
            {
                support.ToolAdapters.Add(adapter);
                var result = new PreconditionsUtil.Result();
                PreconditionsUtil.CheckMods(result, support.RequiredModsForSync, _required, remote);
                Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH));
                remote.Mods.Add(adapter);
                result = new PreconditionsUtil.Result();
                PreconditionsUtil.CheckMods(result, support.RequiredModsForSync, _required, remote);
                Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE));
            }
            finally { support.ToolAdapters.Remove(adapter); }
        }

        [Test]
        public void EveryMissingPackageAndRecompiledModuleIsIdentified()
        {
            foreach (string key in _required)
            {
                var client = _required.Where(s => s != key).ToList();
                var name = ModInventory.DisplayName(key);
                void ExpectMismatch()
                {
                    var result = Exchange(client);
                    Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH), name);
                    Assert.That(result.MissingMods, Is.EqualTo(new[] { name }));
                }
                ExpectMismatch();
                Assert.That(Exchange(client, allowVersions: true).MissingMods, Is.EqualTo(new[] { name }), name);
                bool archive = name.Contains(".cok [");
                Assert.That(key.Length - name.Length - 2, Is.EqualTo(archive ? 64 : 32));
                client.Add(name + " |" + new string('0', archive ? 64 : 32));
                ExpectMismatch();
                var accepted = Exchange(client, allowVersions: true);
                Assert.That(accepted.Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE), name);
                Assert.That(accepted.DifferentVersions, Is.EqualTo(new[] { name }));
                Assert.That(Exchange(client, oldSchema: true, allowVersions: true).Errors,
                    Is.EqualTo(PreconditionsUtil.Errors.MODS_MISMATCH), name);
                if (!archive) continue;
                client[client.Count - 1] = key.Replace(" B]", "0 B]");
                ExpectMismatch();
                Assert.That(Exchange(client, allowVersions: true).Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE), name);
            }
        }
    }
}
