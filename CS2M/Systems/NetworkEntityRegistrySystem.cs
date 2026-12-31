using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace CS2M.Systems
{
    // Match AreaBoundaryHash for cyclic rotations, consecutive duplicate
    // vertices and the optional closing vertex in an area buffer.
    internal struct AreaVertexMean
    {
        private double3 _sum;
        private float3 _first, _last;
        private int _count;

        internal void Add(float3 point)
        {
            if (_count == 0) _first = point;
            else if (_last.Equals(point)) return;
            _last = point;
            _sum += (double3)point;
            _count++;
        }

        internal readonly float3 Value
        {
            get
            {
                if (_count <= 1) return _first;
                return _last.Equals(_first)
                    ? (float3)((_sum - (double3)_last) / (_count - 1))
                    : (float3)(_sum / _count);
            }
        }
    }

    public readonly struct WorldChecksumReport
    {
        public readonly int RegisteredCount;
        public readonly int RoadNodeCount;
        public readonly int RoadEdgeCount;
        public readonly int BuildingCount;
        public readonly int ZoneBlockCount;
        public readonly int AreaCount;
        public readonly int RouteCount;
        public readonly int TreeCount;
        public readonly int Money;
        public readonly uint FrameIndex;
        public readonly ulong Hash;

        public WorldChecksumReport(
            int registeredCount,
            int roadNodeCount,
            int roadEdgeCount,
            int buildingCount,
            int zoneBlockCount,
            int areaCount,
            int routeCount,
            int treeCount,
            int money,
            uint frameIndex,
            ulong hash)
        {
            RegisteredCount = registeredCount;
            RoadNodeCount = roadNodeCount;
            RoadEdgeCount = roadEdgeCount;
            BuildingCount = buildingCount;
            ZoneBlockCount = zoneBlockCount;
            AreaCount = areaCount;
            RouteCount = routeCount;
            TreeCount = treeCount;
            Money = money;
            FrameIndex = frameIndex;
            Hash = hash;
        }
    }

    /// <summary>
    ///     Maintains a persistent, save-serialized bidirectional mapping between local Unity ECS
    ///     Entities and stable network IDs (ulong). Because this system implements IDefaultSerializable
    ///     and writes Entity references through Colossal's native IWriter/IReader, SaveLoadHelper
    ///     world transfers automatically preserve identical NetId -> Entity mappings on every peer.
    /// </summary>
    public partial class NetworkEntityRegistrySystem : GameSystemBase, IDefaultSerializable
    {
        private const int SerializationVersion = 1;
        private const byte KindNode = 1 << 0;
        private const byte KindEdge = 1 << 1;
        private const byte KindBuilding = 1 << 2;
        private const byte KindBlock = 1 << 3;
        private const byte KindArea = 1 << 4;
        private const byte KindRoute = 1 << 5;
        private const byte KindTree = 1 << 6;

        private readonly Dictionary<Entity, ulong> _entityToNetId = new();
        private readonly Dictionary<ulong, Entity> _netIdToEntity = new();
        // Standalone trees stay in the incremental cache. Owned trees can
        // move when a road is rebuilt without changing their entity handle.
        private readonly Dictionary<Entity, byte> _entityKind = new();
        private readonly List<Entity> _pendingKinds = new();
        private TreeChecksums<Entity> _trees;
        private readonly EntityKindWarmup _kindWarmup = new();
        internal bool WarmingKinds => _kindWarmup.Count != 0;
        private readonly Dictionary<Entity, ulong> _prefabHashCache = new();
        private ulong _nextNetId = 1;

        private PrefabTableSystem _prefabTable;
        private SimulationSystem _simulationSystem;
        private CitySystem _citySystem;
        private EntityQuery _persistentQuery;
        private EntityQuery _createdQuery;
        private EntityQuery _deletedQuery;

        public int RegisteredCount => _entityToNetId.Count;
        public ulong NextNetId => _nextNetId;
        internal event Action SnapshotWritten;

        protected override void OnCreate()
        {
            base.OnCreate();
            _trees = new TreeChecksums<Entity>(Sectors);
            _prefabTable = World.GetOrCreateSystemManaged<PrefabTableSystem>();
            _simulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            _citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            _secondaryObjects = GetEntityQuery(ComponentType.ReadOnly<Owner>(),
                ComponentType.ReadOnly<Secondary>(), ComponentType.ReadOnly<Static>(),
                ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            _changedZones = GetEntityQuery(ComponentType.ReadOnly<Updated>(),
                ComponentType.ReadOnly<Block>(), ComponentType.ReadOnly<Cell>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());

            _persistentQuery = GetEntityQuery(new EntityQueryDesc
            {
                Any = new[]
                {
                    ComponentType.ReadOnly<Game.Net.Node>(),
                    ComponentType.ReadOnly<Edge>(),
                    ComponentType.ReadOnly<Building>(),
                    ComponentType.ReadOnly<Static>(),
                    ComponentType.ReadOnly<Tree>(),
                    ComponentType.ReadOnly<Area>(),
                    ComponentType.ReadOnly<Route>(),
                    ComponentType.ReadOnly<Waypoint>(),
                    ComponentType.ReadOnly<Block>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Deleted>(),
                }
            });

            _createdQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Created>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<Game.Net.Node>(),
                    ComponentType.ReadOnly<Edge>(),
                    ComponentType.ReadOnly<Building>(),
                    ComponentType.ReadOnly<Static>(),
                    ComponentType.ReadOnly<Tree>(),
                    ComponentType.ReadOnly<Area>(),
                    ComponentType.ReadOnly<Route>(),
                    ComponentType.ReadOnly<Waypoint>(),
                    ComponentType.ReadOnly<Block>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Deleted>(),
                }
            });

            _deletedQuery = GetEntityQuery(ComponentType.ReadOnly<Deleted>());

            Enabled = false;
        }

        protected override void OnUpdate()
        {
        }

        public bool TryGetNetId(Entity entity, out ulong netId)
        {
            if (entity == Entity.Null)
            {
                netId = 0;
                return false;
            }

            return _entityToNetId.TryGetValue(entity, out netId);
        }

        public bool TryGetEntity(ulong netId, out Entity entity)
        {
            if (netId == 0)
            {
                entity = Entity.Null;
                return false;
            }

            if (_netIdToEntity.TryGetValue(netId, out entity) && EntityManager.Exists(entity))
            {
                return true;
            }

            entity = Entity.Null;
            return false;
        }

        public ulong RegisterEntity(Entity entity) => RegisterEntity(entity, false);

        private ulong RegisterEntity(Entity entity, bool bulk)
        {
            if (entity == Entity.Null || !EntityManager.Exists(entity))
            {
                return 0;
            }

            if (_entityToNetId.TryGetValue(entity, out ulong existing))
            {
                return existing;
            }

            ulong id = _nextNetId++;
            _entityToNetId[entity] = id;
            _netIdToEntity[id] = entity;
            if (bulk) _kindWarmup.Add(entity);
            else _pendingKinds.Add(entity);
            return id;
        }

        public void RegisterWithExplicitId(Entity entity, ulong netId)
        {
            if (entity == Entity.Null || netId == 0 || !EntityManager.Exists(entity))
            {
                return;
            }

            // A decoration permutation can detach all previous bindings first.
            // The cached tree entry still knows the ID that must be subtracted.
            ForgetKind(entity);
            if (_entityToNetId.TryGetValue(entity, out ulong oldId))
            {
                _netIdToEntity.Remove(oldId);
            }

            if (_netIdToEntity.TryGetValue(netId, out Entity oldEntity))
            {
                _entityToNetId.Remove(oldEntity);
                ForgetKind(oldEntity);
            }

            _entityToNetId[entity] = netId;
            _netIdToEntity[netId] = entity;
            _pendingKinds.Add(entity);
            if (netId >= _nextNetId)
            {
                _nextNetId = netId + 1;
            }
        }

        public void PurgeDestroyed()
        {
            List<Entity> stale = null;
            foreach (KeyValuePair<Entity, ulong> kv in _entityToNetId)
            {
                if (!EntityManager.Exists(kv.Key) || EntityManager.HasComponent<Deleted>(kv.Key))
                {
                    stale ??= new List<Entity>();
                    stale.Add(kv.Key);
                }
            }

            if (stale == null)
            {
                return;
            }

            foreach (Entity e in stale) RemoveBinding(e);
        }

        private void ForgetKind(Entity e)
        {
            if (!_entityKind.Remove(e)) _trees.Remove(e);
        }

        internal void MarkMoved(Entity entity)
        {
            if (!_trees.Contains(entity)) return;
            ForgetKind(entity);
            _pendingKinds.Add(entity);
        }

        private void RemoveBinding(Entity e)
        {
            if (!_entityToNetId.TryGetValue(e, out ulong id)) return;
            _entityToNetId.Remove(e);
            _netIdToEntity.Remove(id);
            ForgetKind(e);
        }

        private void PurgeMarkedDeletedFast()
        {
            if (_deletedQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            using NativeArray<Entity> deleted = _deletedQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < deleted.Length; i++) RemoveBinding(deleted[i]);
        }

        private byte ClassifyEntity(Entity e)
        {
            byte kind = 0;
            if (EntityManager.HasComponent<Game.Net.Node>(e)) kind |= KindNode;
            if (EntityManager.HasComponent<Edge>(e)) kind |= KindEdge;
            if (EntityManager.HasComponent<Building>(e)) kind |= KindBuilding;
            if (EntityManager.HasComponent<Block>(e)) kind |= KindBlock;
            if (EntityManager.HasComponent<Area>(e)) kind |= KindArea;
            if (EntityManager.HasComponent<Route>(e)) kind |= KindRoute;
            if (EntityManager.HasComponent<Tree>(e)) kind |= KindTree;
            return kind;
        }

        private void ReserveKindCache()
        {
            // Pay for the dictionary we already need during initial loading, rather
            // than repeatedly copying it as it doubles during interactive frames.
            if (WarmingKinds) _trees.Reserve(Math.Min(RegisteredCount, EntityKindWarmup.Limit));
        }

        // Reuse read-only lookups within one warmup slice or checksum. Never
        // retain them across a structural change or complete jobs per tree.
        private struct TreeComponents
        {
            public bool Ready;
            public ComponentLookup<Transform> Transforms;
            public ComponentLookup<PrefabRef> Prefabs;
            public ComponentLookup<Owner> Owners;
        }

        private void PrepareTreeComponents(ref TreeComponents trees)
        {
            if (trees.Ready) return;
            EntityManager.CompleteDependencyBeforeRO<Transform>();
            EntityManager.CompleteDependencyBeforeRO<PrefabRef>();
            EntityManager.CompleteDependencyBeforeRO<Owner>();
            trees.Transforms = GetComponentLookup<Transform>(true);
            trees.Prefabs = GetComponentLookup<PrefabRef>(true);
            trees.Owners = GetComponentLookup<Owner>(true);
            trees.Ready = true;
        }

        private ulong GetCachedPrefabHash(Entity prefab)
        {
            if (prefab == Entity.Null) return 0;
            if (_prefabHashCache.TryGetValue(prefab, out ulong cached)) return cached;
            ulong hash = SectorPrecision.PrefabHash(_prefabTable.GetPrefabDebugName(prefab));
            _prefabHashCache[prefab] = hash;
            return hash;
        }

        private ulong TreeFingerprint(Entity e, ulong id, ref TreeComponents trees)
        {
            float3 p = trees.Transforms.TryGetComponent(e, out var transform)
                ? transform.m_Position : GetEntityPosition(e);
            ulong prefab = trees.Prefabs.TryGetComponent(e, out var reference)
                ? GetCachedPrefabHash(reference.m_Prefab) : 0;
            return SectorPrecision.TreeFingerprint(id, prefab, p.x, p.z);
        }

        private void CacheKind(Entity e, ulong id, byte kind, ref TreeComponents trees)
        {
            if (kind == KindTree)
            {
                PrepareTreeComponents(ref trees);
                if (!trees.Owners.HasComponent(e))
                {
                    if (_trees.Count == 0) _trees.Checked(EntityManager.GetComponentOrderVersion<Tree>());
                    _trees.Add(e, id, TreeFingerprint(e, id, ref trees));
                    return;
                }
            }
            _entityKind.Add(e, kind);
        }

        internal void WarmEntityKinds(int frame)
        {
            if (!_kindWarmup.BeginFrame(frame)) return;
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3 / 2000;
            EntityArchetype previous = default;
            TreeComponents trees = default;
            bool haveKind = false;
            byte kind = 0;
            // The simulation may tick several times per rendered frame. Never carry
            // chunk handles between ticks, and only inspect live registered entities.
            for (int i = 0; i < 8192 && WarmingKinds; i++)
            {
                if ((i & 31) == 0 && Stopwatch.GetTimestamp() >= deadline) break;
                Entity e = _kindWarmup.Take();
                if (!_entityToNetId.TryGetValue(e, out var id) || _entityKind.ContainsKey(e) || _trees.Contains(e) ||
                    !EntityManager.Exists(e) || EntityManager.HasComponent<Deleted>(e) ||
                    EntityManager.HasComponent<Temp>(e)) continue;
                // Classification depends solely on component presence. Adjacent trees
                // typically share the same archetype, including all seven tests.
                EntityArchetype archetype = EntityManager.GetChunk(e).Archetype;
                if (!haveKind || !archetype.Equals(previous))
                {
                    kind = ClassifyEntity(e);
                    previous = archetype;
                    haveKind = true;
                }
                CacheKind(e, id, kind, ref trees);
            }
        }

        /// <summary>
        ///     Scans all persistent world entities and deterministically assigns NetIds to any
        ///     that are not yet tracked. Called on the host before saving the world for a joining client.
        /// </summary>
        public int EnsureAllPersistentEntitiesRegistered()
        {
            PurgeDestroyed();
            int added = 0;

            using NativeArray<Entity> entities = _persistentQuery.ToEntityArray(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                Entity e = entities[i];
                if (!_entityToNetId.ContainsKey(e))
                {
                    RegisterEntity(e, entities.Length >= EntityKindWarmup.Threshold);
                    added++;
                }
            }

            if (added > 0)
            {
                ReserveKindCache();
                Log.Info($"[NetRegistry] Registered {added} persistent entities (total={_entityToNetId.Count}, nextId={_nextNetId}).");
            }

            return added;
        }

        // Called before the game's normal cleanup. Visit only this frame's deletes and
        // creations here. Saves and checksums already remove any older stale entries.
        public List<(Entity entity, string key)> CollectCreated() => CollectCreated(null);

        internal List<(Entity entity, string key)> CollectCreated(
            List<CS2M.Commands.Data.Tools.EntityNetIdBinding> owners)
        {
            PurgeMarkedDeletedFast();
            using NativeArray<Entity> entities = _createdQuery.ToEntityArray(Allocator.Temp);
            var results = new List<(Entity entity, string key)>(entities.Length);
            HashSet<ulong> ids = null;
            if (owners != null && entities.Length > 0)
            {
                ids = new HashSet<ulong>();
                foreach (var owner in owners) ids.Add(owner.NetId);
            }
            for (int i = 0; i < entities.Length; i++)
            {
                Entity e = entities[i];
                // Never attach unrelated creations from simulation to a direct edit.
                if (ids != null && (_entityToNetId.ContainsKey(e) || !OwnedBy(e, ids))) continue;
                results.Add((e, BuildCanonicalSortKey(e)));
            }
            ToolBindingMatcher.RefineDuplicates(results, Describe);
            return results;
        }

        private bool OwnedBy(Entity entity, HashSet<ulong> owners)
        {
            for (int depth = 0; depth < 8 && EntityManager.HasComponent<Owner>(entity); depth++)
            {
                entity = EntityManager.GetComponentData<Owner>(entity).m_Owner;
                if (!EntityManager.Exists(entity)) return false;
                if (TryGetNetId(entity, out ulong id) && owners.Contains(id)) return true;
            }
            return false;
        }

        internal string Describe(Entity e) => ToolEntityIdentity.Describe(EntityManager, e, _prefabTable);

        internal string SelectionDetail(Entity entity) => EntityManager.HasComponent<Game.Routes.TransportLine>(entity)
            ? DistrictDeletePatch.Detail(EntityManager, this, entity, CS2M.Commands.Data.Tools.AreaRemoval.TransportLine)
            : Describe(entity);

        public string GetCanonicalKey(Entity e)
        {
            return BuildCanonicalSortKey(e);
        }

        private string BuildCanonicalSortKey(Entity e)
        {
            string prefabName = string.Empty;
            if (EntityManager.HasComponent<PrefabRef>(e))
            {
                PrefabRef prefabRef = EntityManager.GetComponentData<PrefabRef>(e);
                prefabName = _prefabTable.GetPrefabDebugName(prefabRef.m_Prefab);
            }

            float3 pos = GetEntityPosition(e);
            int qx = (int)math.round(pos.x * 100f);
            int qy = (int)math.round(pos.y * 100f);
            int qz = (int)math.round(pos.z * 100f);
            // A node, a segment and a lane-side object can share a prefab and center.
            // Use geometry to distinguish coincident objects before trying nearby positions.
            string shape = string.Empty;
            if (EntityManager.HasComponent<Block>(e))
            {
                var block = EntityManager.GetComponentData<Block>(e);
                shape = FormattableString.Invariant($"z{block.m_Size.x},{block.m_Size.y},{(int)math.round(block.m_Direction.x * 10)},{(int)math.round(block.m_Direction.y * 10)}");
            }
            else if (EntityManager.HasComponent<Edge>(e) && EntityManager.HasComponent<Game.Net.Curve>(e))
            {
                var curve = EntityManager.GetComponentData<Game.Net.Curve>(e).m_Bezier;
                float3 d = curve.d - curve.a;
                shape = FormattableString.Invariant($"e{(int)math.round(d.x)},{(int)math.round(d.z)}");
            }
            else if (EntityManager.HasComponent<Transform>(e))
            {
                float3 forward = math.forward(EntityManager.GetComponentData<Transform>(e).m_Rotation);
                shape = FormattableString.Invariant($"t{(int)math.round(forward.x * 10)},{(int)math.round(forward.z * 10)}");
            }
            byte kind = ClassifyEntity(e);
            return ToolBindingMatcher.PositionKey($"{kind}|{shape}|{prefabName}", qx, qy, qz);
        }

        private float3 GetEntityPosition(Entity e)
        {
            if (EntityManager.HasComponent<Transform>(e))
            {
                return EntityManager.GetComponentData<Transform>(e).m_Position;
            }

            if (EntityManager.HasComponent<Game.Net.Node>(e))
            {
                return EntityManager.GetComponentData<Game.Net.Node>(e).m_Position;
            }

            if (EntityManager.HasComponent<Edge>(e))
            {
                Edge edge = EntityManager.GetComponentData<Edge>(e);
                float3 a = EntityManager.HasComponent<Game.Net.Node>(edge.m_Start)
                    ? EntityManager.GetComponentData<Game.Net.Node>(edge.m_Start).m_Position
                    : float3.zero;
                float3 b = EntityManager.HasComponent<Game.Net.Node>(edge.m_End)
                    ? EntityManager.GetComponentData<Game.Net.Node>(edge.m_End).m_Position
                    : float3.zero;
                return (a + b) * 0.5f;
            }

            if (EntityManager.HasComponent<Block>(e))
            {
                return EntityManager.GetComponentData<Block>(e).m_Position;
            }

            if (EntityManager.HasComponent<Position>(e))
            {
                return EntityManager.GetComponentData<Position>(e).m_Position;
            }

            if (EntityManager.HasBuffer<Game.Areas.Node>(e))
            {
                var center = new AreaVertexMean();
                foreach (var node in EntityManager.GetBuffer<Game.Areas.Node>(e, true))
                    center.Add(node.m_Position);
                return center.Value;
            }

            return float3.zero;
        }

        private static ulong SplitMix64(ulong x) => SectorPrecision.Mix(x);

        private int _lastChecksumSession = -1;

        private int PrepareChecksum(out int checkedTrees, out TreeComponents trees)
        {
            trees = default;
            checkedTrees = 0;
            _kindWarmup.Reset();
            PurgeMarkedDeletedFast();
            int classified = 0;
            foreach (var e in _pendingKinds)
            {
                if (!_entityToNetId.TryGetValue(e, out var id) || _entityKind.ContainsKey(e) || _trees.Contains(e))
                    continue;
                if (!EntityManager.Exists(e)) { RemoveBinding(e); continue; }
                CacheKind(e, id, ClassifyEntity(e), ref trees);
                ++classified;
            }
            _pendingKinds.Clear();

            // An early sample can interrupt warmup, and very large registries can
            // exceed its limit. Classify every remaining binding before publishing.
            if (_entityKind.Count + _trees.Count != RegisteredCount)
            {
                List<Entity> stale = null;
                foreach (var pair in _entityToNetId)
                {
                    if (_entityKind.ContainsKey(pair.Key) || _trees.Contains(pair.Key)) continue;
                    if (!EntityManager.Exists(pair.Key))
                    {
                        (stale ??= new List<Entity>()).Add(pair.Key);
                        continue;
                    }
                    CacheKind(pair.Key, pair.Value, ClassifyEntity(pair.Key), ref trees);
                    ++classified;
                }
                if (stale != null) foreach (var e in stale) RemoveBinding(e);
            }

            // Unity advances this version when an entity enters or leaves a
            // Tree archetype, including destruction without a visible Deleted
            // frame. On a change, check the exact entity handles (index+version).
            int version = EntityManager.GetComponentOrderVersion<Tree>();
            if (_trees.Count != 0 && _trees.NeedsCheck(version))
            {
                checkedTrees = _trees.Count;
                var lookup = GetComponentLookup<Tree>(true);
                for (int i = _trees.Count - 1; i >= 0; --i)
                {
                    Entity e = _trees[i];
                    if (lookup.HasComponent(e, out bool exists)) continue;
                    if (!exists) { RemoveBinding(e); continue; }
                    _trees.Remove(e);
                    CacheKind(e, _entityToNetId[e], ClassifyEntity(e), ref trees);
                    ++classified;
                }
                _trees.Checked(version);
            }
            return classified;
        }

        public WorldChecksumReport ComputeWorldChecksum()
        {
            bool first = _lastChecksumSession != ToolSyncState.Session;
            if (first)
            {
                _lastChecksumSession = ToolSyncState.Session;
                Log.Info($"[SyncPerf] Starting first world checksum, entities={RegisteredCount}.");
            }
            long started = Stopwatch.GetTimestamp();
            int classified = PrepareChecksum(out int checkedTrees, out var treeComponents);
            Sectors.Begin();

            int roadNodes = 0;
            int roadEdges = 0;
            int buildings = 0;
            int zoneBlocks = 0;
            int areas = 0;
            int routes = 0;
            int trees = _trees.Count;

            ulong xorAcc = _trees.Xor;
            ulong sumAcc = _trees.Sum;
            ZoneCellHashes zones = null;
            List<Entity> stale = null;

            foreach (var kv in _entityKind)
            {
                Entity e = kv.Key;
                byte kind = kv.Value;

                if (!EntityManager.Exists(e))
                {
                    stale ??= new List<Entity>();
                    stale.Add(e);
                    continue;
                }

                ulong netId = _entityToNetId[e];
                if (kind == KindTree)
                {
                    ++trees;
                    PrepareTreeComponents(ref treeComponents);
                    ulong treeHash = TreeFingerprint(e, netId, ref treeComponents);
                    Sectors.Put(netId, treeHash);
                    xorAcc ^= treeHash;
                    sumAcc = unchecked(sumAcc + treeHash);
                    continue;
                }

                if ((kind & KindNode) != 0) roadNodes++;
                if ((kind & KindEdge) != 0) roadEdges++;
                if ((kind & KindBuilding) != 0) buildings++;
                if ((kind & KindBlock) != 0) zoneBlocks++;
                if ((kind & KindArea) != 0) areas++;
                if ((kind & KindRoute) != 0) routes++;
                if ((kind & KindTree) != 0) trees++;

                ulong eh = SplitMix64(netId);
                if (EntityManager.HasComponent<PrefabRef>(e))
                {
                    eh = SplitMix64(eh ^ GetCachedPrefabHash(EntityManager.GetComponentData<PrefabRef>(e).m_Prefab));
                }
                float3 pos = GetEntityPosition(e);
                eh = SplitMix64(eh ^ (ulong)(long)math.round(pos.x * 10f));
                eh = SplitMix64(eh ^ (ulong)(long)math.round(pos.y * 10f));
                eh = SplitMix64(eh ^ (ulong)(long)math.round(pos.z * 10f));
                eh = HashRoad(e, kind, eh);
                if ((kind & (KindBlock | KindRoute | KindArea | KindEdge | KindNode)) != 0)
                    eh = SectorPrecision.WithContent(eh, SectorContent(e, kind, ref zones));

                Sectors.Put(netId, eh);
                xorAcc ^= eh;
                unchecked { sumAcc += eh; }
            }

            if (stale != null) foreach (var e in stale) RemoveBinding(e);

            ulong hash = SplitMix64(xorAcc ^ SplitMix64(sumAcc ^ (ulong)_entityToNetId.Count));

            int money = 0;
            if (_citySystem != null && _citySystem.City != Entity.Null &&
                EntityManager.HasComponent<PlayerMoney>(_citySystem.City))
            {
                money = EntityManager.GetComponentData<PlayerMoney>(_citySystem.City).money;
            }

            uint frame = _simulationSystem?.frameIndex ?? 0u;

            double elapsed = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
            if (first || elapsed > 15d)
                Log.Info($"[SyncPerf] ComputeWorldChecksum entities={RegisteredCount} cachedTrees={_trees.Count} checkedTrees={checkedTrees} classified={classified} elapsed={elapsed:F1}ms");

            return new WorldChecksumReport(
                _entityToNetId.Count,
                roadNodes,
                roadEdges,
                buildings,
                zoneBlocks,
                areas,
                routes,
                trees,
                money,
                frame,
                hash);
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            PurgeDestroyed();
            writer.Write(SerializationVersion);
            writer.Write(_nextNetId);
            writer.Write(_entityToNetId.Count);

            foreach (KeyValuePair<Entity, ulong> kv in _entityToNetId)
            {
                writer.Write(kv.Value);
                writer.Write(kv.Key);
            }

            SnapshotWritten?.Invoke();
            Log.Debug($"[NetRegistry] Serialized {_entityToNetId.Count} entities (nextId={_nextNetId}).");
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            _kindWarmup.Reset();
            _pendingKinds.Clear();
            _trees.Reset();
            _entityToNetId.Clear();
            _netIdToEntity.Clear();
            _entityKind.Clear();
            _prefabHashCache.Clear();
            _prefabTable?.ClearCache();

            reader.Read(out int version);
            if (version != SerializationVersion)
            {
                Log.Warn($"[NetRegistry] Unexpected serialization version {version}; resetting registry.");
                _nextNetId = 1;
                return;
            }

            reader.Read(out ulong nextNetId);
            _nextNetId = Math.Max(1UL, nextNetId);

            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out ulong netId);
                reader.Read(out Entity entity);
                if (netId != 0 && entity != Entity.Null)
                {
                    _entityToNetId[entity] = netId;
                    _netIdToEntity[netId] = entity;
                    if (count >= EntityKindWarmup.Threshold) _kindWarmup.Add(entity);
                }
            }

            ReserveKindCache();
            Log.Info($"[NetRegistry] Deserialized {_entityToNetId.Count}/{count} entities (nextId={_nextNetId}).");
        }

        public List<ulong> GetRecentEdgeNetIds(int max)
        {
            var ids = new List<ulong>();
            foreach (KeyValuePair<ulong, Entity> kv in _netIdToEntity)
            {
                if (EntityManager.Exists(kv.Value) && EntityManager.HasComponent<Edge>(kv.Value))
                {
                    ids.Add(kv.Key);
                }
            }
            ids.Sort((a, b) => b.CompareTo(a));
            if (ids.Count > max)
            {
                ids.RemoveRange(max, ids.Count - max);
            }
            return ids;
        }

        public void SetDefaults(Context context)
        {
            _kindWarmup.Reset();
            _pendingKinds.Clear();
            _trees.Reset();
            _entityToNetId.Clear();
            _netIdToEntity.Clear();
            _entityKind.Clear();
            _prefabHashCache.Clear();
            _nextNetId = 1;
            _prefabTable?.ClearCache();
        }
    }
}
