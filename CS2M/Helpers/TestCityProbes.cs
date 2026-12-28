#if CS2M_TEST_FAULTS
using System;
using System.Collections.Generic;
using CS2M.API.Networking;
using CS2M.Commands.Handler.City;
using CS2M.Networking;
using CS2M.Systems;
using Game.Areas;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Simulation;
using Game.Tools;
using Game.UI.InGame;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;

namespace CS2M.Helpers
{
    internal sealed partial class TestPipeServer
    {
        private static string ProbeCity(string[] parts, NetworkInterface network)
        {
            var player = network.LocalPlayer;
            if (Environment.GetEnvironmentVariable("CS2M_TEST_DISPOSABLE") != "1" ||
                !(player.PlayerType == PlayerType.CLIENT && player.Username == "TestClient" ||
                  player.PlayerType == PlayerType.SERVER && player.Username == "TestServer"))
                return "{\"ok\":false,\"error\":\"requires disposable test session\"}";
            if (player.PlayerStatus != PlayerStatus.PLAYING || ToolBusy(network))
                return "{\"ok\":false,\"error\":\"busy\"}";
            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return "{\"ok\":false,\"error\":\"no registry\"}";
            return parts[0].Equals("test_tiles", StringComparison.OrdinalIgnoreCase)
                ? ProbeTiles(parts, world, registry) : ProbeHistorical(parts, world, registry);
        }

        private static string ProbeTiles(string[] parts, World world, NetworkEntityRegistrySystem registry)
        {
            int count = 0;
            if (parts.Length != 1 && (parts.Length != 3 || parts[1] != "buy" ||
                !int.TryParse(parts[2], out count) || count < 1 || count > 8))
                return "{\"ok\":false,\"error\":\"usage: test_tiles [buy 1-8]\"}";
            var em = world.EntityManager;
            var system = world.GetExistingSystemManaged<MapTilePurchaseSystem>();
            var city = world.GetExistingSystemManaged<CitySystem>().City;
            var money = em.GetComponentData<PlayerMoney>(city);
            int permits = system.GetAvailableTiles();
            int owned = 0;
            var tiles = new List<Entity>();
            var ids = new List<ulong>();
            using (var query = em.CreateEntityQuery(ComponentType.ReadOnly<MapTile>(), ComponentType.ReadOnly<Area>(),
                       ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()))
            using (var all = query.ToEntityArray(Allocator.Temp))
            {
                foreach (var tile in all)
                {
                    if (!em.HasComponent<Native>(tile)) owned++;
                    else if (tiles.Count < count && em.HasBuffer<MapFeatureElement>(tile) &&
                        registry.TryGetNetId(tile, out ulong id))
                    {
                        tiles.Add(tile);
                        ids.Add(id);
                    }
                }
            }
            string state = $"\"owned\":{owned},\"permits\":{permits},\"money\":{money.money},\"unlimited\":{Bool(money.m_Unlimited)}";
            if (count == 0) return $"{{\"ok\":true,{state}}}";
            if (count > permits || tiles.Count != count)
                return $"{{\"ok\":false,\"error\":\"insufficient permits or tiles\",{state}}}";
            var tools = world.GetExistingSystemManaged<ToolSystem>();
            if (tools.activeTool is not DefaultToolSystem)
                return "{\"ok\":false,\"error\":\"active tool\"}";
            using var selections = em.CreateEntityQuery(ComponentType.ReadOnly<SelectionElement>());
            if (!selections.IsEmptyIgnoreFilter)
                return "{\"ok\":false,\"error\":\"existing selection\"}";
            Entity temporary = Entity.Null;
            try
            {
                system.selecting = true;
                if (!MapTilePurchaseHandler.GetSelections(system, false, out var selection))
                {
                    temporary = em.CreateEntity();
                    selection = em.AddBuffer<SelectionElement>(temporary);
                }
                if (selection.Length != 0) return "{\"ok\":false,\"error\":\"existing selection\"}";
                foreach (var tile in tiles) selection.Add(new SelectionElement { m_Entity = tile });
                // This is the same entry point as MapTilesUISystem.PurchaseMapTiles.
                system.PurchaseSelection();
                return $"{{\"ok\":{Bool(system.status == TilePurchaseErrorFlags.None)},\"status\":\"{system.status}\"," +
                       $"\"ids\":[{string.Join(",", ids)}],\"cost\":{system.cost},{state}}}";
            }
            finally
            {
                if (temporary != Entity.Null && em.Exists(temporary)) em.DestroyEntity(temporary);
                system.selecting = false;
            }
        }

        private static string ProbeHistorical(string[] parts, World world, NetworkEntityRegistrySystem registry)
        {
            var em = world.EntityManager;
            Entity building = Entity.Null;
            ulong id = 0;
            if (parts.Length == 1)
            {
                using var query = em.CreateEntityQuery(ComponentType.ReadOnly<Building>());
                using var all = query.ToEntityArray(Allocator.Temp);
                foreach (var candidate in all)
                    if (BuildingHistoricalHandler.CanSet(em, candidate) && registry.TryGetNetId(candidate, out id))
                    {
                        building = candidate;
                        break;
                    }
            }
            else if (parts.Length > 3 || (parts.Length == 3 && parts[2] != "toggle") ||
                     !ulong.TryParse(parts[1], out id) || !registry.TryGetEntity(id, out building))
                return "{\"ok\":false,\"error\":\"usage: test_historical [id [toggle]]\"}";
            if (building == Entity.Null || !BuildingHistoricalHandler.CanSet(em, building))
                return "{\"ok\":false,\"error\":\"no eligible zoned building\"}";
            if (parts.Length == 3)
            {
                var info = world.GetExistingSystemManaged<SelectedInfoUISystem>();
                var panel = world.GetExistingSystemManaged<VisualCustomizeSection>();
                if (info == null || panel == null) return "{\"ok\":false,\"error\":\"no panel\"}";
                var previous = info.selectedEntity;
                var refresh = AccessTools.DeclaredMethod(typeof(SelectedInfoUISystem), "RefreshSelection");
                try
                {
                    info.SetSelection(building);
                    refresh.Invoke(info, null);
                    if (info.selectedEntity != building) return "{\"ok\":false,\"error\":\"selection rejected\"}";
                    AccessTools.DeclaredMethod(typeof(VisualCustomizeSection), "OnToggleHistorical").Invoke(panel, null);
                }
                finally
                {
                    info.SetSelection(previous);
                    refresh.Invoke(info, null);
                }
            }
            var flags = em.GetComponentData<Building>(building).m_Flags;
            return $"{{\"ok\":true,\"id\":{id},\"historical\":{Bool((flags & BuildingFlags.Historical) != 0)}}}";
        }
    }
}
#endif
