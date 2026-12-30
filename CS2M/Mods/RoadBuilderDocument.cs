using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using static CS2M.Mods.RoadBuilderApi;
using Family = CS2M.Mods.RoadBuilderTemplate.Family;

namespace CS2M.Mods
{
    internal sealed class RoadBuilderDocument : IModPrefabDocument
    {
        internal const string Schema = "roadbuilder.082.v3";
        private readonly RoadBuilderApi _api;
        // A shared configuration belongs to the city save, not LocalSaveUtil's
        // per-user JSON library. Do not retain it after the game releases it.
        private readonly ConditionalWeakTable<object, object> _shared = new();
        private (string Key, Entity[] Targets, PrefabRef[] References, bool[] Tags) _creation;

        internal RoadBuilderDocument(RoadBuilderApi api) { _api = api; }
        internal bool IsShared(object config)
        {
            if (config == null) return false;
            if (_shared.TryGetValue(config, out _)) return true;
            // DeserializeNetwork allocates a fresh config. LocalSaveUtil writes ID.json
            // and may delete OriginalID.json when Road Builder regenerates the ID.
            return RoadBuilderTemplate.IsSharedKey((string)Get(config, "ID")) ||
                   RoadBuilderTemplate.IsSharedKey((string)Get(config, "OriginalID"));
        }

        // Native deserialization registers unknown configurations only after
        // PrefabRef resolution. Supply the used shared subset before loading.
        public IEnumerable<string> Keys()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            return SharedKeys(world, Catalog(world.GetExistingSystemManaged(_api.SystemType)));
        }

        public bool IsSharedPrefab(string key) => RoadBuilderTemplate.IsSharedKey(key);

        public bool IsValid(string key, byte[] value) => RoadBuilderTemplate.ValidValue(key, value);

