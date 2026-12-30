using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Systems;
using HarmonyLib;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Injections
{
    internal sealed class DetailScalePatches : IToolAdapter
    {
        internal const string Schema = "edt.scale.v1";
        private static readonly ScaleBatch Pending = new();
        private static IObjectProperty _adapter;

        public string AssemblyName => "ExtraDetailingTools";

        public void Attach(IToolHooks hooks, Assembly assembly, ICollection<string> capabilities)
        {
            Pending.Clear();
            if (_adapter != null && ModChanges.IsRegistered(Schema)) return;
            _adapter = null;
            var system = assembly.GetType("ExtraDetailingTools.Systems.TransformRequestSystem", true);
            var apply = AccessTools.DeclaredMethod(system, "ApplyScale", new[] { typeof(Entity), typeof(float3) });
            var update = AccessTools.DeclaredMethod(system, "OnUpdate", Type.EmptyTypes);
            if (apply?.ReturnType != typeof(void) || apply.IsStatic ||
                update?.ReturnType != typeof(void) || update.IsStatic)
                throw new MissingMethodException("Unexpected TransformRequestSystem interface");

            var adapter = Bind(assembly.GetType("ExtraDetailingTools.Prefabs.TransformObject", true));
            hooks.Patch(update, postfix: new HarmonyMethod(typeof(DetailScalePatches), nameof(AfterUpdate)));
            hooks.Patch(apply, prefix: new HarmonyMethod(typeof(DetailScalePatches), nameof(BeforeScale)));
            // A partially installed pair of hooks must leave EDT untouched.
            if (!ModChanges.Register(Schema, adapter)) throw new InvalidOperationException("Duplicate scale schema");
            _adapter = adapter;
        }

        private static bool BeforeScale(ComponentSystemBase __instance, Entity __0, float3 __1)
        {
            if (_adapter == null || !Command.IsMultiplayerActive || IgnoreHelper.Instance.IsIgnored() ||
                __instance.World != World.DefaultGameObjectInjectionWorld) return true;
            var local = NetworkInterface.Instance.LocalPlayer;
            if (local.CanEdit && CityPatchGuard.ShouldSend())
            {
                try
                {
                    var before = Pending.Baseline(ToolSyncState.Session, __0, _adapter, __instance.EntityManager);
                    if (!Pending.Store(ToolSyncState.Session, local.NowMs, __0, before, __1))
                        Log.Warn("[EDT] Invalid scale target, value or pending queue full.");
                }
                catch (Exception ex)
                {
                    Log.Warn($"[EDT] Cannot capture scale: {ex.GetBaseException().Message}");
                }
            }
            // Suppress EDT's local command buffer on both peers. The host checks
            // the object and previous value before either side writes the scale.
            return false;
        }

        private static void AfterUpdate() => Pending.Update(Schema, _adapter);

        internal sealed class ScaleBatch : PropertyGestureBatch<float3>
        {
            internal ScaleBatch() : base(ModChanges.MaxItems, delay: 120, expiry: 5000) { }

            internal bool Store(int session, long now, Entity target, byte[] before, float3 scale) =>
                Stage(session, now, target, before, scale, Valid(scale));

            protected override bool ValidState(byte[] value) => TryDecode(value, out _);

            protected override byte[] Resolve(byte[] before, byte[] current, float3 edit) =>
                before.SequenceEqual(current) ? Encode(edit) : null;
        }

        // EDT supplies this component from an optional assembly. Bind the
        // local ECS type once, without accepting type names from a packet.
        internal static IObjectProperty Bind(Type component)
        {
            var fields = component.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var ctor = component.GetConstructor(new[] { typeof(float3) });
            if (!component.IsValueType || !typeof(IComponentData).IsAssignableFrom(component) || ctor == null ||
                fields.Length != 1 || !fields[0].IsPublic || fields[0].Name != "m_Scale" || fields[0].FieldType != typeof(float3))
                throw new NotSupportedException("Unexpected TransformObject layout");
            return (IObjectProperty)Activator.CreateInstance(typeof(ScaleProperty<>).MakeGenericType(component), fields[0], ctor);
        }

        private sealed class ScaleProperty<T> : IObjectProperty where T : unmanaged, IComponentData
        {
            private readonly FieldInfo _scale;
            private readonly ConstructorInfo _ctor;

            public ScaleProperty(FieldInfo scale, ConstructorInfo ctor)
            {
                _scale = scale;
                _ctor = ctor;
            }

            public bool IsValid(byte[] value) => TryDecode(value, out _);

            public byte[] Read(EntityManager em, Entity target)
            {
                if (target == Entity.Null || !em.Exists(target) || !em.HasComponent<Game.Objects.Transform>(target) ||
                    em.HasComponent<Game.Common.Deleted>(target) || em.HasComponent<Game.Tools.Temp>(target))
                    return null;
                return Encode(em.HasComponent<T>(target)
                    ? (float3)_scale.GetValue(em.GetComponentData<T>(target))
                    : new float3(1f));
            }

            public void Write(EntityManager em, Entity target, byte[] value)
            {
                if (!TryDecode(value, out var scale)) throw new ArgumentException("Invalid scale", nameof(value));
                bool exists = em.HasComponent<T>(target);
                if (IsUnit(scale))
                {
                    if (exists) em.RemoveComponent<T>(target);
                    return;
                }
                var data = (T)_ctor.Invoke(new object[] { scale });
                if (exists) em.SetComponentData(target, data);
                else em.AddComponentData(target, data);
            }
        }

        internal static bool IsUnit(float3 scale) => scale.x == 1f && scale.y == 1f && scale.z == 1f;

        // Network limits per axis. The ordered comparisons also reject NaN.
        private static bool Valid(float3 scale) => math.all(scale >= .001f) && math.all(scale <= 100f);

        internal static byte[] Encode(float3 scale)
        {
            var bytes = new byte[12];
            for (int i = 0; i < 3; i++)
            {
                uint bits = math.asuint(scale[i]);
                for (int b = 0; b < 4; b++) bytes[i * 4 + b] = (byte)(bits >> (b * 8));
            }
            return bytes;
        }

        internal static bool TryDecode(byte[] bytes, out float3 scale)
        {
            scale = default;
            if (bytes?.Length != 12) return false;
            for (int i = 0; i < 3; i++)
            {
                int k = i * 4;
                scale[i] = math.asfloat(bytes[k] | bytes[k + 1] << 8 | bytes[k + 2] << 16 | bytes[k + 3] << 24);
            }
            return Valid(scale);
        }
    }
}
