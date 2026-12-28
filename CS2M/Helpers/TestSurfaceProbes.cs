#if CS2M_TEST_FAULTS
using System;
using System.Globalization;
using CS2M.API.Networking;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Helpers
{
    internal sealed partial class TestPipeServer
    {
        // Unlike the placement probes, deliberately allow a second request
        // while the first is in flight. Both still use the real host FIFO.
        private static string ProbeSurface(string[] parts, NetworkInterface net)
        {
            var local = net.LocalPlayer;
            if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                !(local.PlayerType == PlayerType.CLIENT && local.Username == "TestClient" ||
                  local.PlayerType == PlayerType.SERVER && local.Username == "TestServer"))
                return "{\"ok\":false,\"error\":\"requires a disposable test city\"}";
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated || local.PlayerStatus != PlayerStatus.PLAYING || !local.CanEdit)
                return "{\"ok\":false,\"error\":\"no city\"}";
            if (parts.Length != 4 ||
                !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z) ||
                !(math.abs(x) <= 4096f && math.abs(z) <= 4096f))
                return "{\"ok\":false,\"error\":\"invalid surface coordinates\"}";
            var p = new float3(x, 0, z);
            var def = parts[1] switch
            {
                "residential" or "commercial" or "erase" => ProbeZoneCell(world, parts[1], ref p),
                "raise" or "lower" or "level" => ProbeBrush(world, parts[1], ref p),
                _ => null
            };
            if (def == null) return "{\"ok\":false,\"error\":\"no nearby cell or prefab\"}";
            var cmd = ToolSyncState.LocalAction(def.Zoning != null ? "Zone Tool" : "Terrain Tool", new() { def }, awaitHost: true);
            if (ToolSyncState.Guard.GetRejection(cmd) != null || !ToolSyncState.QueueLocalRequest(cmd, local.PlayerType, local.NowMs))
                return "{\"ok\":false,\"error\":\"surface request refused\"}";
            if (local.PlayerType == PlayerType.CLIENT)
                ToolSyncState.Outbox.Pump(local.NowMs, local.SendToServer);
            return FormattableString.Invariant($"{{\"ok\":true,\"seq\":{cmd.ActionSeq},\"base\":{cmd.BaseRevision},\"x\":{p.x},\"z\":{p.z}}}");
        }

        private static SerializedToolDefinition ProbeZoneCell(World world, string mode, ref float3 p)
        {
            var em = world.EntityManager;
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<Block>(), ComponentType.ReadOnly<Cell>(),
                ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            using var blocks = query.ToEntityArray(Allocator.Temp);
            float best = 100 * 100;
            var nearest = p;
            foreach (var e in blocks)
            {
                var block = em.GetComponentData<Block>(e);
                var cells = em.GetBuffer<Cell>(e, true);
                int width = block.m_Size.x;
                if (width <= 0 || cells.Length != width * block.m_Size.y) continue;
                for (int i = 0; i < cells.Length; i++)
                {
                    if ((cells[i].m_State & (CellFlags.Visible | CellFlags.Shared)) != CellFlags.Visible) continue;
                    var cell = ZoneUtils.GetCellPosition(block, new int2(i % width, i / width));
                    float distance = math.distancesq(p.xz, cell.xz);
                    if (distance > best || (distance == best && (cell.x > nearest.x || cell.x == nearest.x && cell.z >= nearest.z))) continue;
                    best = distance;
                    nearest = cell;
                }
            }
            if (best >= 100 * 100) return null;
            p = nearest;
            var type = mode == "commercial" ? AreaType.Commercial : AreaType.Residential;
            using var zones = em.CreateEntityQuery(ComponentType.ReadOnly<ZoneData>(), ComponentType.ReadOnly<PrefabData>());
            using var prefabs = zones.ToEntityArray(Allocator.Temp);
            int index = int.MaxValue;
            Entity selected = Entity.Null;
            foreach (var e in prefabs)
            {
                var zone = em.GetComponentData<ZoneData>(e);
                if (zone.m_AreaType != type || zone.m_ZoneType.Equals(ZoneType.None) || zone.m_ZoneType.m_Index >= index) continue;
                index = zone.m_ZoneType.m_Index;
                selected = e;
            }
            var table = world.GetExistingSystemManaged<PrefabTableSystem>();
            return table.TryGetPrefabKey(selected, out var key) ? ZoneCapture.Row(key, p, p, mode == "erase") : null;
        }

        private static SerializedToolDefinition ProbeBrush(World world, string mode, ref float3 p)
        {
            var em = world.EntityManager;
            using var brushes = em.CreateEntityQuery(ComponentType.ReadOnly<BrushData>(), ComponentType.ReadOnly<PrefabData>());
            using var brushEntities = brushes.ToEntityArray(Allocator.Temp);
            Entity brush = Entity.Null;
            int priority = int.MaxValue;
            foreach (var e in brushEntities)
            {
                var data = em.GetComponentData<BrushData>(e);
                if (data.m_Priority >= priority) continue;
                brush = e;
                priority = data.m_Priority;
            }
            var table = world.GetExistingSystemManaged<PrefabTableSystem>();
            if (!table.TryGetPrefabKey(brush, out var key)) return null;
            var terrain = world.GetExistingSystemManaged<TerrainSystem>().GetHeightData();
            p.y = TerrainUtils.SampleHeight(ref terrain, p);
            var type = mode == "level" ? TerraformingType.Level : TerraformingType.Shift;
            using var tools = em.CreateEntityQuery(ComponentType.ReadOnly<TerraformingData>(), ComponentType.ReadOnly<PrefabData>());
            using var toolEntities = tools.ToEntityArray(Allocator.Temp);
            foreach (var e in toolEntities)
            {
                var data = em.GetComponentData<TerraformingData>(e);
                if (data.m_Type != type || data.m_Target != TerraformingTarget.Height || !table.TryGetPrefabKey(e, out var tool)) continue;
                return new SerializedToolDefinition
                {
                    Prefab = key,
                    BrushDef = new BrushDefinitionDto
                    {
                        ToolPrefab = tool, Size = 80, Strength = mode == "lower" ? -0.5f : 0.5f, Time = 0.1f,
                        LineAx = p.x, LineAy = p.y, LineAz = p.z,
                        LineBx = p.x, LineBy = p.y, LineBz = p.z,
                        StartX = p.x, StartY = p.y, StartZ = p.z,
                        TargetX = p.x, TargetY = p.y + 2, TargetZ = p.z
                    }
                };
            }
            return null;
        }
    }
}
#endif
