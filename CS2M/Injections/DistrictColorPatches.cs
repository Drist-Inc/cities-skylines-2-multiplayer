using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.API.Commands;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Systems;
using Game.Areas;
using Game.Rendering;
using HarmonyLib;
using Unity.Entities;
using UnityEngine;

namespace CS2M.Injections
{
    internal sealed class DistrictColorPatches : IToolAdapter
    {
        internal const string Schema = "hovercolors.district.v1";
        private static readonly ColorBatch Pending = new();
        private static IObjectProperty _adapter;
        private static FieldInfo _layerType;

        public string AssemblyName => "HoverColors";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            // Install is called on both game and main menu preload.
            Pending.Clear();
            if (_adapter != null && ModChanges.IsRegistered(Schema)) return;
            _adapter = null;
            var area = assembly.GetType("HoverColors.Systems.DistrictAreaColorSystem", true);
            var names = assembly.GetType("HoverColors.Systems.DistrictNameColorSystem", true);
            var ui = assembly.GetType("HoverColors.UI.HoverColorsUISystem", true);
            var layer = assembly.GetType(names.FullName + "+Layer", true);
            _layerType = AccessTools.Field(layer, "Type");
            if (_layerType?.FieldType != typeof(AreaType)) throw new MissingFieldException(layer.FullName, "Type");
            var adapter = Bind(assembly.GetType("HoverColors.Components.HCDistrictColor", true), names);

            void Hook(Type system, string method, Type result, string handler, params Type[] args)
            {
                var target = AccessTools.DeclaredMethod(system, method, args);
                if (target?.ReturnType != result || target.IsStatic) throw new MissingMethodException(system.FullName, method);
                var patch = new HarmonyMethod(typeof(DistrictColorPatches), handler);
                if (handler == nameof(AfterUpdate)) hooks.Patch(target, postfix: patch);
                else hooks.Patch(target, prefix: patch);
            }

            Hook(ui, "OnUpdate", typeof(void), nameof(AfterUpdate));
            Hook(area, "StoreAreaColor", typeof(bool), nameof(BeforeStore), typeof(Entity), typeof(Color32));
            Hook(names, "StoreNameColor", typeof(bool), nameof(BeforeStore), typeof(Entity), typeof(Color32));
            Hook(area, "ResetColor", typeof(void), nameof(ResetArea), typeof(Entity));
            Hook(names, "ResetColor", typeof(void), nameof(ResetName), typeof(int), typeof(Entity));
            Hook(area, "ClearIndividualAreaColors", typeof(void), nameof(ClearAreas), typeof(int));
            Hook(names, "ClearNameColors", typeof(bool), nameof(ClearNames), layer);
            if (!ModChanges.Register(Schema, adapter, ModPropertyTarget.District))
                throw new InvalidOperationException("Duplicate district color schema");
            _adapter = adapter;
        }

        // The two native helpers also handle parks. Only a district in the
        // current city is a supported multiplayer target. Global palettes stay local.
        private static bool BeforeStore(ComponentSystemBase __instance, Entity __0, Color32 __1, MethodBase __originalMethod) =>
            Capture(__instance, __0, __originalMethod.Name == "StoreNameColor", __1);

        // Native reset returns before Store if a new override has not reached
        // the city yet. Capture that intent even during the debounce interval.
        private static bool ResetArea(ComponentSystemBase __instance, Entity __0) => Capture(__instance, __0, false, default);
        private static bool ResetName(ComponentSystemBase __instance, int __0, Entity __1) =>
            __0 != (int)AreaType.District || Capture(__instance, __1, true, default);