        public byte[] Read(string key)
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (!RoadBuilderTemplate.ValidKey(key)) return null;
            var system = world.GetExistingSystemManaged(_api.SystemType);
            var prefab = Catalog(system)[key];
            if (prefab == null) return Array.Empty<byte>();
            var config = _api.Configuration(prefab);
            if (config == null || (string)Get(config, "ID") != key ||
                prefab is not NetGeometryPrefab asset || asset.name != key) return null;
            try { return _api.Capture(config, Data(system)).Encode(key); }
            catch (InvalidDataException) { return null; }
        }

        private static bool SameFamily(Family kind, NetGeometryPrefab prefab) => kind switch
        {
            Family.Road => prefab is RoadPrefab,
            Family.Track => prefab is TrackPrefab,
            Family.Path => prefab is PathwayPrefab,
            Family.Fence => prefab is FencePrefab,
            _ => false
        };

        internal static bool CorrectTargets(Entity[] targets, Edge edge) =>
            targets?.Length == 3 && targets[0] != Entity.Null && targets[1] == edge.m_Start &&
            targets[2] == edge.m_End && targets[1] != Entity.Null && targets[2] != Entity.Null &&
            targets[0] != targets[1] && targets[0] != targets[2] && targets[1] != targets[2];

        internal static string[] Sources(World world, Entity[] targets, Family kind)
        {
            var em = world.EntityManager;
            var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
            if (targets?.Length != 3 || targets.Any(e => e == Entity.Null || !em.Exists(e) ||
                    !em.HasComponent<PrefabRef>(e) || em.HasComponent<Deleted>(e) ||
                    em.HasComponent<Game.Tools.Temp>(e) || em.HasComponent<Owner>(e)) ||
                !em.HasComponent<Edge>(targets[0]) || !CorrectTargets(targets, em.GetComponentData<Edge>(targets[0])) ||
                !em.HasComponent<Node>(targets[1]) || !em.HasComponent<Node>(targets[2]))
                throw new InvalidDataException("Invalid road segment or endpoints");
            var names = new string[3];
            for (int i = 0; i < targets.Length; i++)
            {
                var reference = em.GetComponentData<PrefabRef>(targets[i]);
                if (!prefabs.TryGetPrefab(reference.m_Prefab, out NetGeometryPrefab asset) || asset == null ||
                    !SameFamily(kind, asset)) throw new InvalidDataException("Incompatible segment or node");
                names[i] = asset.GetType().Name + "/" + asset.name;
            }
            return names;
        }

        public bool CanApply(string key, byte[] before, byte[] after, Entity[] targets, bool snapshot)
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (!RoadBuilderTemplate.ValidTransition(key, before, after, targets?.Length ?? -1, snapshot, out var road))
                return false;
            try { return CheckBinding(world, key, before, after, targets, road, snapshot); }
            catch (InvalidDataException) { return false; }
        }

        private bool CheckBinding(World world, string key, byte[] before, byte[] after, Entity[] targets,
            RoadBuilderTemplate road, bool snapshot)
        {
            var system = world.GetExistingSystemManaged(_api.SystemType);
            var prefab = Catalog(system)[key];
            var previous = _api.Configuration(prefab);
            if (before.Length == 0)
            {
                if (prefab != null ||
                    ((System.Collections.IDictionary)Field(system, "deletedPrefabs")).Contains(key) ||
                    !snapshot && !RoadBuilderTemplate.MatchesSource(key, Sources(world, targets, road.Kind))) return false;
            }
            else if (previous == null || _api.Kind(previous) != road.Kind ||
                     (snapshot ? !IsShared(previous) : !InCity(world, prefab as NetGeometryPrefab))) return false;

            var data = Data(system);
            var local = _api.Build(key, road, previous);
            return _api.Capture(local, data).Encode(key).SequenceEqual(after);
        }

        public void Write(string key, byte[] value, Entity[] targets, bool snapshot)
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (!ModDocuments.Applying || snapshot && (targets.Length != 0 || !IsSharedPrefab(key)))
                throw new InvalidOperationException("Unexpected road write");
            var system = world.GetExistingSystemManaged(_api.SystemType);
            var catalog = Catalog(system);
            if (value.Length == 0)
            {
                // Empty values are never accepted as edits. This is only the
                // immediate rollback requested by ModDocuments.Commit.
                if (catalog[key] is NetGeometryPrefab created)
                {
                    if (!snapshot && (_creation.Key != key || !_creation.Targets.SequenceEqual(targets)))
                        throw new InvalidOperationException("No matching road creation to undo");
                    UndoCreation(world, key, created, snapshot);
                }
                return;
            }
            _creation = default;
            if (!RoadBuilderTemplate.TryDecode(key, value, out var road)) throw new InvalidDataException();
            var asset = (NetGeometryPrefab)catalog[key];
            var config = _api.Build(key, road, _api.Configuration(asset));
            _shared.Add(config, new object());
            if (asset == null)
            {
                if (!snapshot && !RoadBuilderTemplate.MatchesSource(key, Sources(world, targets, road.Kind)))
                    throw new InvalidOperationException("Road changed before creation");
                Create(world, system, key, config, targets);
            }
            else
            {
                if (targets.Length != 0) throw new InvalidOperationException("Unexpected template targets");
                _api.Generate(system, asset, config, true);
            }
            if (!snapshot) _api.Refresh(world, key, config, targets);
        }

        private void Create(World world, object system, string key, object config, Entity[] targets)
        {
            var em = world.EntityManager;
            var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
            _creation = (key, targets.ToArray(), targets.Select(e => em.GetComponentData<PrefabRef>(e)).ToArray(),
                targets.Select(e => em.HasComponent(e, _api.Network)).ToArray());
            var asset = _api.Create(config);
            bool added = false;
            try
            {
                // The native AddPrefab enqueues an asynchronous generation and
                // may revive a deleted preset. Register only after generation succeeds.
                _api.Generate(system, asset, config, false);
                added = prefabs.AddPrefab(asset, null, null, null);
                if (!added || !prefabs.TryGetEntity(asset, out var entity) || entity == Entity.Null)
                    throw new InvalidOperationException("Could not register road prefab");
                Catalog(system).Add(key, asset);
                var reference = new PrefabRef { m_Prefab = entity };
                foreach (var target in targets)
                {
                    em.SetComponentData(target, reference);
                    if (!em.HasComponent(target, _api.Network)) em.AddComponent(target, _api.Network);
                    if (!em.HasComponent(target, _api.Network) || em.GetComponentData<PrefabRef>(target).m_Prefab != entity)
                        throw new InvalidOperationException("Failed to attach the shared road");
                }
            }
            catch
            {
                if (added) UndoCreation(world, key, asset, targets.Length == 0);
                else UnityEngine.Object.Destroy(asset);
                throw;
            }
        }

        private void UndoCreation(World world, string key, NetGeometryPrefab asset, bool snapshot)
        {
            var em = world.EntityManager;
            for (int i = 0; !snapshot && i < _creation.Targets.Length; i++)
            {
                var e = _creation.Targets[i];
                em.SetComponentData(e, _creation.References[i]);
                if (!_creation.Tags[i] && em.HasComponent(e, _api.Network)) em.RemoveComponent(e, _api.Network);
            }
            if (!world.GetExistingSystemManaged<PrefabSystem>().RemovePrefab(asset))
                throw new InvalidOperationException("Could not undo road prefab registration");
            Catalog(world.GetExistingSystemManaged(_api.SystemType)).Remove(key);
            UnityEngine.Object.Destroy(asset);
            _creation = default;
        }
    }
}
