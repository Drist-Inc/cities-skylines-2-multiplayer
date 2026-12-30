using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Game.Prefabs;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Family = CS2M.Mods.RoadBuilderTemplate.Family;

namespace CS2M.Mods
{
    // All reflected names and types come from this adapter, never from a peer.
    internal sealed class RoadBuilderApi
    {
        internal readonly Type SystemType, Ui, Management, LocalSave, GenericFunctions, Config;
        internal readonly ComponentType Network;
        private readonly Type[] _configs;
        private readonly Type _lane;
        private readonly PropertyInfo _config, _deleted, _settings;
        private readonly MethodInfo _resolve, _matches, _categories, _create, _generate, _update;
        private readonly ConstructorInfo _generator;

        internal RoadBuilderApi(Assembly assembly, IToolHooks hooks)
        {
            if (assembly.ManifestModule.ModuleVersionId != new Guid("c8f8c9a3-ec4a-4728-9722-7858071e1b7c"))
                throw new NotSupportedException("Expected RoadBuilder 0.8.2, package 87190_45");
            Type Lookup(string name) => assembly.GetType("RoadBuilder." + name, true);
            SystemType = Lookup("Systems.RoadBuilderSystem");
            Ui = Lookup("Systems.UI.RoadBuilderUISystem");
            Management = Lookup("Systems.UI.RoadBuilderRoadManagementUISystem");
            GenericFunctions = Lookup("Systems.RoadBuilderGenericFunctionsSystem");
            LocalSave = Lookup("Utilities.LocalSaveUtil");
            Network = hooks.Component(Lookup("Domain.Components.RoadBuilderNetwork"));
            Config = Lookup("Domain.Configurations.INetworkConfig");
            _configs = new[] { "Road", "Track", "Fence", "Path" }
                .Select(s => Lookup("Domain.Configurations." + s + "Config")).ToArray();
            _lane = Lookup("Domain.Configurations.LaneConfig");
            var prefab = Lookup("Domain.Prefabs.INetworkBuilderPrefab");
            _config = prefab.GetProperty("Config");
            _deleted = prefab.GetProperty("Deleted");
            _settings = AccessTools.Property(Lookup("Mod"), "Settings");
            var data = Lookup("Domain.RoadGenerationData");
            var util = Lookup("Utilities.NetworkPrefabGenerationUtil");
            _generator = AccessTools.Constructor(util, new[] { prefab, data });
            _create = Method(util, "CreatePrefab", Config);
            _generate = Method(util, "GenerateRoad", typeof(bool));
            _update = Method(SystemType, "UpdatePrefab", typeof(NetGeometryPrefab));
            _resolve = Method(util, "GetNetSection", data, Config, _lane,
                typeof(NetSectionPrefab).MakeByRefType(), Lookup("Domain.Prefabs.LaneGroupPrefab").MakeByRefType());
            _matches = Method(Lookup("Utilities.LaneOptionsUtil"), "MatchesOptionValue", typeof(NetSectionPrefab),
                Lookup("Domain.Components.Prefabs.RoadBuilderLaneOption"), typeof(string));
            _categories = Method(Lookup("Utilities.NetworkConfigExtensionsUtil"), "MatchCategories",
                typeof(PrefabBase), Config);
            if (_generator == null || _config?.CanWrite != true || _deleted == null || _settings == null)
                throw new MissingMemberException("RoadBuilder prefab bindings");
        }

        internal static MethodInfo Method(Type type, string name, params Type[] args) =>
            AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.FullName, name);

        internal static object Get(object obj, string name) =>
            AccessTools.Property(obj.GetType(), name).GetValue(obj);

        private static void Set(object obj, string name, object value)
        {
            var property = AccessTools.Property(obj.GetType(), name);
            property.SetValue(obj, property.PropertyType.IsEnum ? Enum.ToObject(property.PropertyType, value) : value);
        }

        internal static object Field(object obj, string name) =>
            AccessTools.Field(obj.GetType(), name).GetValue(obj);