        private static bool Capture(ComponentSystemBase system, Entity target, bool name, Color32 color)
        {
            if (_adapter == null || !Command.IsMultiplayerActive || target == Entity.Null ||
                system.World != World.DefaultGameObjectInjectionWorld) return true;
            try
            {
                var em = system.EntityManager;
                if (!em.HasComponent<District>(target)) return true;
                var local = NetworkInterface.Instance.LocalPlayer;
                if (local.CanEdit && CityPatchGuard.ShouldSend())
                {
                    var before = _adapter.Read(em, target);
                    if (before != null && !Pending.Store(ToolSyncState.Session, local.NowMs, target, before, name, color))
                        Log.Warn("[HoverColors] Too many pending district colors.");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[HoverColors] Could not capture color: {ex.GetBaseException().Message}");
            }
            return false;
        }

        // Keep the native clear loop for existing overrides and include any
        // unconfirmed districts that are not in its ECS query yet.
        private static void ClearAreas(int __0)
        {
            if (_adapter != null && Command.IsMultiplayerActive && __0 == (int)AreaType.District)
                Pending.Reset(ToolSyncState.Session, NetworkInterface.Instance.LocalPlayer.NowMs, false);
        }

        private static void ClearNames(object __0)
        {
            if (_adapter != null && Command.IsMultiplayerActive && __0 != null &&
                (AreaType)_layerType.GetValue(__0) == AreaType.District)
                Pending.Reset(ToolSyncState.Session, NetworkInterface.Instance.LocalPlayer.NowMs, true);
        }

        private static void AfterUpdate()
        {
            if (Pending.Empty) return;
            var world = World.DefaultGameObjectInjectionWorld;
            if (!Command.IsMultiplayerActive || _adapter == null || world == null || !world.IsCreated ||
                !NetworkInterface.Instance.LocalPlayer.CanEdit)
            {
                Pending.Clear();
                return;
            }
            if (!CityPatchGuard.ShouldSend() || !ToolSyncState.CanCompareWorld || ToolSyncState.RemoteFrame ||
                ToolSyncState.Outbox.Count != 0 || ToolSyncState.PendingLocalAction != null) return;
            try
            {
                var em = world.EntityManager;
                if (!Pending.Flush(ToolSyncState.Session, NetworkInterface.Instance.LocalPlayer.NowMs,
                    entity => _adapter.Read(em, entity), changes => ModChanges.TrySubmitBatch(Schema, changes)))
                    Log.Warn("[HoverColors] District color batch could not be submitted.");
            }
            catch (Exception ex)
            {
                Log.Warn($"[HoverColors] Could not queue district colors: {ex.GetBaseException().Message}");
            }
        }

        // Combine the two independent sliders without copying a stale second
        // channel over a newer edit. No submitted change is retried on rejection.
        internal sealed class ColorBatch
        {
            private sealed class Change
            {
                internal long Due;
                internal byte[] Before;
                internal Color32? Area, Name;
            }

            private readonly Dictionary<Entity, Change> _pending = new();
            private readonly Dictionary<Entity, byte[]> _sent = new();
            private int _session;
            internal bool Empty => _pending.Count == 0 && _sent.Count == 0;
            internal void Clear() { _pending.Clear(); _sent.Clear(); }
            private void Check(int session)
            {
                if (session != _session) Clear();
                _session = session;
            }

            internal bool Store(int session, long now, Entity target, byte[] before, bool name, Color32 color)
            {
                Check(session);
                if (!_pending.TryGetValue(target, out var change))
                {
                    if (_pending.Count >= DirectEdits.Limit) return false;
                    _pending.Add(target, change = new Change { Before = before });
                }
                if (name) change.Name = color;
                else change.Area = color;
                change.Due = now + 100;
                return true;
            }

            internal void Reset(int session, long now, bool name)
            {
                Check(session);
                foreach (var pair in _pending) Store(session, now, pair.Key, pair.Value.Before, name, default);
                foreach (var pair in _sent) Store(session, now, pair.Key, pair.Value, name, default);
            }

            internal bool Flush(int session, long now, Func<Entity, byte[]> read,
                Func<IReadOnlyList<(Entity Target, byte[] Value)>, bool> submit)
            {
                Check(session);
                var batch = new List<(Entity Target, byte[] Value)>();
                foreach (var pair in _pending.Where(p => p.Value.Due <= now).Take(ModChanges.MaxItems).ToArray())
                {
                    var change = pair.Value;
                    var entity = pair.Key;
                    _pending.Remove(entity);
                    if (now - change.Due > 15000) continue;
                    var current = read(entity);
                    if (current == null) continue;
                    _sent.TryGetValue(entity, out var previous);
                    bool Changed(int offset) => !Same(current, change.Before, offset) &&
                        (previous == null || !Same(current, previous, offset));
                    if (change.Area.HasValue && Changed(0) || change.Name.HasValue && Changed(4)) continue;
                    var value = Encode(change.Area ?? Decode(current, 0), change.Name ?? Decode(current, 4));
                    if (!value.SequenceEqual(current)) batch.Add((entity, value));
                }
                foreach (var existing in _sent.Keys.Where(e => !_pending.ContainsKey(e)).ToArray()) _sent.Remove(existing);
                if (batch.Count == 0) return true;
                if (!submit(batch)) return false;
                foreach (var pair in batch) _sent[pair.Target] = pair.Value;
                return true;
            }
        }

        private static bool Same(byte[] a, byte[] b, int offset)
        {
            for (int i = offset; i < offset + 4; i++) if (a[i] != b[i]) return false;
            return true;
        }

        internal static byte[] Encode(Color32 area, Color32 name) =>
            new[] { area.r, area.g, area.b, area.a, name.r, name.g, name.b, name.a };

        private static Color32 Decode(byte[] value, int i) => new(value[i], value[i + 1], value[i + 2], value[i + 3]);

        // HoverColors emits opaque RGB or an all-zero reset, including black.
        private static bool Valid(byte[] bytes, int i) => bytes[i + 3] == 255 ||
            (bytes[i] | bytes[i + 1] | bytes[i + 2] | bytes[i + 3]) == 0;

        internal static IObjectProperty Bind(Type component, Type names)
        {
            var area = component.GetField("m_Area");
            var name = component.GetField("m_Name");
            var store = AccessTools.DeclaredMethod(component, "Store", new[] { typeof(EntityManager), typeof(Entity), component });
            var dirty = AccessTools.DeclaredMethod(names, "MarkDirty", new[] { typeof(AreaType) });
            if (!component.IsValueType || !typeof(IComponentData).IsAssignableFrom(component) ||
                component.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length != 2 ||
                area?.FieldType != typeof(Color32) || name?.FieldType != typeof(Color32) || area.IsStatic || name.IsStatic ||
                store?.ReturnType != typeof(bool) || !store.IsStatic || dirty?.ReturnType != typeof(void) || dirty.IsStatic)
                throw new NotSupportedException("Unexpected HoverColors district interface");
            return (IObjectProperty)Activator.CreateInstance(typeof(Colors<>).MakeGenericType(component), area, name, store, dirty);
        }

        private sealed class Colors<T> : IObjectProperty where T : unmanaged, IComponentData
        {
            private readonly FieldInfo _area, _name;
            private readonly MethodInfo _store, _dirty;

            public Colors(FieldInfo area, FieldInfo name, MethodInfo store, MethodInfo dirty)
            {
                _area = area;
                _name = name;
                _store = store;
                _dirty = dirty;
            }

            public bool IsValid(byte[] value) => value?.Length == 8 && Valid(value, 0) && Valid(value, 4);

            public byte[] Read(EntityManager em, Entity target)
            {
                if (!em.Exists(target) || !em.HasComponent<District>(target) || !em.HasComponent<Area>(target) ||
                    em.HasComponent<Game.Common.Deleted>(target) || em.HasComponent<Game.Tools.Temp>(target)) return null;
                if (!em.HasComponent<T>(target)) return new byte[8];
                object component = em.GetComponentData<T>(target);
                return Encode((Color32)_area.GetValue(component), (Color32)_name.GetValue(component));
            }

            public void Write(EntityManager em, Entity target, byte[] value)
            {
                if (!IsValid(value)) throw new ArgumentException("Invalid district colors", nameof(value));
                object component = default(T);
                _area.SetValue(component, Decode(value, 0));
                _name.SetValue(component, Decode(value, 4));
                // The native static Store adds, updates or removes the component.
                // It does not call either of the patched UI helpers.
                _store.Invoke(null, new object[] { em, target, component });
                em.World.GetExistingSystemManaged<AreaBufferSystem>()?.SetAreaTypeDirty(AreaType.District);
                var names = em.World.GetExistingSystemManaged(_dirty.DeclaringType);
                if (names != null) _dirty.Invoke(names, new object[] { AreaType.District });
            }
        }
    }
}
