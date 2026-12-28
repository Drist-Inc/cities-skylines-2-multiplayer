using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Systems
{
    // On a mode change the last Zoning definition can still describe a flood
    // fill, even though ApplyZones is about to commit one cell or none at all.
    // Use the same selected cells as ApplyZones, coalescing adjacent changes.
    internal static class ZoneCapture
    {
        internal static bool Changes(Cell before, Cell preview)
        {
            if ((preview.m_State & CellFlags.Selected) == 0) return false;
            bool same = before.m_Zone.Equals(preview.m_Zone);
            return (before.m_State & CellFlags.Overridden) != 0 ? same : !same;
        }

        internal static List<SerializedToolDefinition> Read(World world, EntityQuery query,
            PrefabTableSystem table, ZoneToolSystem tool)
        {
            var em = world.EntityManager;
            var zones = world.GetExistingSystemManaged<Game.Prefabs.ZoneSystem>();
            var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
            List<SerializedToolDefinition> rows = null;
            using var blocks = query.ToEntityArray(Allocator.Temp);
            foreach (var e in blocks)
            {
                var temp = em.GetComponentData<Temp>(e);
                if ((temp.m_Flags & TempFlags.Delete) != 0 || !em.HasBuffer<Cell>(temp.m_Original)) continue;
                var block = em.GetComponentData<Block>(e);
                var before = em.GetBuffer<Cell>(temp.m_Original, true);
                var preview = em.GetBuffer<Cell>(e, true);
                int width = block.m_Size.x;
                if (width <= 0 || preview.Length != before.Length || preview.Length != width * block.m_Size.y) continue;
                for (int i = 0; i < preview.Length; i++)
                {
                    if (!Changes(before[i], preview[i])) continue;
                    int first = i;
                    var type = preview[i].m_Zone;
                    while (i + 1 < preview.Length && (i + 1) % width != 0 &&
                        preview[i + 1].m_Zone.Equals(type) && Changes(before[i + 1], preview[i + 1])) ++i;
                    bool erase = type.Equals(ZoneType.None);
                    var prefab = erase ? prefabs.GetEntity(tool.prefab) : zones.GetPrefab(type);
                    if (!table.TryGetPrefabKey(prefab, out var key)) return null;
                    var a = ZoneUtils.GetCellPosition(block, new int2(first % width, first / width));
                    var b = ZoneUtils.GetCellPosition(block, new int2(i % width, i / width));
                    (rows ??= new List<SerializedToolDefinition>()).Add(Row(key, a, b, erase));
                }
            }
            return rows;
        }

        // GenerateZones.PaintBlocks consumes line BC in world coordinates.
        // It has no dependency on the raycast's local source block.
        internal static SerializedToolDefinition Row(NetPrefabKey key, float3 a, float3 b, bool erase) => new()
        {
            Prefab = key,
            Zoning = new ZoningDto
            {
                Ax = a.x, Ay = a.y, Az = a.z, Bx = a.x, By = a.y, Bz = a.z,
                Cx = b.x, Cy = b.y, Cz = b.z, Dx = b.x, Dy = b.y, Dz = b.z,
                Flags = (uint)(ZoningFlags.Paint | ZoningFlags.Overwrite |
                    (erase ? ZoningFlags.Dezone : ZoningFlags.Zone))
            }
        };
    }
}
