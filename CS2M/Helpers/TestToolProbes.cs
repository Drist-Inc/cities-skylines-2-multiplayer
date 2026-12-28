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
            if (verb == "test_ground") return ProbeGround(world);
            if (verb == "test_zones") return ProbeZones(world.EntityManager);
            if (ToolBusy(net)) return "{\"ok\":false,\"error\":\"busy\"}";
            var em = world.EntityManager;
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

        private static string ProbeGround(World world)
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
            var terrain = world.GetExistingSystemManaged<TerrainSystem>().GetHeightData();
            ulong hash = ProbeSeed;
            int count = 0;
            foreach (var tile in ranges)
            for (int z = tile.z0; z < tile.z1; z++)
            for (int x = tile.x0; x < tile.x1; x++)
            {
                float height = TerrainUtils.SampleHeight(ref terrain, new float3(x * step, 0, z * step));
                if (!math.isfinite(height)) return "{\"ok\":false,\"error\":\"invalid terrain\"}";
                hash = ProbeMix(ProbeMix(ProbeMix(hash, x), z), (int)math.round(height * 1000f));
                count++;
            }
            return $"{{\"ok\":true,\"tiles\":{tiles.Length},\"step\":{step},\"count\":{count},\"hash\":\"{hash:X16}\"}}";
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
