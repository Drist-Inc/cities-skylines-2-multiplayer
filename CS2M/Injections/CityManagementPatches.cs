using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.City;
using CS2M.Commands.Data.Tools;
using CS2M.Commands.Handler.City;
using CS2M.Networking;
using CS2M.Systems;
using Game.Areas;
using Game.City;
using Game.Economy;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Game.UI.InGame;
using HarmonyLib;
using Unity.Entities;
using UnityEngine;

namespace CS2M.Injections
{
    internal static class CityPatchGuard
    {
        // The game is visible during catch-up. Allow authoritative replay, but
        // block local panel writes before they can change the client's world.
        internal static bool AllowPanelChange() => !Command.IsMultiplayerActive ||
            !NetworkInterface.Instance.LocalPlayer.WaitingForEdits || IgnoreHelper.Instance.IsIgnored();

        internal static bool PrepareTaxChange(TaxSystem tax)
        {
            if (!Command.IsMultiplayerActive) return true;
            if (!AllowPanelChange()) return false;
            // A paused client can replay panel edits before TaxSystem.OnUpdate.
            // The setters clamp against cached limits, initially [0, 0]. The
            // game's getter initializes them from the loaded city's prefab.
            tax.GetTaxParameterData();
            return true;
        }

        public static bool ShouldSend()
        {
            return Command.IsMultiplayerActive &&
                   !IgnoreHelper.Instance.IsIgnored() &&
                   NetworkInterface.Instance.LocalPlayer.PlayerStatus == PlayerStatus.PLAYING;
        }

        public static void BroadcastServiceDistricts(Entity owner)
        {
            if (!ShouldSend() || owner == Entity.Null) return;
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetNetId(owner, out ulong ownerNetId)) return;

            EntityManager em = world.EntityManager;
            if (!em.Exists(owner)) return;

            List<ulong> districts = null;
            if (em.HasBuffer<ServiceDistrict>(owner))
            {
                DynamicBuffer<ServiceDistrict> buf = em.GetBuffer<ServiceDistrict>(owner, true);
                districts = new List<ulong>(buf.Length);
                for (int i = 0; i < buf.Length; i++)
                {
                    // This is a replacement, so omitting an unresolved district
                    // would remove it on every other peer.
                    if (!registry.TryGetNetId(buf[i].m_District, out ulong dId)) return;
                    districts.Add(dId);
                }
            }

            List<ulong> overlayDistricts = null;
            if (em.HasBuffer<ServiceOverlayDistrict>(owner))
            {
                DynamicBuffer<ServiceOverlayDistrict> buf = em.GetBuffer<ServiceOverlayDistrict>(owner, true);
                overlayDistricts = new List<ulong>(buf.Length);
                for (int i = 0; i < buf.Length; i++)
                {
                    if (!registry.TryGetNetId(buf[i].m_District, out ulong dId)) return;
                    overlayDistricts.Add(dId);
                }
            }

            if (districts != null || overlayDistricts != null)
            {
                CommandInternal.Instance.SendToAll(new ServiceDistrictSyncCommand
                {
                    TargetNetId = ownerNetId,
                    DistrictNetIds = districts,
                    OverlayDistrictNetIds = overlayDistricts
                });
            }
        }

