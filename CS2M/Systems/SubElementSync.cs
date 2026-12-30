using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace CS2M.Systems
{
    public enum SubElementGroup : byte { None, Selected, Trees, Plants, Brands, Lights, Quantities }

    // OriginalNetId is the owner. Fences are utility lanes without persistent
    // network IDs. Only a unique owner-relative prefab and curve can select one.
    public sealed class SubElementEdit
    {
        public bool Reset { get; set; }
        public SubElementGroup Suppress { get; set; }
        public ulong[] Targets { get; set; }
        public string[] Fences { get; set; }
        public byte[] State { get; set; }
    }

    internal static class SubElementSync
    {
        internal const string Tool = "Better Bulldozer";
        internal const int MaxRecords = 4096;
        private const int MaxLinks = DirectEdits.Limit * 3;
        private const string Changed = "Changed Better Bulldozer selection";

        internal static string Validate(ToolActionCommand cmd)
        {
            if (cmd?.EditKind != DirectEditKind.SubElement || cmd.ToolName != Tool || !cmd.AwaitHost ||
                cmd.Removal != AreaRemoval.None || cmd.Definitions?.Count != 1 || cmd.References == null ||
                cmd.References.Count is 0 or > MaxLinks) return "Invalid sub-element action";
            var d = cmd.Definitions[0];
            var edit = d?.SubElement;
            if (edit?.State?.Length != 32 || edit.Targets == null || edit.Fences == null ||
                d.OriginalNetId == 0 || d.Move != null || d.Property != null || d.Document != null ||
                d.OptionChange != null || d.Prefab != null || d.ObjectDef != null || d.RandomSeed != 0 ||
                d.Flags != 0 || (byte)edit.Suppress > (byte)SubElementGroup.Quantities ||
                edit.Targets.Length > DirectEdits.Limit || edit.Fences.Length > DirectEdits.Limit - edit.Targets.Length)
                return "Invalid sub-element selection";
            if (edit.Reset != (edit.Targets.Length == 0 && edit.Fences.Length == 0) ||
                edit.Reset && edit.Suppress != SubElementGroup.None ||
                edit.Fences.Length > 0 && (edit.Targets.Length > 0 || (byte)edit.Suppress > (byte)SubElementGroup.Selected))
                return "Invalid sub-element mode";
            var proofs = new HashSet<ulong>();
            foreach (var proof in cmd.References)
                if (proof == null || proof.NetId == 0 || !proofs.Add(proof.NetId) ||
                    string.IsNullOrWhiteSpace(proof.CanonicalKey) ||
                    (proof.Witness == null ? proof.Detail == null : proof.Detail != null || !RoadWitness.IsValid(proof.Witness)))
                    return "Invalid sub-element reference";
            if (!proofs.Remove(d.OriginalNetId) || edit.Targets.Any(id => !proofs.Remove(id)))
                return "Missing or duplicate sub-element binding";
            var lanes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var lane in edit.Fences)
                if (!ValidPath(lane) || !lanes.Add(lane)) return "Invalid or duplicate fence path";
            return null;
        }

        private static bool ValidPath(string lane)
        {
            if (lane?.Length != 44 || lane[43] != '=') return false;
            try
            {
                var bytes = Convert.FromBase64String(lane);
                return bytes.Length == 32 && Convert.ToBase64String(bytes) == lane;
            }
            catch (FormatException) { return false; }
        }

        internal static string Request(World world, Entity owner, bool reset, Entity[] selected, Entity[] suppressed)
        {
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var plan = new Plan(registry, owner, reset);
            var edit = plan.Capture(selected, suppressed);
            var definition = new SerializedToolDefinition { OriginalNetId = plan.OwnerId, SubElement = edit };
            var cmd = ToolSyncState.LocalAction(Tool, new List<SerializedToolDefinition> { definition }, awaitHost: true);
            cmd.EditKind = DirectEditKind.SubElement;
            cmd.References.AddRange(plan.Proofs.Values);
            return DirectEdits.Submit(cmd);
        }

        internal static string Apply(ToolActionCommand cmd, NetworkEntityRegistrySystem registry)
        {
            var error = Validate(cmd);
            if (error != null) return error;
            var d = cmd.Definitions[0];
            if (registry == null || registry.World != World.DefaultGameObjectInjectionWorld ||
                !registry.TryGetEntity(d.OriginalNetId, out var owner)) return Changed;
            try
            {
                var plan = new Plan(registry, owner, d.SubElement.Reset);
                var current = plan.Resolve(d.SubElement);
                if (plan.OwnerId != d.OriginalNetId || !current.SequenceEqual(d.SubElement.State) ||
                    !Matches(cmd.References, plan.Proofs)) return Changed;
                plan.Commit();
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn($"[Better Bulldozer] Replay failed: {ex.GetBaseException().Message}");
                return Changed;
            }
        }

        internal static bool Matches(List<EntityNetIdBinding> expected, Dictionary<ulong, EntityNetIdBinding> actual)
        {
            if (expected.Count != actual.Count) return false;
            foreach (var proof in expected)
                if (!actual.TryGetValue(proof.NetId, out var now) || proof.CanonicalKey != now.CanonicalKey ||
                    proof.Detail != now.Detail || (proof.Witness == null ? now.Witness != null :
                        !RoadWitness.Matches(proof.Witness, now.Witness))) return false;
            return true;
        }

        internal static byte[] State(IEnumerable<string> parts)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            foreach (var part in parts.OrderBy(p => p, StringComparer.Ordinal)) writer.Write(part);
            writer.Flush();
            stream.Position = 0;
            using var hash = SHA256.Create();
            return hash.ComputeHash(stream);
        }

        private static void Require(bool valid)
        {
            if (!valid) throw new InvalidDataException(Changed);
        }

        private sealed class Plan
        {
            private readonly NetworkEntityRegistrySystem _registry;
            private readonly PrefabTableSystem _table;
            private readonly EntityManager _em;
            private readonly Entity _owner;
            private readonly bool _reset;
            private readonly IRemovalRecords _records;
            private readonly Entity[] _before;
            private readonly List<string> _state = new();
            private readonly HashSet<Entity> _delete = new(), _update = new(), _prefabs = new();
            private readonly Dictionary<string, Entity> _fences = new(StringComparer.Ordinal);
            internal readonly Dictionary<ulong, EntityNetIdBinding> Proofs = new();
            internal readonly ulong OwnerId;

            internal Plan(NetworkEntityRegistrySystem registry, Entity owner, bool reset)
            {
                _registry = registry ?? throw new InvalidOperationException("Missing sub-element registry");
                _em = registry.EntityManager;
                _table = registry.World.GetExistingSystemManaged<PrefabTableSystem>();
                _records = SubElementPatches.Records ?? throw new InvalidOperationException("Missing removal records");
                _owner = owner;
                _reset = reset;
                OwnerId = Bind(owner);
                _before = _records.Read(_em, owner);
                Require(!reset || _before != null);
                _state.Add(FormattableString.Invariant($"owner/{OwnerId}/{reset}/{_before?.Length ?? -1}"));
                foreach (var record in _before ?? Array.Empty<Entity>())
                    _state.Add("before/" + Key(Prefab(record)));
                if (reset)
                {
                    _update.Add(owner);
                    var parent = Parent(owner);
                    if (parent != Entity.Null)
                    {
                        Require(parent != owner && Contains(parent, owner));
                        _state.Add("parent/" + Bind(parent).ToString("x16"));
                        _update.Add(parent);
                    }
                }
            }

            private bool Live(Entity e) => e != Entity.Null && _em.Exists(e) &&
                !_em.HasComponent<Temp>(e) && !_em.HasComponent<Deleted>(e);

            private Entity Parent(Entity e) => _em.HasComponent<Owner>(e) ?
                _em.GetComponentData<Owner>(e).m_Owner : Entity.Null;

            private Entity Prefab(Entity e)
            {
                Require(Live(e) && _em.HasComponent<PrefabRef>(e));
                var prefab = _em.GetComponentData<PrefabRef>(e).m_Prefab;
                Require(Live(prefab));
                return prefab;
            }

            private string Key(Entity prefab)
            {
                Require(_table.TryGetPrefabKey(prefab, out var key) && key.IsValid &&
                    _table.TryResolvePrefab(key, out var back) && back == prefab);
                return key.ToString();
            }

            private ulong Bind(Entity e)
            {
                Require(Live(e) && _em.HasComponent<PrefabRef>(e));
                Require(_registry.TryGetNetId(e, out var id) && id != 0 &&
                    _registry.TryGetEntity(id, out var back) && back == e);
                if (Proofs.ContainsKey(id)) return id;
                Require(Proofs.Count < MaxLinks);
                bool network = _em.HasComponent<Edge>(e) || _em.HasComponent<Node>(e);
                var witness = network ? RoadWitness.Capture(_registry, e) : null;
                Require(!network || RoadWitness.IsValid(witness));
                Proofs.Add(id, new EntityNetIdBinding
                {
                    NetId = id, CanonicalKey = _registry.GetCanonicalKey(e), Witness = witness,
                    Detail = network ? null : _registry.SelectionDetail(e)
                });
                return id;
            }

            // DynamicBuffer's explicit IEnumerable<T> throws in this Entities
            // build, so access through the concrete buffer, never through LINQ.
            private bool Unique<T>(Entity parent, Entity e, Func<T, Entity> child) where T : unmanaged, IBufferElementData
            {
                if (!_em.HasBuffer<T>(parent)) return false;
                var buffer = _em.GetBuffer<T>(parent, true);
                if (buffer.Length > MaxRecords) return false;
                bool found = false;
                foreach (var item in buffer)
                {
                    if (child(item) != e) continue;
                    if (found) return false;
                    found = true;
                }
                return found;
            }

            private bool Contains(Entity parent, Entity e)
            {
                if (!Live(parent) || !Live(e) || parent == e || Parent(e) != parent) return false;
                if (_em.HasComponent<Edge>(e) || _em.HasComponent<Node>(e))
                    return Unique<SubNet>(parent, e, s => s.m_SubNet);
                if (_em.HasComponent<Game.Areas.Area>(e))
                    return Unique<Game.Areas.SubArea>(parent, e, s => s.m_Area);
                return Unique<SubObject>(parent, e, s => s.m_SubObject);
            }

            internal SubElementEdit Capture(Entity[] selected, Entity[] suppressed)
            {
                var targets = new List<ulong>();
                var fences = new List<string>();
                var selection = new HashSet<Entity>(selected);
                Require(selection.Count <= DirectEdits.Limit && _reset == (selection.Count == 0));
                foreach (var e in selection)
                {
                    Require(Live(e) && Parent(e) == _owner);
                    if (_em.HasComponent<Lane>(e)) fences.Add(Fence(e));
                    else targets.Add(Bind(e));
                }
                var edit = new SubElementEdit { Reset = _reset, Targets = targets.ToArray(), Fences = fences.ToArray() };
                var requested = new HashSet<Entity>(suppressed);
                if (requested.Count > 0)
                {
                    var picked = new HashSet<Entity>(selection.Select(Prefab));
                    edit.Suppress = requested.SetEquals(picked) ? SubElementGroup.Selected : Group(picked.First());
                    Require(edit.Suppress != SubElementGroup.None);
                }
                edit.State = Resolve(edit);
                Require(requested.SetEquals(_prefabs));
                return edit;
            }

            internal byte[] Resolve(SubElementEdit edit)
            {
                if (_reset) return State(_state);
                var selected = new HashSet<Entity>();
                foreach (ulong id in edit.Targets)
                {
                    Require(_registry.TryGetEntity(id, out var e) && Contains(_owner, e) && Bind(e) == id && selected.Add(e));
                    Remove(e);
                }
                if (edit.Fences.Length > 0) SelectFences(edit.Fences, selected);
                Require(selected.Count > 0 && !_delete.Contains(_owner));
                if (edit.Suppress == SubElementGroup.Selected)
                    _prefabs.UnionWith(selected.Select(Prefab));
                else if (edit.Suppress != SubElementGroup.None)
                    SelectGroup(edit.Suppress, selected);
                Require((_before?.Length ?? 0) + _prefabs.Count <= MaxRecords);
                // RemoveRegeneratedSubelementPrefabsSystem may later remove
                // every matching child. Never let a partial selection silently
                // suppress unverified siblings sharing the same prefab.
                if (_prefabs.Count > 0)
                {
                    if (_em.HasBuffer<SubObject>(_owner))
                        foreach (var item in _em.GetBuffer<SubObject>(_owner, true))
                            CheckSuppression(item.m_SubObject, selected);
                    if (_em.HasBuffer<SubLane>(_owner))
                        foreach (var item in _em.GetBuffer<SubLane>(_owner, true))
                            CheckSuppression(item.m_SubLane, selected);
                }
                foreach (var prefab in _prefabs) _state.Add("suppress/" + Key(prefab));
                return State(_state);
            }

            private void CheckSuppression(Entity e, HashSet<Entity> selected)
            {
                if (Live(e) && _em.HasComponent<PrefabRef>(e) && _prefabs.Contains(Prefab(e)))
                    Require(selected.Contains(e));
            }

            private void SafeObject(Entity e)
            {
                Require(Live(e) && e != _owner && !_em.HasComponent<Overridden>(e) &&
                    !_em.HasComponent<Game.Buildings.Building>(e) &&
                    !_em.HasComponent<Game.Buildings.Extension>(e) && !_em.HasComponent<Game.Buildings.ServiceUpgrade>(e) &&
                    !_em.HasComponent<Game.Areas.Extractor>(e) && !_em.HasComponent<Node>(e));
            }

            private void Remove(Entity e)
            {
                SafeObject(e);
                var prefab = Prefab(e);
                var id = Bind(e);
                // The native tool promotes this selection to deletion of the
                // container itself. A child request must never delete its owner.
                Require(!_em.HasComponent<EditorContainer>(_owner) || !_em.HasBuffer<SubLane>(_owner) ||
                    _em.GetBuffer<SubLane>(_owner, true).Length != 1);
                if (_em.HasComponent<Edge>(e))
                {
                    Require(_em.HasComponent<Game.Prefabs.PathwayData>(prefab) ||
                        _em.HasComponent<Game.Prefabs.FenceData>(prefab));
                    Require(!_em.HasBuffer<ConnectedNode>(e) || _em.GetBuffer<ConnectedNode>(e, true).Length == 0);
                    var edge = _em.GetComponentData<Edge>(e);
                    Require(edge.m_Start != edge.m_End);
                    Endpoint(e, edge.m_Start);
                    Endpoint(e, edge.m_End);
                    _state.Add("path/" + id.ToString("x16"));
                }
                else if (_em.HasComponent<Game.Areas.Area>(e))
                {
                    Require(_em.HasComponent<Game.Prefabs.SurfaceData>(prefab));
                    _state.Add("surface/" + id.ToString("x16"));
                }
                else
                {
                    Require((_em.HasComponent<Static>(e) || _em.HasComponent<Tree>(e)) && _em.HasComponent<Transform>(e));
                    _state.Add("object/" + id.ToString("x16"));
                }
                Require(_delete.Add(e));
                if (!_em.HasBuffer<SubObject>(e)) return;
                var children = _em.GetBuffer<SubObject>(e, true);
                Require(children.Length <= DirectEdits.Limit);
                foreach (var child in children)
                {
                    var item = child.m_SubObject;
                    if (item == Entity.Null) continue;
                    SafeObject(item);
                    Require(Parent(item) == e && (_em.HasComponent<Static>(item) || _em.HasComponent<Tree>(item)) &&
                        !_em.HasComponent<Edge>(item) &&
                        !_em.HasComponent<Game.Areas.Area>(item) && _delete.Add(item));
                    _state.Add(FormattableString.Invariant($"child/{id}/{Bind(item)}"));
                }
            }

            private void Endpoint(Entity path, Entity node)
            {
                Require(node != _owner && Live(node) && _em.HasComponent<Node>(node) && _em.HasBuffer<ConnectedEdge>(node));
                var id = Bind(node);
                var edges = _em.GetBuffer<ConnectedEdge>(node, true);
                Require(edges.Length is > 0 and <= DirectEdits.Limit && Unique<ConnectedEdge>(node, path, c => c.m_Edge));
                if (edges.Length == 1)
                {
                    var parent = Parent(node);
                    Require(parent == Entity.Null || parent == _owner && Contains(parent, node));
                    Require(!_em.HasBuffer<SubObject>(node) || _em.GetBuffer<SubObject>(node, true).Length == 0);
                    Require(_delete.Add(node));
                    _state.Add("terminal/" + id.ToString("x16"));
                    return;
                }
                _update.Add(node);
                foreach (var link in edges)
                {
                    var other = link.m_Edge;
                    if (other == path) continue;
                    Require(Live(other) && _em.HasComponent<Edge>(other));
                    var edge = _em.GetComponentData<Edge>(other);
                    Require(edge.m_Start == node || edge.m_End == node);
                    _state.Add(FormattableString.Invariant($"join/{id}/{Bind(other)}/{Bind(edge.m_Start)}/{Bind(edge.m_End)}"));
                    _update.Add(other);
                    _update.Add(edge.m_Start);
                    _update.Add(edge.m_End);
                }
            }

            private string Fence(Entity e)
            {
                var prefab = Prefab(e);
                Require(_em.HasComponent<Lane>(e) && _em.HasComponent<Curve>(e) &&
                    _em.HasComponent<Game.Prefabs.UtilityLaneData>(prefab) &&
                    _em.GetComponentData<Game.Prefabs.UtilityLaneData>(prefab).m_UtilityTypes == UtilityTypes.Fence);
                string Point(float3 p)
                {
                    Require(math.all(math.abs(p) < 100000f));
                    var v = (int3)math.round(p * 100f);
                    return FormattableString.Invariant($"{v.x},{v.y},{v.z}");
                }
                var curve = _em.GetComponentData<Curve>(e).m_Bezier;
                return Convert.ToBase64String(State(new[] { Key(prefab), "a/" + Point(curve.a),
                    "b/" + Point(curve.b), "c/" + Point(curve.c), "d/" + Point(curve.d) }));
            }

            private void SelectFences(string[] paths, HashSet<Entity> selected)
            {
                Require(_em.HasBuffer<SubLane>(_owner));
                var lanes = _em.GetBuffer<SubLane>(_owner, true);
                Require(lanes.Length <= MaxRecords && (lanes.Length != 1 || !_em.HasComponent<EditorContainer>(_owner)));
                foreach (var link in lanes)
                {
                    var e = link.m_SubLane;
                    if (!Live(e) || Parent(e) != _owner || !_em.HasComponent<PrefabRef>(e)) continue;
                    var prefab = Prefab(e);
                    if (!_em.HasComponent<Game.Prefabs.UtilityLaneData>(prefab) ||
                        _em.GetComponentData<Game.Prefabs.UtilityLaneData>(prefab).m_UtilityTypes != UtilityTypes.Fence) continue;
                    string key = Fence(e);
                    _fences[key] = _fences.ContainsKey(key) ? Entity.Null : e;
                }
                foreach (var key in paths)
                {
                    Require(_fences.TryGetValue(key, out var e) && e != Entity.Null && selected.Add(e));
                    SafeObject(e);
                    Require(!_em.HasComponent<Edge>(e) && !_em.HasBuffer<SubObject>(e) && _delete.Add(e));
                    _state.Add("fence/" + key);
                }
            }

            private SubElementGroup Group(Entity prefab)
            {
                if (_em.HasComponent<Game.Prefabs.TreeData>(prefab)) return SubElementGroup.Trees;
                if (_em.HasComponent<Game.Prefabs.PlantData>(prefab)) return SubElementGroup.Plants;
                if (_em.HasComponent<Game.Prefabs.StreetLightData>(prefab)) return SubElementGroup.Lights;
                if (_em.HasComponent<Game.Prefabs.QuantityObjectData>(prefab)) return SubElementGroup.Quantities;
                if (_em.HasComponent<Game.Prefabs.BrandObjectData>(prefab)) return SubElementGroup.Brands;
                return SubElementGroup.None;
            }

            // Similar-item mode persists every prefab in the mod's local query,
            // including species that are currently absent from this building.
            private void SelectGroup(SubElementGroup group, HashSet<Entity> selected)
            {
                Require(_em.HasBuffer<SubObject>(_owner) && selected.All(e => Group(Prefab(e)) == group));
                using var query = group switch
                {
                    SubElementGroup.Trees => _em.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.TreeData>()),
                    SubElementGroup.Plants => _em.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.PlantData>(),
                        ComponentType.Exclude<Game.Prefabs.TreeData>()),
                    SubElementGroup.Lights => _em.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.StreetLightData>()),
                    SubElementGroup.Quantities => _em.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.QuantityObjectData>()),
                    SubElementGroup.Brands => _em.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.BrandObjectData>()),
                    _ => throw new InvalidDataException(Changed)
                };
                Require(query.CalculateEntityCount() <= MaxRecords);
                using var matches = query.ToEntityArray(Allocator.Temp);
                foreach (var prefab in matches) _prefabs.Add(prefab);
                Require(selected.All(e => _prefabs.Contains(Prefab(e))));
            }

            internal void Commit()
            {
                var added = new List<Entity>();
                var deleted = new List<Entity>();
                var updated = new List<Entity>();
                bool changeRecords = _reset || _prefabs.Count > 0;
                try
                {
                    // Finish structural changes before taking a DynamicBuffer.
                    foreach (var prefab in _prefabs.OrderBy(Key, StringComparer.Ordinal))
                    {
                        var record = _em.CreateEntity();
                        added.Add(record);
                        _records.Initialize(_em, record, _owner);
                        _em.AddComponentData(record, new PrefabRef(prefab));
                    }
                    var result = _reset ? null : (_before ?? Array.Empty<Entity>()).Concat(added).ToArray();
                    if (changeRecords) _records.Write(_em, _owner, result);
                    foreach (var e in _update)
                        if (!_em.HasComponent<Updated>(e) && _em.AddComponent<Updated>(e)) updated.Add(e);
                    foreach (var e in _delete)
                    {
                        Require(_em.AddComponent<Deleted>(e));
                        deleted.Add(e);
                    }
                    Require(_delete.All(e => _em.HasComponent<Deleted>(e)) && _update.All(e => _em.HasComponent<Updated>(e)));
                    if (changeRecords)
                    {
                        var actual = _records.Read(_em, _owner);
                        Require(_reset ? actual == null : actual != null && actual.SequenceEqual(result) &&
                            _prefabs.SetEquals(added.Select(Prefab)));
                    }
                }
                catch
                {
                    foreach (var e in deleted) _em.RemoveComponent<Deleted>(e);
                    foreach (var e in updated) _em.RemoveComponent<Updated>(e);
                    if (changeRecords) _records.Write(_em, _owner, _before);
                    foreach (var e in added) _em.AddComponent<Deleted>(e);
                    throw;
                }
            }
        }
    }

    internal interface IRemovalRecords
    {
        Entity[] Read(EntityManager em, Entity owner);
        void Write(EntityManager em, Entity owner, Entity[] records);
        void Initialize(EntityManager em, Entity record, Entity owner);
    }

    // The game serializes these two mod-defined components. Never transfer local
    // record entities or substitute ordinary child ownership for OwnerRecord.
    internal sealed class RemovalRecords<TRecord, TItem> : IRemovalRecords
        where TRecord : unmanaged, IComponentData where TItem : unmanaged, IBufferElementData
    {
        private readonly FieldInfo _owner = typeof(TRecord).GetField("m_Owner");
        private readonly FieldInfo _record = typeof(TItem).GetField("m_RecordEntity");
        private readonly ConstructorInfo _newRecord = typeof(TRecord).GetConstructor(new[] { typeof(Entity) });
        private readonly ConstructorInfo _newItem = typeof(TItem).GetConstructor(new[] { typeof(Entity) });

        internal RemovalRecords()
        {
            if (_owner?.FieldType != typeof(Entity) || _record?.FieldType != typeof(Entity) ||
                _newRecord == null || _newItem == null) throw new NotSupportedException("Unsupported removal record");
        }

        public Entity[] Read(EntityManager em, Entity owner)
        {
            if (!em.HasBuffer<TItem>(owner)) return null;
            var buffer = em.GetBuffer<TItem>(owner, true);
            if (buffer.Length > SubElementSync.MaxRecords) throw new InvalidDataException("Too many removal records");
            var records = new Entity[buffer.Length];
            var seen = new HashSet<Entity>();
            for (int i = 0; i < records.Length; i++)
            {
                var record = (Entity)_record.GetValue(buffer[i]);
                if (record == owner || !seen.Add(record) || !em.Exists(record) || em.HasComponent<Deleted>(record) ||
                    !em.HasComponent<TRecord>(record) || (Entity)_owner.GetValue(em.GetComponentData<TRecord>(record)) != owner)
                    throw new InvalidDataException("Missing or reassigned removal record");
                records[i] = record;
            }
            return records;
        }

        public void Write(EntityManager em, Entity owner, Entity[] records)
        {
            if (records == null)
            {
                if (em.HasBuffer<TItem>(owner)) em.RemoveComponent<TItem>(owner);
                return;
            }
            var buffer = em.HasBuffer<TItem>(owner) ? em.GetBuffer<TItem>(owner) : em.AddBuffer<TItem>(owner);
            buffer.ResizeUninitialized(records.Length);
            for (int i = 0; i < records.Length; i++)
                buffer[i] = (TItem)_newItem.Invoke(new object[] { records[i] });
        }

        public void Initialize(EntityManager em, Entity record, Entity owner) =>
            em.AddComponentData(record, (TRecord)_newRecord.Invoke(new object[] { owner }));
    }
}
