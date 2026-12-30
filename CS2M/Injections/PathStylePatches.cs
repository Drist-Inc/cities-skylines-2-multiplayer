using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CS2M.API.Commands;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Systems;
using Game.Prefabs;
using HarmonyLib;
using Unity.Entities;

namespace CS2M.Injections
{
    // Paths Enhanced 1.4.2. One property includes both the style and group so
    // that a conflicting regroup also invalidates a pending connected edit.
    internal sealed class PathStylePatches : IToolAdapter
    {
        internal const string Schema = "paths.style.v1";
        private static Editor _editor;

        public string AssemblyName => "Paths Enhanced";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            if (_editor != null && ModChanges.IsRegistered(Schema)) return;
            _editor = null;
            var system = assembly.GetType("Automatic_Stairs.StairRenderSystem", true);
            var style = assembly.GetType("Automatic_Stairs.StairStyle", true);
            var group = assembly.GetType("Automatic_Stairs.StairGroup", true);
            var codec = Bind(style, group);
            var editor = new Editor(system, style, codec);
            var update = Method(system, "UpdateEditor", typeof(void), typeof(Entity));
            var connected = Method(system, "ChangeDesigns", typeof(int), typeof(HashSet<Entity>), typeof(Entity), typeof(bool));
            var revert = Method(system, "RevertConnectedDesigns", typeof(void), typeof(Entity));
            var toggle = Method(system, "ToggleGroup", typeof(void), typeof(Entity));
            HarmonyMethod Hook(string name) => new(typeof(PathStylePatches), name);
            hooks.Patch(connected, transpiler: Hook(nameof(RouteStyle)));
            hooks.Patch(revert, transpiler: Hook(nameof(RouteStyle)));
            hooks.Patch(toggle, prefix: Hook(nameof(ToggleGroup)));
            hooks.Patch(update, prefix: Hook(nameof(BeforeEditor)),
                postfix: Hook(nameof(AfterEditor)), transpiler: Hook(nameof(RouteStyle)));
            if (!ModChanges.Register(Schema, codec, ModPropertyTarget.Edge))
                throw new InvalidOperationException("Duplicate property");
            _editor = editor;
        }

        private static MethodInfo Method(Type type, string name, Type result, params Type[] args)
        {
            var method = AccessTools.DeclaredMethod(type, name, args);
            return method?.ReturnType == result && !method.IsStatic
                ? method : throw new MissingMethodException(type.FullName, name);
        }