        public static void BroadcastVehicleModels(Entity route)
        {
            if (!ShouldSend() || route == Entity.Null) return;
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            var prefabs = world?.GetOrCreateSystemManaged<PrefabTableSystem>();
            if (registry == null || prefabs == null || !registry.TryGetNetId(route, out ulong routeNetId)) return;

            EntityManager em = world.EntityManager;
            if (!em.Exists(route) || !em.HasBuffer<VehicleModel>(route)) return;

            DynamicBuffer<VehicleModel> buf = em.GetBuffer<VehicleModel>(route, true);
            var models = new List<VehicleModelEntry>(buf.Length);
            for (int i = 0; i < buf.Length; i++)
            {
                var model = buf[i];
                NetPrefabKey pKey = null, sKey = null;
                if (model.m_PrimaryPrefab != Entity.Null && !prefabs.TryGetPrefabKey(model.m_PrimaryPrefab, out pKey)) return;
                if (model.m_SecondaryPrefab != Entity.Null && !prefabs.TryGetPrefabKey(model.m_SecondaryPrefab, out sKey)) return;
                if (pKey == null && sKey == null) return;
                models.Add(new VehicleModelEntry { Primary = pKey, Secondary = sKey });
            }

            CommandInternal.Instance.SendToAll(new VehicleModelSyncCommand
            {
                TargetNetId = routeNetId,
                Models = models
            });
        }
    }

    [HarmonyPatch(typeof(TaxSystem), nameof(TaxSystem.TaxRate), MethodType.Setter)]
    internal static class TaxSetTotalPatch
    {
        private static bool Prefix(TaxSystem __instance) => CityPatchGuard.PrepareTaxChange(__instance);

        private static void Postfix(int __0)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new TaxRateCommand { Kind = TaxChangeKind.Total, Rate = __0 });
        }
    }

    [HarmonyPatch(typeof(TaxSystem), nameof(TaxSystem.SetTaxRate))]
    internal static class TaxSetAreaPatch
    {
        private static bool Prefix(TaxSystem __instance) => CityPatchGuard.PrepareTaxChange(__instance);

        public static void Postfix(TaxAreaType areaType, int rate)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new TaxRateCommand
            {
                Kind = TaxChangeKind.Area,
                Key = (int)areaType,
                Rate = rate
            });
        }
    }

    [HarmonyPatch(typeof(TaxSystem), nameof(TaxSystem.SetResidentialTaxRate))]
    internal static class TaxSetResidentialPatch
    {
        private static bool Prefix(TaxSystem __instance) => CityPatchGuard.PrepareTaxChange(__instance);

        public static void Postfix(int jobLevel, int rate)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new TaxRateCommand
            {
                Kind = TaxChangeKind.ResidentialJobLevel,
                Key = jobLevel,
                Rate = rate
            });
        }
    }

    [HarmonyPatch(typeof(TaxSystem), nameof(TaxSystem.SetCommercialTaxRate))]
    internal static class TaxSetCommercialPatch
    {
        private static bool Prefix(TaxSystem __instance) => CityPatchGuard.PrepareTaxChange(__instance);

        public static void Postfix(Resource resource, int rate)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new TaxRateCommand
            {
                Kind = TaxChangeKind.CommercialResource,
                ResourceKey = (long)resource,
                Rate = rate
            });
        }
    }

    [HarmonyPatch(typeof(TaxSystem), nameof(TaxSystem.SetIndustrialTaxRate))]
    internal static class TaxSetIndustrialPatch
    {
        private static bool Prefix(TaxSystem __instance) => CityPatchGuard.PrepareTaxChange(__instance);

        public static void Postfix(Resource resource, int rate)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new TaxRateCommand
            {
                Kind = TaxChangeKind.IndustrialResource,
                ResourceKey = (long)resource,
                Rate = rate
            });
        }
    }

    [HarmonyPatch(typeof(TaxSystem), nameof(TaxSystem.SetOfficeTaxRate))]
    internal static class TaxSetOfficePatch
    {
        private static bool Prefix(TaxSystem __instance) => CityPatchGuard.PrepareTaxChange(__instance);

        public static void Postfix(Resource resource, int rate)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new TaxRateCommand
            {
                Kind = TaxChangeKind.OfficeResource,
                ResourceKey = (long)resource,
                Rate = rate
            });
        }
    }

    [HarmonyPatch(typeof(CityServiceBudgetSystem), nameof(CityServiceBudgetSystem.SetServiceBudget))]
    internal static class ServiceBudgetPatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        public static void Postfix(Entity servicePrefab, int percentage)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            var prefabs = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<PrefabTableSystem>();
            if (prefabs != null && prefabs.TryGetPrefabKey(servicePrefab, out NetPrefabKey key))
            {
                CommandInternal.Instance.SendToAll(new ServiceBudgetCommand
                {
                    ServicePrefab = key,
                    Percentage = percentage
                });
            }
        }
    }

    [HarmonyPatch(typeof(ServiceFeeSystem), nameof(ServiceFeeSystem.SetFee))]
    internal static class ServiceFeePatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        public static void Postfix(PlayerResource resource, float value)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new ServiceFeeCommand
            {
                Resource = (int)resource,
                Amount = value
            });
        }
    }

    [HarmonyPatch(typeof(LoanSystem), nameof(LoanSystem.ChangeLoan))]
    internal static class LoanChangePatch
    {
        private static bool Prefix(int amount)
        {
            if (!CityPatchGuard.AllowPanelChange()) return false;
            if (Command.CurrentRole != MultiplayerRole.Client || !CityPatchGuard.ShouldSend()) return true;
            // Only the host clamps and books the loan. Its next sample
            // contains both the updated principal and the resulting balance.
            CommandInternal.Instance.SendToServer(new LoanChangeCommand { Amount = amount });
            return false;
        }
    }

    [HarmonyPatch(typeof(DevTreeSystem), nameof(DevTreeSystem.Purchase), new[] { typeof(Entity) })]
    internal static class DevTreePurchasePatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        public static void Postfix(Entity node)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            var prefabs = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<PrefabTableSystem>();
            if (prefabs != null && prefabs.TryGetPrefabKey(node, out NetPrefabKey key))
            {
                CommandInternal.Instance.SendToAll(new DevTreePurchaseCommand { NodePrefab = key });
            }
        }
    }

    [HarmonyPatch(typeof(MapTilePurchaseSystem), nameof(MapTilePurchaseSystem.UnlockTile))]
    internal static class MapTileUnlockPatch
    {
        private static void Prefix(EntityManager __0, Entity __1, out bool __state)
        {
            __state = Command.CurrentRole == MultiplayerRole.Server && CityPatchGuard.ShouldSend() &&
                MapTilePurchaseHandler.IsLockedTile(__0, __1);
        }

        private static void Postfix(EntityManager __0, Entity __1, bool __state)
        {
            if (!__state || __0.HasComponent<Game.Common.Native>(__1)) return;
            var registry = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry != null && registry.TryGetNetId(__1, out ulong netId))
            {
                CommandInternal.Instance.SendToAll(new MapTileUnlockCommand { TileNetId = netId });
            }
        }
    }

    [HarmonyPatch(typeof(MapTilePurchaseSystem), nameof(MapTilePurchaseSystem.PurchaseSelection))]
    internal static class MapTilePurchasePatch
    {
        private static readonly System.Action<MapTilePurchaseSystem> UpdateStatus =
            AccessTools.MethodDelegate<System.Action<MapTilePurchaseSystem>>(
                AccessTools.DeclaredMethod(typeof(MapTilePurchaseSystem), "UpdateStatus"));

        private static bool Prefix(MapTilePurchaseSystem __instance)
        {
            if (!CityPatchGuard.AllowPanelChange()) return false;
            if (Command.CurrentRole != MultiplayerRole.Client || !CityPatchGuard.ShouldSend()) return true;

            // Only the host spends city funds. Leave the selection intact until
            // the host confirms, so a stale quote can be reviewed and retried.
            UpdateStatus(__instance);
            if (__instance.status != TilePurchaseErrorFlags.None || __instance.cost < 0 ||
                !MapTilePurchaseHandler.GetSelections(__instance, true, out var selection)) return false;
            var registry = __instance.World.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return false;
            var ids = new List<ulong>(selection.Length);
            for (int i = 0; i < selection.Length; i++)
            {
                var tile = selection[i].m_Entity;
                if (!MapTilePurchaseHandler.IsLockedTile(__instance.EntityManager, tile)) continue;
                if (!registry.TryGetNetId(tile, out ulong id)) return false;
                ids.Add(id);
            }
            if (ids.Count != 0)
                CommandInternal.Instance.SendToServer(new MapTilePurchaseCommand
                {
                    TileNetIds = ids,
                    QuotedCost = __instance.cost
                });
            return false;
        }
    }

    [HarmonyPatch(typeof(VisualCustomizeSection), "OnToggleHistorical")]
    internal static class BuildingHistoricalPatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        private static void Postfix(VisualCustomizeSection __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            var world = __instance.World;
            var info = world.GetExistingSystemManaged<SelectedInfoUISystem>();
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (info == null || registry == null || !registry.TryGetNetId(info.selectedEntity, out ulong id) ||
                !BuildingHistoricalHandler.CanSet(world.EntityManager, info.selectedEntity)) return;
            var flags = world.EntityManager.GetComponentData<Game.Buildings.Building>(info.selectedEntity).m_Flags;
            CommandInternal.Instance.SendToAll(new BuildingHistoricalCommand
            {
                BuildingNetId = id,
                Historical = (flags & Game.Buildings.BuildingFlags.Historical) != 0
            });
        }
    }

    [HarmonyPatch(typeof(PoliciesUISystem), "ModifyPolicy")]
    internal static class PolicyModifyPatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        public static void Postfix(Entity target, Entity policy, bool active, float adjustment)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            World world = World.DefaultGameObjectInjectionWorld;
            var prefabs = world?.GetOrCreateSystemManaged<PrefabTableSystem>();
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            var city = world?.GetOrCreateSystemManaged<CitySystem>();
            if (prefabs == null || registry == null || city == null) return;

            if (!prefabs.TryGetPrefabKey(policy, out NetPrefabKey policyKey))
            {
                return;
            }

            bool isCity = target == city.City;
            ulong targetNetId = 0;
            if (!isCity && !registry.TryGetNetId(target, out targetNetId))
            {
                return;
            }

            CommandInternal.Instance.SendToAll(new PolicyModifyCommand
            {
                IsCityTarget = isCity,
                TargetNetId = targetNetId,
                PolicyPrefab = policyKey,
                Active = active,
                Adjustment = adjustment
            });
        }
    }

    // The toolbar writes CityConfigurationSystem.cityName directly. Patching the
    // property itself would also broadcast the name during save initialization.
    [HarmonyPatch(typeof(ToolbarBottomUISystem), "SetCityName")]
    internal static class CityNamePatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        private static void Postfix(string __0)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new CustomNameCommand { IsCityTarget = true, Name = __0 ?? string.Empty });
        }
    }

    [HarmonyPatch(typeof(NameSystem), nameof(NameSystem.SetCustomName))]
    internal static class CustomNamePatch
    {
        private static bool Prefix(Entity entity, string name, out CustomNameCommand __state)
        {
            __state = null;
            if (!CityPatchGuard.AllowPanelChange()) return false;
            if (!CityPatchGuard.ShouldSend() || entity == Entity.Null) return true;
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            var city = world?.GetOrCreateSystemManaged<CitySystem>();
            if (registry == null || city == null) return true;
            var cmd = new CustomNameCommand { Name = name ?? string.Empty };
            if (entity == city.City) cmd.IsCityTarget = true;
            else if (world.EntityManager.HasComponent<Game.Net.Aggregate>(entity))
            {
                cmd.StreetEdges = StreetName.Capture(registry, entity);
                if (cmd.StreetEdges == null) return Command.CurrentRole != MultiplayerRole.Client;
            }
            else if (registry.TryGetNetId(entity, out ulong id)) cmd.TargetNetId = id;
            else return true;

            if (Command.CurrentRole == MultiplayerRole.Client)
            {
                CommandInternal.Instance.SendToServer(cmd);
                return false;
            }
            __state = cmd;
            return true;
        }

        private static void Postfix(CustomNameCommand __state)
        {
            if (__state != null) CommandInternal.Instance.SendToClients(__state);
        }
    }

    [HarmonyPatch(typeof(TransportationOverviewUISystem), "SetLineColor")]
    internal static class RouteColorPatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        public static void Postfix(Entity entity, Color32 color)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            var registry = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry != null && registry.TryGetNetId(entity, out ulong netId))
            {
                CommandInternal.Instance.SendToAll(new RouteColorCommand
                {
                    RouteNetId = netId,
                    R = color.r,
                    G = color.g,
                    B = color.b,
                    A = color.a
                });
            }
        }
    }

    [HarmonyPatch(typeof(TransportationOverviewUISystem), "DeleteLine")]
    internal static class RouteDeletePatch
    {
        private static bool Prefix(TransportationOverviewUISystem __instance, Entity __0)
        {
            if (!CityPatchGuard.ShouldSend()) return true;
            DistrictDeletePatch.Request(__instance.World, __0, AreaRemoval.TransportLine);
            return false;
        }
    }

    [HarmonyPatch(typeof(DistrictsSection), nameof(DistrictsSection.RemoveServiceDistrict))]
    internal static class ServiceDistrictRemovePatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        public static void Postfix(DistrictsSection __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            Entity selected = __instance.World.GetExistingSystemManaged<SelectedInfoUISystem>().selectedEntity;
            CityPatchGuard.BroadcastServiceDistricts(selected);
        }
    }

    [HarmonyPatch(typeof(SelectVehiclesSection), "SelectVehicleModel")]
    internal static class SelectVehicleModelPatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        public static void Postfix(SelectVehiclesSection __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            Entity selected = __instance.World.GetExistingSystemManaged<SelectedInfoUISystem>().selectedEntity;
            CityPatchGuard.BroadcastVehicleModels(selected);
        }
    }

    [HarmonyPatch(typeof(SelectVehiclesSection), "DeselectVehicleModel")]
    internal static class DeselectVehicleModelPatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        public static void Postfix(SelectVehiclesSection __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            Entity selected = __instance.World.GetExistingSystemManaged<SelectedInfoUISystem>().selectedEntity;
            CityPatchGuard.BroadcastVehicleModels(selected);
        }
    }
}
