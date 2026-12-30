#if CS2M_TEST_FAULTS
using System;
using System.Collections.Generic;
using System.Globalization;
using Colossal.Mathematics;
using CS2M.API.Networking;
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
using PlacementFlags = Game.Objects.PlacementFlags;
using Transform = Game.Objects.Transform;

namespace CS2M.Helpers
{
    internal sealed partial class TestPipeServer
    {
        private static string ProbeBuildings(string[] parts, NetworkInterface net)
        {
            var local = net.LocalPlayer;
            if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                !(local.PlayerType == PlayerType.CLIENT && local.Username == "TestClient" ||
                  local.PlayerType == PlayerType.SERVER && local.Username == "TestServer"))
                return "{\"ok\":false,\"error\":\"requires a disposable test city\"}";
            var world = World.DefaultGameObjectInjectionWorld;
            string verb = parts[0].ToLowerInvariant();
            if (world == null || !world.IsCreated || local.PlayerStatus != PlayerStatus.PLAYING)
                return "{\"ok\":false,\"error\":\"no city\"}";
            if (verb == "test_ground") return ProbeGround(world, parts);
            if (verb == "test_zones") return ProbeZones(world.EntityManager);
            if (ToolBusy(net)) return "{\"ok\":false,\"error\":\"busy\"}";
            var em = world.EntityManager;
            if (verb == "test_child_drift")
            {
                bool find = parts.Length == 2 && parts[1] == "find";
                if (parts.Length != 1 && !find || local.PlayerType != PlayerType.CLIENT ||
                    !SectorRepair.CanInspect(net) || net.PlayerListJoined.Count != 2 ||
                    !net.PlayerListJoined.Exists(p => p.Username == "TestServer"))
                    return "{\"ok\":false,\"error\":\"requires the idle test pair\"}";
                var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                var table = world.GetExistingSystemManaged<PrefabTableSystem>();
                // Plains assigns different IDs on each start. Pick the nearest
                // eligible pair at each incident site, independent of ECS order.
                var poles = new List<(float distance, ulong id)>();
                var bushes = new List<(float distance, ulong id)>();
                using var children = em.CreateEntityQuery(ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<Game.Objects.Static>(), ComponentType.ReadOnly<Transform>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
                using var candidates = children.ToEntityArray(Allocator.Temp);
                foreach (var item in candidates)
                {
                    var parent = em.GetComponentData<Owner>(item).m_Owner;
                    if (!em.Exists(parent)) continue;
                    bool pole = em.HasComponent<Game.Net.Node>(parent) || em.HasComponent<Game.Net.Edge>(parent);
                    if (!pole && !em.HasComponent<Game.Buildings.Building>(parent)) continue;
                    var target = pole ? new float2(-680.56f, 871.32f) : new float2(-126.16f, -3693.28f);
                    float distance = math.distancesq(em.GetComponentData<Transform>(item).m_Position.xz, target);
                    if (!(distance <= 64 * 64)) continue;
                    var prefab = table.GetPrefabDebugName(em.GetComponentData<PrefabRef>(item).m_Prefab);
                    if (pole ? prefab != "StaticObjectPrefab:TrainPowerPole01" :
                        prefab?.StartsWith("StaticObjectPrefab:GreenBush", StringComparison.Ordinal) != true) continue;
                    if (!registry.TryGetNetId(item, out var id) || !registry.TryGetEntity(id, out var bound) ||
                        bound != item) continue;
                    // Rotation is only returned for verified, restorable leaves.
                    var row = registry.ReadSectorRecord(id, 1);
                    if (row == null || !row.CanBind || !ChildPose.ValidRotation(row.Rotation)) continue;
                    (pole ? poles : bushes).Add((distance, id));
                }
                if (poles.Count < 2 || bushes.Count < 2)
                    return "{\"ok\":false,\"error\":\"expected two Plains train poles and two building bushes\"}";
                poles.Sort();
                bushes.Sort();
                var ids = new[] { poles[0].id, poles[1].id, bushes[0].id, bushes[1].id };
                var targets = $"\"ids\":[{string.Join(",", ids)}]";
                if (find) return $"{{\"ok\":true,{targets}}}";

                var deltas = new[] { new float3(.1428223f, .000061f, .1414185f), new float3(-.1116333f, 0, -.1671143f),
                    new float3(0, -.125f, 0), new float3(0, -.1123657f, 0) };
                var moves = new List<(Entity, Transform)>();
                for (int i = 0; i < ids.Length; i++)
                {
                    if (!registry.TryGetEntity(ids[i], out var item))
                        return "{\"ok\":false,\"error\":\"unexpected Plains objects\"}";
                    var t = em.GetComponentData<Transform>(item);
                    t.m_Position += deltas[i];
                    t.m_Rotation = math.mul(quaternion.RotateY(.04f), t.m_Rotation);
                    moves.Add((item, t));
                }
                foreach (var (child, t) in moves) em.SetComponentData(child, t);
                return $"{{\"ok\":true,{targets},\"shifted\":{moves.Count}}}";
            }
            var prefabs = world.GetExistingSystemManaged<PrefabSystem>();
            var center = new float2();
            if (verb != "test_buildings")
            {
                if (parts.Length < 4 ||
                    !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out center.x) ||
                    !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out center.y) ||
                    !math.all(math.isfinite(center)) || math.cmax(math.abs(center)) > 4096f)
                    return "{\"ok\":false,\"error\":\"invalid building coordinates\"}";
                if (verb == "nearby_buildings")
                {
                    if (parts.Length != 4 ||
                        !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float radius) ||
                        !math.isfinite(radius) || radius < 0 || radius > 256f)
                        return "{\"ok\":false,\"error\":\"invalid building radius\"}";
                    return NearbyBuildings(world, prefabs, center, radius);
                }
            }

            string requested = verb == "place_building" ? string.Join(" ", parts, 3, parts.Length - 3) : null;
            var names = new List<string>();
            Entity selected = Entity.Null;
            int2 size = default;
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<PrefabData>(),
                ComponentType.ReadOnly<BuildingData>(), ComponentType.ReadOnly<PlaceableObjectData>(),
                ComponentType.Exclude<SpawnableBuildingData>(), ComponentType.Exclude<BuildingExtensionData>(),
                ComponentType.Exclude<SignatureBuildingData>(), ComponentType.Exclude<ServiceUpgradeData>(),
                ComponentType.Exclude<PlaceholderBuildingData>(), ComponentType.Exclude<AssetStampData>());
            using var entities = query.ToEntityArray(Allocator.Temp);
            foreach (var e in entities)
            {
                var name = prefabs.GetPrefabName(e);
                if (requested != null && requested != name) continue;
                if (prefabs.GetPrefab<PrefabBase>(e) is not BuildingPrefab) continue;
                var building = em.GetComponentData<BuildingData>(e);
                var flags = em.GetComponentData<PlaceableObjectData>(e).m_Flags;
                const PlacementFlags special = PlacementFlags.Shoreline | PlacementFlags.Underwater |
                    PlacementFlags.Floating | PlacementFlags.Waterway | PlacementFlags.OwnerSide |
                    PlacementFlags.NetObject | PlacementFlags.RoadNode | PlacementFlags.RoadEdge |
                    PlacementFlags.Attached | PlacementFlags.Hanging | PlacementFlags.Wall | PlacementFlags.Unique;
                if ((flags & special) != 0 || math.any(building.m_LotSize <= 0)) continue;
                var meters = building.m_LotSize * 8;
                bool locked = em.HasComponent<Locked>(e) && em.IsComponentEnabled<Locked>(e);
                bool road = (building.m_Flags & (BuildingFlags.RequireRoad | BuildingFlags.RequireAccess)) != 0 ||
                    (flags & (PlacementFlags.RoadSide | PlacementFlags.RequirePedestrian)) != 0;
                // ObjectToolBaseSystem emits separate definitions for these buffers.
                // Never place a partial asset under the name of the whole building.
                bool simple = (!em.HasBuffer<SubNet>(e) || em.GetBuffer<SubNet>(e, true).Length == 0) &&
                              (!em.HasBuffer<SubArea>(e) || em.GetBuffer<SubArea>(e, true).Length == 0);
                if (requested == null)
                {
                    string category = em.HasComponent<FirewatchTowerData>(e) ? "firewatch" :
                        em.HasComponent<WindPoweredData>(e) ? "wind" :
                        em.HasComponent<WaterTowerData>(e) ? "waterTower" : "building";
                    names.Add($"{{\"prefab\":\"{Escape(name)}\",\"category\":\"{category}\",\"width\":{meters.x},\"depth\":{meters.y},\"locked\":{Bool(locked)},\"requiresRoad\":{Bool(road)},\"simple\":{Bool(simple)}}}");
                    continue;
                }
                if (selected != Entity.Null) return "{\"ok\":false,\"error\":\"ambiguous building prefab\"}";
                if (locked || !simple) return "{\"ok\":false,\"error\":\"locked or composite building\"}";
                selected = e;
                size = meters;
            }
            if (requested == null) return $"{{\"ok\":true,\"items\":[{string.Join(",", names)}]}}";
            if (selected == Entity.Null) return "{\"ok\":false,\"error\":\"no exact building prefab\"}";
            if (!EmptyBuildingSite(em, center, (float2)size * 0.5f))
                return "{\"ok\":false,\"error\":\"occupied building site\"}";

            var terrain = world.GetExistingSystemManaged<TerrainSystem>().GetHeightData();
            var pos = new float3(center.x, 0, center.y);
            pos.y = TerrainUtils.SampleHeight(ref terrain, pos);
            if (!math.isfinite(pos.y)) return "{\"ok\":false,\"error\":\"invalid terrain\"}";
            var def = em.CreateEntity();
            try
            {
                em.AddComponentData(def, new CreationDefinition { m_Prefab = selected, m_RandomSeed = 4242 });
                em.AddComponentData(def, new ObjectDefinition
                {
                    m_Position = pos, m_LocalPosition = pos,
                    m_Rotation = quaternion.identity, m_LocalRotation = quaternion.identity,
                    m_Scale = new float3(1f), m_Intensity = 1f,
                    m_ParentMesh = -1, m_PrefabSubIndex = -1, m_Probability = 100
                });
                return RunTestTool(world, def, "ObjectTool", requested);
            }
            finally
            {
                if (em.Exists(def)) em.DestroyEntity(def);
            }
        }

        // Compare world coordinates and values independently of entity order and NetIds.
        private const ulong ProbeSeed = 14695981039346656037UL;
        private static ulong ProbeMix(ulong hash, int value) => unchecked((hash ^ (uint)value) * 1099511628211UL);

        private static string ProbeGround(World world, string[] parts)
        {
            const int step = 4;
            using var query = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Game.Areas.MapTile>(),
                ComponentType.ReadOnly<Game.Areas.Geometry>(), ComponentType.Exclude<Native>(),
                ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            using var tiles = query.ToComponentDataArray<Game.Areas.Geometry>(Allocator.Temp);
            if (tiles.Length == 0) return "{\"ok\":false,\"error\":\"no owned tiles\"}";

            var ranges = new List<(int x0, int z0, int x1, int z1)>(tiles.Length);
            foreach (var tile in tiles)
            {
                var min = (int2)math.ceil(tile.m_Bounds.min.xz / step);
                var max = (int2)math.ceil(tile.m_Bounds.max.xz / step);
                ranges.Add((min.x, min.y, max.x, max.y));
            }
            ranges.Sort();
            // The extreme Plains repro leaves the purchased tiles. Also
            // sample the full corridor to the furthest control point.
            if (parts.Length is 2 or 3 && parts[1] == "extended")
            {
                for (int z = -4096; z < 0; z += 1024)
                    for (int x = -1024; x < 1024; x += 1024)
                        ranges.Add((x / step, z / step, (x + 1024) / step, (z + 1024) / step));
                parts = parts.Length == 2 ? new[] { parts[0] } : new[] { parts[0], parts[2] };
            }
            var terrain = world.GetExistingSystemManaged<TerrainSystem>().GetHeightData();
            if (parts.Length == 4 && parts[1] == "raw" && int.TryParse(parts[2], out var px) &&
                int.TryParse(parts[3], out var pz) && px >= 0 && px < terrain.resolution.x &&
                pz >= 0 && pz < terrain.heights.Length / terrain.resolution.x)
            {
                int value = terrain.heights[pz * terrain.resolution.x + px];
                return $"{{\"ok\":true,\"x\":{px},\"z\":{pz},\"value\":{value}}}";
            }
            // An optional tile index gives the test runner a bounded coordinate grid.
            // Compare before/after deltas even when the initial save already differed.
            var sample = -1;
            if (parts.Length != 1 && (parts.Length != 2 || !int.TryParse(parts[1], out sample) ||
                sample < 0 || sample >= ranges.Count))
                return "{\"ok\":false,\"error\":\"invalid tile\"}";
            List<int> values = null;
            if (sample >= 0)
            {
                var range = ranges[sample];
                long size = (long)(range.x1 - range.x0) * (range.z1 - range.z0);
                if (size <= 0 || size > 65536) return "{\"ok\":false,\"error\":\"invalid tile size\"}";
                values = new List<int>((int)size);
                ranges.Clear();
                ranges.Add(range);
            }
            ulong hash = ProbeSeed;
            int count = 0;
            foreach (var tile in ranges)
            for (int z = tile.z0; z < tile.z1; z++)
            for (int x = tile.x0; x < tile.x1; x++)
            {
                float height = TerrainUtils.SampleHeight(ref terrain, new float3(x * step, 0, z * step));
                if (!math.isfinite(height)) return "{\"ok\":false,\"error\":\"invalid terrain\"}";
                int mm = (int)math.round(height * 1000f);
                values?.Add(mm);
                hash = ProbeMix(ProbeMix(ProbeMix(hash, x), z), mm);
                count++;
            }
            if (values != null)
            {
                var r = ranges[0];
                return $"{{\"ok\":true,\"x\":{r.x0 * step},\"z\":{r.z0 * step},\"width\":{r.x1 - r.x0}," +
                    $"\"step\":{step},\"hash\":\"{hash:X16}\",\"mm\":[{string.Join(",", values)}]}}";
            }
            return $"{{\"ok\":true,\"tiles\":{ranges.Count},\"step\":{step},\"count\":{count},\"hash\":\"{hash:X16}\"}}";
        }

        private static string ProbeZones(EntityManager em)
        {
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<Block>(), ComponentType.ReadOnly<Cell>(),
                ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            using var blocks = query.ToEntityArray(Allocator.Temp);
            var active = new List<(int x, int z, int zone)>();
            foreach (var e in blocks)
            {
                var block = em.GetComponentData<Block>(e);
                var cells = em.GetBuffer<Cell>(e, true);
                int width = block.m_Size.x;
                if (width <= 0 || block.m_Size.y <= 0) continue;
                if (cells.Length / width < block.m_Size.y) return "{\"ok\":false,\"error\":\"incomplete zone block\"}";
                for (int y = 0; y < block.m_Size.y; y++)
                for (int x = 0; x < width; x++)
                {
                    var cell = cells[y * width + x];
                    // Same visible, non-shared cell as ZoneUtils.GetColorIndex.
                    if (cell.m_Zone.Equals(ZoneType.None) ||
                        (cell.m_State & (CellFlags.Visible | CellFlags.Shared)) != CellFlags.Visible) continue;
                    var p = ZoneUtils.GetCellPosition(block, new int2(x, y));
                    var cm = (int2)math.round(p.xz * 100f);
                    active.Add((cm.x, cm.y, cell.m_Zone.m_Index));
                }
            }
            active.Sort();
            ulong hash = ProbeSeed;
            foreach (var cell in active) hash = ProbeMix(ProbeMix(ProbeMix(hash, cell.x), cell.z), cell.zone);
            return $"{{\"ok\":true,\"count\":{active.Count},\"hash\":\"{hash:X16}\"}}";
        }

        private static bool EmptyBuildingSite(EntityManager em, float2 center, float2 halfSize)
        {
            // Avoid clearing trees or existing objects as a side effect of the probe.
            // The game's normal preview still validates placement and terrain.
            using var objects = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.Static>(),
                ComponentType.ReadOnly<Transform>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            objects.CompleteDependency();
            var type = em.GetComponentTypeHandle<Transform>(true);
            using var chunks = objects.ToArchetypeChunkArray(Allocator.Temp);
            foreach (var chunk in chunks)
            {
                var transforms = chunk.GetNativeArray(ref type);
                for (int i = 0; i < transforms.Length; ++i)
                    if (math.all(math.abs(transforms[i].m_Position.xz - center) <= halfSize + 1f)) return false;
            }
            using var roads = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Net.Road>(),
                ComponentType.ReadOnly<Game.Net.Curve>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            using var curves = roads.ToComponentDataArray<Game.Net.Curve>(Allocator.Temp);
            foreach (var curve in curves)
                if (MathUtils.Distance(curve.m_Bezier.xz, center, out float _) < math.cmin(halfSize)) return false;
            return true;
        }

        private static string NearbyBuildings(World world, PrefabSystem prefabs, float2 center, float radius)
        {
            var em = world.EntityManager;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var items = new List<string>();
            using var query = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Buildings.Building>(),
                ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Owner>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            using var buildings = query.ToEntityArray(Allocator.Temp);
            foreach (var entity in buildings)
            {
                var p = em.GetComponentData<Transform>(entity).m_Position;
                if (math.distancesq(p.xz, center) > radius * radius) continue;
                string prefab = prefabs.GetPrefabName(em.GetComponentData<PrefabRef>(entity).m_Prefab);
                // An unbound building must remain visible as a failed test.
                if (!registry.TryGetNetId(entity, out ulong id) ||
                    !registry.TryGetEntity(id, out var bound) || bound != entity) id = 0;
                string key = registry.GetCanonicalKey(entity);
                items.Add(FormattableString.Invariant($"{{\"prefab\":\"{Escape(prefab)}\",\"x\":{p.x:R},\"y\":{p.y:R},\"z\":{p.z:R},\"netId\":{id},\"key\":\"{Escape(key)}\"}}"));
            }
            items.Sort(StringComparer.Ordinal);
            return $"{{\"ok\":true,\"count\":{items.Count},\"items\":[{string.Join(",", items)}]}}";
        }
    }
}
#endif