        private static FieldInfo Field(Type type, string name, Type expected)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.DeclaredOnly |
                BindingFlags.Public | BindingFlags.NonPublic);
            return field?.FieldType == expected && !field.IsStatic
                ? field : throw new MissingFieldException(type.FullName, name);
        }

        // Keep the mod's own selection, undo, randomization and design logic.
        // Replace only the one style write in each of the three editor methods.
        private static IEnumerable<CodeInstruction> RouteStyle(IEnumerable<CodeInstruction> instructions,
            MethodBase original)
        {
            var style = original.DeclaringType.Assembly.GetType("Automatic_Stairs.StairStyle", true);
            return RouteWrites(instructions, style);
        }

        internal static IEnumerable<CodeInstruction> RouteWrites(IEnumerable<CodeInstruction> instructions, Type style)
        {
            var code = instructions.ToList();
            var writes = code.Where(c => c.opcode == OpCodes.Call && c.operand is MethodInfo m &&
                m.DeclaringType == typeof(EntityManager) && m.Name == nameof(EntityManager.SetComponentData) &&
                m.IsGenericMethod && m.GetGenericArguments().Single() == style && m.ReturnType == typeof(void) &&
                m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(Entity), style })).ToList();
            if (writes.Count != 1) throw new NotSupportedException("Unexpected stair style writes");
            writes[0].operand = AccessTools.DeclaredMethod(typeof(PathStylePatches), nameof(Record)).MakeGenericMethod(style);
            // Connected edits and undo compare the next style with this read.
            // Their baseline must include unconfirmed changes without writing ECS.
            foreach (var instruction in code)
            {
                if (instruction.opcode != OpCodes.Call || instruction.operand is not MethodInfo read ||
                    read.DeclaringType != typeof(EntityManager) || read.Name != nameof(EntityManager.GetComponentData) ||
                    !read.IsGenericMethod || read.ReturnType != style ||
                    !read.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(Entity) })) continue;
                instruction.operand = AccessTools.DeclaredMethod(typeof(PathStylePatches), nameof(Preview)).MakeGenericMethod(style);
            }
            return code;
        }

        private static bool Active => _editor != null && Command.IsMultiplayerActive;

        private static T Preview<T>(ref EntityManager em, Entity entity) where T : unmanaged, IComponentData =>
            Active && _editor.ProjectedStyle(entity) is T pending ? pending : em.GetComponentData<T>(entity);

        private static void Record<T>(ref EntityManager em, Entity entity, T style) where T : unmanaged, IComponentData
        {
            if (!Active) em.SetComponentData(entity, style);
            else _editor.Stage(em, entity, style, null);
        }

        private static bool ToggleGroup(ComponentSystemBase __instance, Entity __0)
        {
            if (!Active) return true;
            try { _editor.Toggle(__instance, __0); }
            catch (Exception ex) { _editor.Cancel(ex); }
            return false;
        }

        private static void BeforeEditor(ComponentSystemBase __instance, Entity __0)
        {
            if (!Active) return;
            try { _editor.Begin(__instance, __0); }
            catch (Exception ex) { _editor.Cancel(ex); }
        }

        private static void AfterEditor(ComponentSystemBase __instance)
        {
            if (!Active) return;
            try { _editor.Finish(__instance); }
            catch (Exception ex) { _editor.Cancel(ex); }
        }

        // At most one submitted gesture and one coalesced follow-up. The
        // follow-up is conditional on both a positive receipt and unchanged
        // state for every member, including group membership.
        internal sealed class StyleQueue
        {
            private readonly Dictionary<Entity, byte[]> _sent = new();
            private readonly Dictionary<Entity, (byte[] Before, byte[] After)> _waiting = new();
            private int _session;
            internal bool Empty => _sent.Count == 0 && _waiting.Count == 0;
            internal void Clear() { _sent.Clear(); _waiting.Clear(); }
            internal bool Check(int session)
            {
                if (_session == session) return false;
                bool discard = !Empty;
                Clear();
                _session = session;
                return discard;
            }

            internal byte[] Project(Entity target) => _waiting.TryGetValue(target, out var item)
                ? item.After : _sent.TryGetValue(target, out var value) ? value : null;

            internal bool Store(int session, Dictionary<Entity, byte[]> changes, Func<Entity, byte[]> read)
            {
                Check(session);
                var additions = new Dictionary<Entity, (byte[] Before, byte[] After)>();
                foreach (var pair in changes)
                {
                    if (!Valid(pair.Value)) return false;
                    if (Project(pair.Key)?.SequenceEqual(pair.Value) == true) continue;
                    var before = _waiting.TryGetValue(pair.Key, out var prior) ? prior.Before :
                        _sent.TryGetValue(pair.Key, out var sent) ? sent : read(pair.Key);
                    if (!Valid(before)) return false;
                    additions.Add(pair.Key, (before.ToArray(), pair.Value.ToArray()));
                }
                if (_waiting.Count + additions.Keys.Count(e => !_waiting.ContainsKey(e)) > ModChanges.MaxItems)
                    return false;
                foreach (var pair in additions) _waiting[pair.Key] = pair.Value;
                return true;
            }

            internal bool Flush(int session, bool busy, bool confirmed, Func<Entity, byte[]> read,
                Func<IReadOnlyList<(Entity Target, byte[] Value)>, bool> submit)
            {
                Check(session);
                if (busy || Empty) return true;
                if (_sent.Count != 0 && !confirmed)
                {
                    Clear();
                    return false;
                }
                _sent.Clear();
                var batch = new List<(Entity Target, byte[] Value)>();
                foreach (var pair in _waiting)
                {
                    var current = read(pair.Key);
                    if (current == null || !pair.Value.Before.SequenceEqual(current))
                    {
                        Clear();
                        return false;
                    }
                    if (!pair.Value.After.SequenceEqual(current)) batch.Add((pair.Key, pair.Value.After));
                }
                _waiting.Clear();
                if (batch.Count == 0) return true;
                if (!submit(batch)) return false;
                foreach (var item in batch) _sent.Add(item.Target, item.Value);
                return true;
            }
        }

        private sealed class Editor
        {
            private readonly Codec _codec;
            private readonly FieldInfo _editing, _selection, _panel, _edited, _dragSide;
            private readonly MethodInfo _canEdit, _refresh, _selectGroup, _groupSelected, _showSelection;
            private readonly Dictionary<Entity, byte[]> _changes = new();
            private readonly StyleQueue _queue = new();
            private ConstructionEvent _receipt;
            private Entity _selected;
            private bool _cancelled;

            internal Editor(Type system, Type style, Codec codec)
            {
                if (!typeof(ComponentSystemBase).IsAssignableFrom(system)) throw new NotSupportedException();
                _codec = codec;
                var panel = system.Assembly.GetType("Automatic_Stairs.StairPanel", true);
                _panel = Field(system, "m_Panel", panel);
                _edited = Field(panel, "Edited", style);
                _editing = Field(system, "m_Editing", typeof(Entity));
                _dragSide = Field(system, "m_DragSide", typeof(int));
                _selection = Field(system, "m_ConnectedSelection", typeof(HashSet<Entity>));
                _canEdit = Method(system, "CanEditDesign", typeof(bool), typeof(Entity), typeof(Entity));
                _refresh = Method(system, "RefreshDesigns", typeof(void), typeof(HashSet<Entity>), typeof(Entity));
                _selectGroup = Method(system, "SelectGroup", typeof(void), typeof(Entity), typeof(Entity));
                _groupSelected = Method(panel, "get_GroupSelected", typeof(bool));
                _showSelection = Method(panel, "ConnectedSelection", typeof(void), typeof(int), typeof(bool));
            }

            internal void Cancel(Exception ex)
            {
                _cancelled = true;
                Log.Warn($"[Paths] Cancelled stair edit: {ex.GetBaseException().Message}");
            }

            internal void Begin(ComponentSystemBase system, Entity prefab)
            {
                _changes.Clear();
                _cancelled = false;
                var em = system.EntityManager;
                var selected = (Entity)_editing.GetValue(system);
                if (_queue.Check(ToolSyncState.Session))
                {
                    _receipt = null;
                    if (_codec.Supported(em, selected))
                        _edited.SetValue(_panel.GetValue(system), _codec.Style(em, selected));
                }
                if (_queue.Project(selected) is { } projected)
                {
                    var panel = _panel.GetValue(system);
                    if (selected != _selected) _edited.SetValue(panel, _codec.DecodeStyle(projected));
                    // A -> B -> A never reaches Record while A is still the
                    // visible style. Capture the user's return to A here.
                    else if (!Equals(_edited.GetValue(panel), _codec.DecodeStyle(projected)))
                        Stage(em, selected, _edited.GetValue(panel), null);
                }
                _selected = selected;
                // Refresh geometry only in Paths Enhanced's own render phase,
                // after the full batch has committed or rolled back.
                _codec.CheckSession();
                if (_codec.Dirty.Count == 0) return;
                _codec.Dirty.RemoveWhere(e => !_codec.Supported(em, e) ||
                    em.GetComponentData<PrefabRef>(e).m_Prefab != prefab);
                if (_codec.Dirty.Count != 0)
                {
                    _refresh.Invoke(system, new object[] { _codec.Dirty, prefab });
                    if (_codec.Dirty.Contains(selected))
                    {
                        // The panel would otherwise publish its previous style back to the host.
                        if (_queue.Project(selected) == null)
                            _edited.SetValue(_panel.GetValue(system), _codec.Style(em, selected));
                        if (_codec.Regrouped.Contains(selected))
                        {
                            ((HashSet<Entity>)_selection.GetValue(system)).Clear();
                            _showSelection.Invoke(_panel.GetValue(system), new object[] { 0, false });
                            _selectGroup.Invoke(system, new object[] { selected, prefab });
                        }
                    }
                }
                _codec.Dirty.Clear();
                _codec.Regrouped.Clear();
            }

            internal object ProjectedStyle(Entity entity)
            {
                var bytes = _changes.TryGetValue(entity, out var staged) ? staged : _queue.Project(entity);
                return bytes == null ? null : _codec.DecodeStyle(bytes);
            }

            internal void Stage(EntityManager em, Entity entity, object style, long? group)
            {
                if (_cancelled) return;
                try
                {
                    bool staged = _changes.TryGetValue(entity, out var previous);
                    if (!staged && _changes.Count == ModChanges.MaxItems)
                        throw new InvalidOperationException("Selection exceeds the edit limit");
                    var value = previous ?? _queue.Project(entity)?.ToArray() ?? _codec.Read(em, entity);
                    if (!Valid(value)) throw new InvalidOperationException("Unsupported path");
                    if (style != null) _codec.WriteStyle(value, style);
                    if (group.HasValue) Put(value, 12, group.Value, 8);
                    _changes[entity] = value;
                }
                catch (Exception ex) { Cancel(ex); }
            }

            internal void Toggle(ComponentSystemBase system, Entity prefab)
            {
                var selected = (Entity)_editing.GetValue(system);
                var rest = (HashSet<Entity>)_selection.GetValue(system);
                bool Eligible(Entity e) => (bool)_canEdit.Invoke(system, new object[] { e, prefab });
                if (rest.Count == 0 || !Eligible(selected)) return;
                if (rest.Count >= ModChanges.MaxItems || !rest.All(Eligible))
                    throw new InvalidOperationException("Incomplete stair selection");
                // StairGroup.Create uses the first 8 bytes of one Guid per group.
                bool grouped = _queue.Project(selected) is { } pending
                    ? BitConverter.ToInt64(pending, 12) != 0 : (bool)_groupSelected.Invoke(_panel.GetValue(system), null);
                long id = grouped
                    ? 0 : BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0);
                Stage(system.EntityManager, selected, null, id);
                foreach (var target in rest) Stage(system.EntityManager, target, null, id);
            }

            internal void Finish(ComponentSystemBase system)
            {
                if (_changes.Count == 0 && !_cancelled && _queue.Empty) return;
                // While a grip is held, the editor compares Edited against the
                // unchanged visual every frame. Submit only on release.
                if ((int)_dragSide.GetValue(system) != 0 && !_cancelled) return;
                var selected = (Entity)_editing.GetValue(system);
                var local = NetworkInterface.Instance.LocalPlayer;
                bool restore = _changes.ContainsKey(selected) || _queue.Project(selected) != null || _cancelled;
                byte[] Read(Entity target) => _codec.Read(system.EntityManager, target);
                bool Submit(IReadOnlyList<(Entity Target, byte[] Value)> batch)
                {
                    uint seq = ToolSyncState.NextActionSeq;
                    if (!ModChanges.TrySubmitBatch(Schema, batch)) return false;
                    _receipt = ToolSyncState.History.Entries.LastOrDefault(e =>
                        e.Author == local.PlayerId && e.ActionSeq == seq && e.ToolName == Schema);
                    return true;
                }
                if (!local.CanEdit || !CityPatchGuard.ShouldSend()) _queue.Clear();
                else
                {
                    bool busy = !ToolSyncState.CanCompareWorld || ToolSyncState.RemoteFrame ||
                        ToolSyncState.Outbox.Count != 0 || ToolSyncState.PendingLocalAction != null;
                    if (!_cancelled && _changes.Count != 0 && !_queue.Store(ToolSyncState.Session, _changes, Read))
                        Log.Warn("[Paths] Stair selection was invalid or too large.");
                    if (!_queue.Flush(ToolSyncState.Session, busy, _receipt?.Result == "applied", Read, Submit))
                        Log.Warn("[Paths] Stair edit rejected or changed by another player.");
                }
                if (restore && _codec.Supported(system.EntityManager, selected))
                    _edited.SetValue(_panel.GetValue(system), _queue.Project(selected) is { } desired
                        ? _codec.DecodeStyle(desired) : _codec.Style(system.EntityManager, selected));
            }
        }

        internal static Codec Bind(Type style, Type group)
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            if (style.GetFields(fields).Length != 3 || group.GetFields(fields).Length != 1)
                throw new NotSupportedException("Unexpected stair component layout");
            return (Codec)Activator.CreateInstance(typeof(Components<,>).MakeGenericType(style, group));
        }

        internal abstract class Codec : IObjectProperty
        {
            internal readonly HashSet<Entity> Dirty = new();
            internal readonly HashSet<Entity> Regrouped = new();
            private int _session;
            internal void CheckSession()
            {
                if (_session == ToolSyncState.Session) return;
                _session = ToolSyncState.Session;
                Dirty.Clear();
                Regrouped.Clear();
            }

            public bool IsValid(byte[] value) => Valid(value);
            internal abstract bool Supported(EntityManager em, Entity entity);
            internal abstract object Style(EntityManager em, Entity entity);
            internal abstract object DecodeStyle(byte[] value);
            internal abstract void WriteStyle(byte[] value, object style);
            public abstract byte[] Read(EntityManager em, Entity entity);
            public abstract void Write(EntityManager em, Entity entity, byte[] value);
        }

        private sealed class Components<TStyle, TGroup> : Codec
            where TStyle : unmanaged, IComponentData where TGroup : unmanaged, IComponentData
        {
            private readonly FieldInfo _value = Field(typeof(TStyle), "Value", typeof(int));
            private readonly FieldInfo _finishes = Field(typeof(TStyle), "Finishes", typeof(int));
            private readonly FieldInfo _decor = Field(typeof(TStyle), "Decorations", typeof(int));
            private readonly FieldInfo _id = Field(typeof(TGroup), "Id", typeof(long));

            internal override bool Supported(EntityManager em, Entity entity)
            {
                if (entity == Entity.Null || !em.Exists(entity) || !em.HasComponent<TStyle>(entity) ||
                    em.HasComponent<Game.Tools.Temp>(entity) || em.HasComponent<Game.Tools.Hidden>(entity) ||
                    em.HasComponent<Game.Common.Deleted>(entity) || !em.HasComponent<Game.Net.Edge>(entity) ||
                    !em.HasComponent<Game.Net.Curve>(entity) || !em.HasComponent<PrefabRef>(entity)) return false;
                var prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
                var prefabs = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<PrefabSystem>();
                return em.Exists(prefab) && prefabs?.GetPrefabName(prefab) == "AutomaticStairs_PedestrianStairs";
            }

            internal override object Style(EntityManager em, Entity entity) => em.GetComponentData<TStyle>(entity);
            internal override void WriteStyle(byte[] value, object style)
            {
                Put(value, 0, (int)_value.GetValue(style));
                Put(value, 4, (int)_finishes.GetValue(style));
                Put(value, 8, (int)_decor.GetValue(style));
            }

            public override byte[] Read(EntityManager em, Entity entity)
            {
                if (!Supported(em, entity)) return null;
                var bytes = new byte[20];
                WriteStyle(bytes, Style(em, entity));
                if (em.HasComponent<TGroup>(entity))
                {
                    long id = (long)_id.GetValue(em.GetComponentData<TGroup>(entity));
                    if (id == 0) return null;
                    Put(bytes, 12, id, 8);
                }
                return bytes;
            }

            internal override object DecodeStyle(byte[] value)
            {
                object style = default(TStyle);
                _value.SetValue(style, BitConverter.ToInt32(value, 0));
                _finishes.SetValue(style, BitConverter.ToInt32(value, 4));
                _decor.SetValue(style, BitConverter.ToInt32(value, 8));
                return style;
            }

            public override void Write(EntityManager em, Entity entity, byte[] value)
            {
                if (!Valid(value) || !Supported(em, entity)) throw new InvalidDataException("Invalid path style");
                CheckSession();
                object style = DecodeStyle(value);
                long id = BitConverter.ToInt64(value, 12);
                bool hasGroup = em.HasComponent<TGroup>(entity);
                long current = hasGroup ? (long)_id.GetValue(em.GetComponentData<TGroup>(entity)) : 0;
                em.SetComponentData(entity, (TStyle)style);
                Dirty.Add(entity);
                if (current == id) return;
                Regrouped.Add(entity);
                if (id == 0) em.RemoveComponent<TGroup>(entity);
                else
                {
                    object group = default(TGroup);
                    _id.SetValue(group, id);
                    if (hasGroup) em.SetComponentData(entity, (TGroup)group);
                    else em.AddComponentData(entity, (TGroup)group);
                }
            }
        }

        internal static void Put(byte[] value, int offset, long number, int size = 4)
        {
            for (int i = 0; i < size; i++) value[offset + i] = (byte)(number >> (8 * i));
        }

        // Mirror StairStyle.Deserialize and ValidDecorations. Reject save-file
        // flags and legacy layouts instead of silently remapping invalid bits.
        internal static bool Valid(byte[] bytes)
        {
            if (bytes?.Length != 20 || !BitConverter.IsLittleEndian) return false;
            int value = BitConverter.ToInt32(bytes, 0);
            int finishes = BitConverter.ToInt32(bytes, 4);
            int decor = BitConverter.ToInt32(bytes, 8);
            long group = BitConverter.ToInt64(bytes, 12);
            int width = ((value >> 9) & 15) ^ 2;
            int support = ((value >> 4) & 3) | ((value >> 6) & 4);
            int shift = (value << 7) >> 27;
            return (value & ~0x1bffffff) == 0 && value >> 27 <= 2 && width <= 12 &&
                ((value >> 13) & 31) <= 19 && support <= 5 && ((value >> 18) & 3) <= 2 &&
                Math.Abs(shift) <= width + 2 && (uint)finishes <= 0x0fffffff &&
                (finishes & 255) <= 160 && ((finishes >> 8) & 255) <= 160 && ((finishes >> 16) & 255) <= 160 &&
                decor >= 0 && (decor & 128) == 0 && ((decor >> 10) & 255) <= 160 &&
                ((decor >> 18) & 3) <= 2 && ((decor >> 20) & 3) <= 2 && (group == 0 || group >> 60 == 4);
        }
    }
}