        internal static object Data(object system) => Get(Field(system, "roadGenerationDataSystem"), "RoadGenerationData")
            ?? throw new InvalidOperationException("RoadBuilder catalog unavailable");
        internal static IDictionary Catalog(object system) => (IDictionary)Get(system, "Configurations");
        internal object Configuration(object prefab) => prefab == null || (bool)_deleted.GetValue(prefab)
            ? null : _config.GetValue(prefab);
        internal Family Kind(object config)
        {
            int kind = Array.IndexOf(_configs, config.GetType());
            if (kind < 0) throw new InvalidDataException("Unknown network family");
            return (Family)kind;
        }

        // Match a live edge by the prefab entity. The serializer's full name
        // scan also includes obsolete IDs, previews and objects pending deletion.
        internal static bool InCity(World world, NetGeometryPrefab asset)
        {
            if (asset == null || !world.GetExistingSystemManaged<PrefabSystem>().TryGetEntity(asset, out var entity) ||
                entity == Entity.Null) return false;
            using var edges = world.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Net.Edge>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() }
            });
            using var refs = edges.ToComponentDataArray<PrefabRef>(Allocator.Temp);
            for (int i = 0; i < refs.Length; i++)
                if (refs[i].m_Prefab == entity) return true;
            return false;
        }

        internal static IEnumerable<string> SharedKeys(World world, IDictionary catalog)
        {
            var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
            var candidates = new Dictionary<Entity, string>();
            foreach (string key in catalog.Keys)
                if (RoadBuilderTemplate.IsSharedKey(key) && catalog[key] is NetGeometryPrefab asset &&
                    prefabs.TryGetEntity(asset, out var entity) && entity != Entity.Null)
                    candidates.Add(entity, key);
            if (candidates.Count == 0) return Array.Empty<string>();

            var result = new HashSet<string>(StringComparer.Ordinal);
            using var networks = world.EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabRef>() },
                Any = new[] { ComponentType.ReadOnly<Game.Net.Edge>(), ComponentType.ReadOnly<Game.Net.Node>() },
                None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() }
            });
            using var refs = networks.ToComponentDataArray<PrefabRef>(Allocator.Temp);
            for (int i = 0; i < refs.Length && result.Count < candidates.Count; i++)
                if (candidates.TryGetValue(refs[i].m_Prefab, out var key)) result.Add(key);
            return result;
        }

        internal RoadBuilderTemplate Capture(object config, object data)
        {
            var kind = Kind(config);
            var road = new RoadBuilderTemplate
            {
                Kind = kind, Name = (string)Get(config, "Name"), Pillar = (string)Get(config, "PillarPrefabName"),
                Category = Convert.ToUInt16(Get(config, "Category")), Addons = Convert.ToUInt16(Get(config, "Addons")),
                Speed = kind is Family.Road or Family.Track ? (float)Get(config, "SpeedLimit") : 0,
                // Generation data also caches the local thumbnail theme and traffic side.
                // Lane order, inversion and resolved sections carry the actual geometry.
                Slope = (float)Get(config, "MaxSlopeSteepness"),
                OmitSides = (bool)Get(_settings.GetValue(null), "DoNotAddSides")
            };
            if (!string.IsNullOrEmpty(road.Pillar) && ((IDictionary)Get(data, "PillarPrefabs"))[road.Pillar] == null)
                throw new InvalidDataException("Missing bridge pillar");
            foreach (var item in (IList)Get(config, "Lanes"))
            {
                var lane = new RoadBuilderTemplate.Lane
                {
                    Section = (string)Get(item, "SectionPrefabName"), Group = (string)Get(item, "GroupPrefabName"),
                    Invert = (bool)Get(item, "Invert")
                };
                if (Get(item, "GroupOptions") is Dictionary<string, string> options)
                    foreach (var pair in options) lane.Options.Add(pair.Key, pair.Value);
                var args = new[] { data, config, item, null, null };
                if (!(bool)_resolve.Invoke(null, args) || !(args[3] is NetSectionPrefab section) ||
                    !(bool)_categories.Invoke(null, new[] { section, config }))
                    throw new InvalidDataException("Unknown or incompatible lane section");
                lane.Resolved = section.name;
                // Native GetNetSection can substitute the closest variant. Do not silently
                // accept missing options, or a peer that resolved a different variant.
                if (lane.Options.Count > 0)
                {
                    var entries = Field(args[4], "Options") as Array;
                    foreach (var pair in lane.Options)
                    {
                        var option = entries?.Cast<object>().SingleOrDefault(o => (string)Field(o, "Name") == pair.Key);
                        if (option == null || !(bool)_matches.Invoke(null, new object[] { section, option, pair.Value }))
                            throw new InvalidDataException("Unresolved lane option");
                    }
                }
                road.Lanes.Add(lane);
            }
            return road;
        }

        internal object Build(string key, RoadBuilderTemplate road, object previous)
        {
            var config = Activator.CreateInstance(_configs[(int)road.Kind]);
            Set(config, "ID", key);
            Set(config, "Type", config.GetType().Name);
            Set(config, "Version", (ushort)5);
            Set(config, "Name", road.Name);
            Set(config, "PillarPrefabName", EmptyToNull(road.Pillar));
            Set(config, "Category", road.Category);
            Set(config, "Addons", road.Addons);
            Set(config, "MaxSlopeSteepness", road.Slope);
            if (road.Kind is Family.Road or Family.Track) Set(config, "SpeedLimit", road.Speed);
            if (previous != null) Set(config, "ToolbarState", Get(previous, "ToolbarState"));
            var playsets = previous == null ? null : Get(previous, "Playsets") as List<string>;
            Set(config, "Playsets", playsets == null ? new List<string>() : new List<string>(playsets));
            var lanes = (IList)Get(config, "Lanes");
            foreach (var spec in road.Lanes)
            {
                var lane = Activator.CreateInstance(_lane);
                Set(lane, "SectionPrefabName", EmptyToNull(spec.Section));
                Set(lane, "GroupPrefabName", EmptyToNull(spec.Group));
                Set(lane, "GroupOptions", new Dictionary<string, string>(spec.Options, StringComparer.Ordinal));
                Set(lane, "Invert", spec.Invert);
                lanes.Add(lane);
            }
            return config;
        }

        private static string EmptyToNull(string s) => string.IsNullOrEmpty(s) ? null : s;
        internal NetGeometryPrefab Create(object config) => (NetGeometryPrefab)_create.Invoke(null, new[] { config });

        internal void Refresh(World world, string key, object config, Entity[] targets)
        {
            try
            {
                var ui = world.GetExistingSystemManaged(Ui);
                if (ui == null) return;
                var list = Field(ui, "roadBuilderConfigurationsUISystem");
                Method(list.GetType(), "UpdateConfigurationList").Invoke(list, null);
                int mode = Convert.ToInt32(Get(ui, "Mode"));
                if (mode == 5 && targets.Length == 3 && (Entity)Field(ui, "workingEntity") == targets[0])
                    Set(ui, "Mode", 4);
                else if (mode is not (4 or 6) || (string)Method(Ui, "GetWorkingId").Invoke(ui, null) != key)
                    return;
                AccessTools.Field(Ui, "workingConfig").SetValue(ui, config);
                Method(Ui, "SetBindings", Config).Invoke(ui, new[] { config });
            }
            catch (Exception ex)
            {
                // A dismissed editor cannot invalidate a committed city change.
                Log.Warn($"[RoadBuilder] Cannot refresh editor: {ex.GetBaseException().Message}");
            }
        }

        internal void Generate(object system, NetGeometryPrefab prefab, object config, bool update)
        {
            _config.SetValue(prefab, config);
            var generator = _generator.Invoke(new[] { prefab, Data(system) });
            // true generates a random ID independently on each machine.
            if (!(bool)_generate.Invoke(generator, new object[] { false }) || prefab.name != (string)Get(config, "ID"))
                throw new InvalidOperationException("RoadBuilder generation failed");
            if (update) _update.Invoke(system, new object[] { prefab });
        }
    }
}
