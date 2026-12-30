using System;
using System.IO;
using System.Runtime.CompilerServices;
using Colossal.Mathematics;
using CS2M.Commands.Data.Tools;
using Game.Areas;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using AgeMask = Game.Tools.AgeMask;
using Color = UnityEngine.Color;

namespace CS2M.Systems
{
    public sealed class SubReplacementDto
    {
        public NetPrefabKey Prefab { get; set; }
        public byte Type { get; set; }
        public sbyte Side { get; set; }
        public byte AgeMask { get; set; }
    }

    public sealed class LocalNodeDto
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        // Mesh slot on the owner's prefab, just like ObjectDefinition.m_ParentMesh.
        public int ParentMesh { get; set; }
    }

    public sealed class ToolExtras
    {
        // A present, empty buffer is emitted when the last roadside tree is removed.
        public SubReplacementDto[] Replacements { get; set; }
        public byte? Layer { get; set; }
        public float[] ColorChannels { get; set; } // Three RGBA colors in channel order.
        public float[] LocalCurve { get; set; } // Four local XYZ control points.
        public LocalNodeDto[] LocalNodes { get; set; }
        public TrafficEdit Traffic { get; set; }

        internal static void Capture(EntityManager em, Entity entity, PrefabTableSystem table,
            SerializedToolDefinition dto, NetworkEntityRegistrySystem registry = null)
        {
            ToolExtras data = null;
            if (em.HasBuffer<SubReplacement>(entity))
            {
                var source = em.GetBuffer<SubReplacement>(entity, true);
                var rows = new SubReplacementDto[source.Length];
                for (int i = 0; i < source.Length; i++)
                {
                    var item = source[i];
                    NetPrefabKey key = null;
                    if (table == null || !table.TryGetPrefabKey(item.m_Prefab, out key) || !IsTree(em, item.m_Prefab))
                        dto.MissingDependency = true;
                    rows[i] = new SubReplacementDto
                    {
                        Prefab = key, Type = (byte)item.m_Type, Side = (sbyte)item.m_Side,
                        AgeMask = (byte)item.m_AgeMask
                    };
                }
                data = new ToolExtras { Replacements = rows };
            }
            if (em.HasComponent<SurfaceLayerData>(entity))
                (data ??= new ToolExtras()).Layer = (byte)em.GetComponentData<SurfaceLayerData>(entity).m_Layer;

            if (em.HasComponent<ColorVariationDefinition>(entity))
            {
                var set = em.GetComponentData<ColorVariationDefinition>(entity).m_ColorSet;
                var a = set.m_Channel0;
                var b = set.m_Channel1;
                var c = set.m_Channel2;
                (data ??= new ToolExtras()).ColorChannels = new[]
                {
                    a.r, a.g, a.b, a.a, b.r, b.g, b.b, b.a, c.r, c.g, c.b, c.a
                };
            }
            if (em.HasComponent<LocalCurveCache>(entity))
            {
                var curve = em.GetComponentData<LocalCurveCache>(entity).m_Curve;
                (data ??= new ToolExtras()).LocalCurve = new[]
                {
                    curve.a.x, curve.a.y, curve.a.z, curve.b.x, curve.b.y, curve.b.z,
                    curve.c.x, curve.c.y, curve.c.z, curve.d.x, curve.d.y, curve.d.z
                };
            }
            if (em.HasBuffer<LocalNodeCache>(entity))
            {
                var source = em.GetBuffer<LocalNodeCache>(entity, true);
                var nodes = new LocalNodeDto[source.Length];
                for (int i = 0; i < source.Length; i++)
                {
                    var node = source[i];
                    var p = node.m_Position;
                    nodes[i] = new LocalNodeDto { X = p.x, Y = p.y, Z = p.z, ParentMesh = node.m_ParentMesh };
                }
                (data ??= new ToolExtras()).LocalNodes = nodes;
            }
            if (registry != null && dto.NetCourse == null && dto.Prefab == null && dto.Flags == 0 &&
                TrafficTool.IsTool(registry.World.GetExistingSystemManaged<ToolSystem>()?.activeTool?.toolID))
            {
                var edit = TrafficRuntime.Capture(registry, entity);
                if (edit == null) dto.MissingDependency = true;
                else (data ??= new ToolExtras()).Traffic = edit;
            }
            dto.Extras = data;
            if (data != null && !data.IsWellFormed()) dto.MissingDependency = true;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool ValidTuple(float[] values)
        {
            if (values == null) return true;
            if (values.Length != 12) return false;
            foreach (float value in values)
                if (!Finite(value)) return false;
            return true;
        }

        internal bool IsWellFormed()
        {
            if (Traffic != null)
                return Replacements == null && Layer == null && ColorChannels == null &&
                    LocalCurve == null && LocalNodes == null && Traffic.IsWellFormed();
            if (Layer >= (byte)SurfaceLayer.Count || !ValidTuple(ColorChannels) || !ValidTuple(LocalCurve))
                return false;
            if (LocalNodes != null)
            {
                // GenerateAreas can drop the closing vertex by subtracting one from the buffer length.
                if (LocalNodes.Length == 0) return false;
                foreach (var node in LocalNodes)
                    if (node == null || !Finite(node.X) || !Finite(node.Y) || !Finite(node.Z)) return false;
            }
            if (Replacements == null) return true;
            int usedSides = 0;
            foreach (var item in Replacements)
            {
                if (item?.Prefab?.IsValid != true || item.Type != (byte)SubReplacementType.Tree ||
                    item.Side < (sbyte)SubReplacementSide.Left || item.Side > (sbyte)SubReplacementSide.Right ||
                    (item.AgeMask & ~(byte)AgeMask.AllEditor) != 0) return false;
                int bit = 1 << (item.Side + 1);
                if ((usedSides & bit) != 0) return false;
                usedSides |= bit;
            }
            return true;
        }

        private static bool IsTree(EntityManager em, Entity prefab) =>
            em.HasComponent<TreeData>(prefab) || (em.HasComponent<PlaceableObjectData>(prefab) &&
                em.GetComponentData<PlaceableObjectData>(prefab).m_SubReplacementType == SubReplacementType.Tree);

        // Desktop .NET Framework cannot load some Unity interfaces with default methods.
        // Keep the game-only lookup outside the validation path for an unavailable table.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryResolveTree(PrefabTableSystem table, NetPrefabKey key, out Entity prefab)
        {
            prefab = Entity.Null;
            return table != null && table.TryResolvePrefab(key, out prefab) && IsTree(table.World.EntityManager, prefab);
        }

        internal static bool CanResolve(ToolExtras data, PrefabTableSystem table,
            NetworkEntityRegistrySystem registry = null)
        {
            if (data == null) return true;
            if (!data.IsWellFormed()) return false;
            if (data.Traffic != null) return registry != null && TrafficRuntime.CanResolve(registry, data.Traffic);
            if (data.Replacements == null || data.Replacements.Length == 0) return true;
            if (table == null) return false;
            foreach (var item in data.Replacements)
                if (!TryResolveTree(table, item.Prefab, out _)) return false;
            return true;
        }

        internal static void Spawn(EntityManager em, Entity entity, PrefabTableSystem table, ToolExtras data,
            NetworkEntityRegistrySystem registry = null)
        {
            if (data == null) return;
            if (!data.IsWellFormed()) throw new InvalidDataException("Invalid tool component data.");
            if (data.Traffic != null)
            {
                TrafficRuntime.Spawn(registry, entity, data.Traffic);
                return;
            }
            if (data.Replacements != null)
            {
                // Resolve before changing the archetype. Never copy a sender's Entity handle.
                var rows = new SubReplacement[data.Replacements.Length];
                for (int i = 0; i < rows.Length; i++)
                {
                    var item = data.Replacements[i];
                    if (!TryResolveTree(table, item.Prefab, out var prefab))
                        throw new InvalidDataException("Unresolved roadside tree prefab.");
                    rows[i] = new SubReplacement
                    {
                        m_Prefab = prefab, m_Type = (SubReplacementType)item.Type,
                        m_Side = (SubReplacementSide)item.Side, m_AgeMask = (AgeMask)item.AgeMask
                    };
                }
                var buffer = em.AddBuffer<SubReplacement>(entity);
                foreach (var row in rows) buffer.Add(row);
            }
            if (data.Layer.HasValue)
                em.AddComponentData(entity, new SurfaceLayerData((SurfaceLayer)data.Layer.Value));
            if (data.ColorChannels != null)
            {
                var c = data.ColorChannels;
                em.AddComponentData(entity, new ColorVariationDefinition
                {
                    m_ColorSet = new ColorSet(new Color(c[0], c[1], c[2], c[3]),
                        new Color(c[4], c[5], c[6], c[7]), new Color(c[8], c[9], c[10], c[11]))
                });
            }
            if (data.LocalCurve != null)
            {
                var p = data.LocalCurve;
                em.AddComponentData(entity, new LocalCurveCache
                {
                    m_Curve = new Bezier4x3(new float3(p[0], p[1], p[2]), new float3(p[3], p[4], p[5]),
                        new float3(p[6], p[7], p[8]), new float3(p[9], p[10], p[11]))
                });
            }
            if (data.LocalNodes != null)
            {
                var buffer = em.AddBuffer<LocalNodeCache>(entity);
                foreach (var node in data.LocalNodes)
                    buffer.Add(new LocalNodeCache
                    {
                        m_Position = new float3(node.X, node.Y, node.Z), m_ParentMesh = node.ParentMesh
                    });
            }
        }
    }
}
