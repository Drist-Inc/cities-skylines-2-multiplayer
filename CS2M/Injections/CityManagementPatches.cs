using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.City;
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
                    if (registry.TryGetNetId(buf[i].m_District, out ulong dId))
                    {
                        districts.Add(dId);
                    }
                }
            }

            List<ulong> overlayDistricts = null;
            if (em.HasBuffer<ServiceOverlayDistrict>(owner))
            {
                DynamicBuffer<ServiceOverlayDistrict> buf = em.GetBuffer<ServiceOverlayDistrict>(owner, true);
                overlayDistricts = new List<ulong>(buf.Length);
                for (int i = 0; i < buf.Length; i++)
                {
                    if (registry.TryGetNetId(buf[i].m_District, out ulong dId))
                    {
                        overlayDistricts.Add(dId);
                    }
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
                prefabs.TryGetPrefabKey(buf[i].m_PrimaryPrefab, out NetPrefabKey pKey);
                prefabs.TryGetPrefabKey(buf[i].m_SecondaryPrefab, out NetPrefabKey sKey);
                models.Add(new VehicleModelEntry { Primary = pKey, Secondary = sKey });
            }

            CommandInternal.Instance.SendToAll(new VehicleModelSyncCommand
            {
                TargetNetId = routeNetId,
                Models = models
            });
        }
    }

    [HarmonyPatch(typeof(TaxSystem), nameof(TaxSystem.SetTaxRate))]
    internal static class TaxSetAreaPatch
    {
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
        public static void Postfix(int amount)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            CommandInternal.Instance.SendToAll(new LoanChangeCommand { Amount = amount });
        }
    }

    [HarmonyPatch(typeof(DevTreeSystem), nameof(DevTreeSystem.Purchase), new[] { typeof(Entity) })]
    internal static class DevTreePurchasePatch
    {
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
        public static void Postfix(Entity area)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            var registry = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry != null && registry.TryGetNetId(area, out ulong netId))
            {
                CommandInternal.Instance.SendToAll(new MapTileUnlockCommand { TileNetId = netId });
            }
        }
    }

    [HarmonyPatch(typeof(PoliciesUISystem), "ModifyPolicy")]
    internal static class PolicyModifyPatch
    {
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

    [HarmonyPatch(typeof(NameSystem), nameof(NameSystem.SetCustomName))]
    internal static class CustomNamePatch
    {
        public static void Postfix(Entity entity, string name)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            var city = world?.GetOrCreateSystemManaged<CitySystem>();
            if (registry == null || city == null) return;

            bool isCity = entity == city.City;
            ulong targetNetId = 0;
            if (!isCity && !registry.TryGetNetId(entity, out targetNetId))
            {
                return;
            }

            CommandInternal.Instance.SendToAll(new CustomNameCommand
            {
                IsCityTarget = isCity,
                TargetNetId = targetNetId,
                Name = name ?? string.Empty
            });
        }
    }

    [HarmonyPatch(typeof(TransportationOverviewUISystem), "SetLineColor")]
    internal static class RouteColorPatch
    {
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
        public static void Prefix(Entity entity)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            var registry = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry != null && registry.TryGetNetId(entity, out ulong netId))
            {
                CommandInternal.Instance.SendToAll(new EntityDeleteCommand { TargetNetId = netId });
            }
        }
    }

    [HarmonyPatch(typeof(DistrictsSection), nameof(DistrictsSection.RemoveServiceDistrict))]
    internal static class ServiceDistrictRemovePatch
    {
        public static void Postfix(DistrictsSection __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            Entity selected = Traverse.Create(__instance).Property<Entity>("selectedEntity").Value;
            CityPatchGuard.BroadcastServiceDistricts(selected);
        }
    }

    [HarmonyPatch(typeof(SelectVehiclesSection), "SelectVehicleModel")]
    internal static class SelectVehicleModelPatch
    {
        public static void Postfix(SelectVehiclesSection __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            Entity selected = Traverse.Create(__instance).Property<Entity>("selectedEntity").Value;
            CityPatchGuard.BroadcastVehicleModels(selected);
        }
    }

    [HarmonyPatch(typeof(SelectVehiclesSection), "DeselectVehicleModel")]
    internal static class DeselectVehicleModelPatch
    {
        public static void Postfix(SelectVehiclesSection __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            Entity selected = Traverse.Create(__instance).Property<Entity>("selectedEntity").Value;
            CityPatchGuard.BroadcastVehicleModels(selected);
        }
    }
}
