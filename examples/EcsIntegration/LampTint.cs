using System;
using System.Collections.Generic;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using Unity.Entities;

namespace EcsIntegration
{
    // The owning mod supplies this component on both peers before editing.
    public struct LampTint : IComponentData
    {
        public byte PaletteIndex;
    }

    // The concrete connection belongs in the assembly of the actual game mod.
    public abstract class LampConnection : ModConnection
    {
        protected LampConnection(Type owner)
        {
            Name = "Lamp Tint";
            ModClass = owner;
            Enabled = true;
        }

        public override void RegisterProperties(IEcsRegistry registry) =>
            registry.Register(TintProperty.Schema, new TintProperty(), EcsTarget.StaticObject);

        public override void RegisterHandlers() { }
        public override void UnregisterHandlers() { }
    }

    internal sealed class TintProperty : IEcsProperty
    {
        internal const string Schema = "example.lamp.tint.v1";
        internal const int PaletteSize = 8;

        public bool IsValid(byte[] value) => value != null && value.Length == 1 && value[0] < PaletteSize;

        public byte[] Read(EntityManager em, Entity target)
        {
            if (!em.Exists(target) || !em.HasComponent<LampTint>(target)) return null;
            byte index = em.GetComponentData<LampTint>(target).PaletteIndex;
            return index < PaletteSize ? new[] { index } : null;
        }

        public void Write(EntityManager em, Entity target, byte[] value)
        {
            if (!IsValid(value)) throw new ArgumentException("Invalid palette index", nameof(value));
            if (!em.Exists(target) || !em.HasComponent<LampTint>(target))
                throw new InvalidOperationException("Lamp tint component is missing");
            em.SetComponentData(target, new LampTint { PaletteIndex = value[0] });
        }
    }

    public static class LampTool
    {
        private static readonly TintProperty Tint = new TintProperty();

        // Called from the mod's color picker before any local mutation.
        public static bool TrySetColor(EntityManager em, Entity target, byte index)
        {
            var value = new[] { index };
            if (!Tint.IsValid(value) || Tint.Read(em, target) == null) return false;
            if (Command.IsMultiplayerActive && !IgnoreHelper.Instance.IsIgnored())
                return EcsEdits.TrySubmit(TintProperty.Schema, target, value);

            Tint.Write(em, target, value);
            return true;
        }

        // One synchronous gesture with a different result for each selected lamp.
        public static bool TryCycleColors(EntityManager em, IReadOnlyList<Entity> selected)
        {
            if (selected == null || selected.Count < 1 || selected.Count > 64) return false;
            var unique = new HashSet<Entity>();
            foreach (Entity target in selected)
                if (!unique.Add(target) || Tint.Read(em, target) == null) return false;

            void Cycle()
            {
                foreach (Entity target in selected)
                {
                    var tint = em.GetComponentData<LampTint>(target);
                    tint.PaletteIndex = (byte)((tint.PaletteIndex + 1) % TintProperty.PaletteSize);
                    em.SetComponentData(target, tint);
                }
            }

            if (Command.IsMultiplayerActive && !IgnoreHelper.Instance.IsIgnored())
                return EcsEdits.TryCapture(TintProperty.Schema, selected, Cycle);

            Cycle();
            return true;
        }
    }
}
