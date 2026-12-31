using System;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.City;
using CS2M.Systems;
using Game.Areas;
using Game.City;
using Game.Common;
using Game.Economy;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Game.UI.InGame;
using HarmonyLib;
using Unity.Entities;
using UnityEngine;

namespace CS2M.Commands.Handler.City
{
    public class TaxRateHandler : CommandHandler<TaxRateCommand>
    {
        public TaxRateHandler() { TransactionCmd = false; RelayOnServer = true; }

        // The panel completes TaxSystem.Readers before writing the native array,
        // then refreshes the affected rates, limits and income estimates.
        private static readonly Action<TaxationUISystem, int> SetTotal =
            AccessTools.MethodDelegate<Action<TaxationUISystem, int>>(
                AccessTools.DeclaredMethod(typeof(TaxationUISystem), "SetTaxRate"));
        private static readonly Action<TaxationUISystem, int, int> SetArea =
            AccessTools.MethodDelegate<Action<TaxationUISystem, int, int>>(
                AccessTools.DeclaredMethod(typeof(TaxationUISystem), "SetAreaTaxRate"));
        private static readonly Action<TaxationUISystem, int, int, int> SetResource =
            AccessTools.MethodDelegate<Action<TaxationUISystem, int, int, int>>(
                AccessTools.DeclaredMethod(typeof(TaxationUISystem), "SetResourceTaxRate"));

        internal static bool TryGetTarget(TaxRateCommand cmd, out int area, out int resource)
        {
            area = 0;
            resource = -1;
            switch (cmd.Kind)
            {
                case TaxChangeKind.Total:
                    return true;
                case TaxChangeKind.Area:
                    area = cmd.Key;
                    return area >= (int)TaxAreaType.Residential && area <= (int)TaxAreaType.Office;
                case TaxChangeKind.ResidentialJobLevel:
                    area = (int)TaxAreaType.Residential;
                    resource = cmd.Key;
                    return resource >= 0 && resource < 5;
                case TaxChangeKind.CommercialResource:
                    area = (int)TaxAreaType.Commercial;
                    break;
                case TaxChangeKind.IndustrialResource:
                    area = (int)TaxAreaType.Industrial;
                    break;
                case TaxChangeKind.OfficeResource:
                    area = (int)TaxAreaType.Office;
                    break;
                default:
                    return false;
            }

            if (cmd.ResourceKey <= 0 || cmd.ResourceKey >= (long)Resource.Last) return false;
            resource = EconomyUtils.GetResourceIndex((Resource)cmd.ResourceKey);
            return resource >= 0;
        }

        protected override void Handle(TaxRateCommand cmd)
        {
            if (!TryGetTarget(cmd, out int area, out int resource)) return;
            var panel = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<TaxationUISystem>();
            if (panel == null) return;
            if (cmd.Kind == TaxChangeKind.Total) SetTotal(panel, cmd.Rate);
            else if (cmd.Kind == TaxChangeKind.Area) SetArea(panel, area, cmd.Rate);
            else SetResource(panel, resource, area, cmd.Rate);
        }
    }

    public class ServiceBudgetHandler : CommandHandler<ServiceBudgetCommand>
    {
        public ServiceBudgetHandler() { TransactionCmd = false; RelayOnServer = true; }

        private static readonly Action<ServiceBudgetUISystem, Entity, int> SetBudget =
            AccessTools.MethodDelegate<Action<ServiceBudgetUISystem, Entity, int>>(
                AccessTools.DeclaredMethod(typeof(ServiceBudgetUISystem), "SetServiceBudget"));

        protected override void Handle(ServiceBudgetCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var prefabs = world?.GetOrCreateSystemManaged<PrefabTableSystem>();
            var budget = world?.GetExistingSystemManaged<ServiceBudgetUISystem>();
            if (prefabs == null || budget == null) return;

            if (prefabs.TryResolvePrefab(cmd.ServicePrefab, out Entity serviceEntity))
            {
                SetBudget(budget, serviceEntity, cmd.Percentage);
            }
        }
    }

    public class ServiceFeeHandler : CommandHandler<ServiceFeeCommand>
    {
        public ServiceFeeHandler() { TransactionCmd = false; RelayOnServer = true; }

        private static readonly Action<ServiceBudgetUISystem, PlayerResource, float> SetFee =
            AccessTools.MethodDelegate<Action<ServiceBudgetUISystem, PlayerResource, float>>(
                AccessTools.DeclaredMethod(typeof(ServiceBudgetUISystem), "SetServiceFee"));

        protected override void Handle(ServiceFeeCommand cmd)
        {
            if (cmd.Resource < 0 || cmd.Resource >= (int)PlayerResource.Count ||
                float.IsNaN(cmd.Amount) || float.IsInfinity(cmd.Amount)) return;
            var budget = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<ServiceBudgetUISystem>();
            if (budget != null) SetFee(budget, (PlayerResource)cmd.Resource, cmd.Amount);
        }
    }

    public class LoanChangeHandler : CommandHandler<LoanChangeCommand>
    {
        public LoanChangeHandler() { TransactionCmd = false; RelayOnServer = false; }

        protected override void Handle(LoanChangeCommand cmd)
        {
            if (Command.CurrentRole != MultiplayerRole.Server || cmd.SenderId <= 0 || cmd.Amount < 0) return;
            var loans = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<LoanSystem>();
            loans?.ChangeLoan(cmd.Amount);
        }
    }

    public class DevTreePurchaseHandler : CommandHandler<DevTreePurchaseCommand>
    {
        public DevTreePurchaseHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(DevTreePurchaseCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var prefabs = world?.GetOrCreateSystemManaged<PrefabTableSystem>();
            var devTree = world?.GetOrCreateSystemManaged<DevTreeSystem>();
            if (prefabs == null || devTree == null) return;

            if (prefabs.TryResolvePrefab(cmd.NodePrefab, out Entity nodeEntity) &&
                world.EntityManager.HasComponent<Game.Prefabs.DevTreeNodeData>(nodeEntity))
            {
                devTree.Purchase(nodeEntity);
            }
        }
    }

    public class PolicyModifyHandler : CommandHandler<PolicyModifyCommand>
    {
        public PolicyModifyHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(PolicyModifyCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var prefabs = world?.GetOrCreateSystemManaged<PrefabTableSystem>();
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            var policies = world?.GetOrCreateSystemManaged<PoliciesUISystem>();
            var city = world?.GetOrCreateSystemManaged<CitySystem>();
            if (prefabs == null || registry == null || policies == null || city == null) return;

            if (float.IsNaN(cmd.Adjustment) || float.IsInfinity(cmd.Adjustment) ||
                !prefabs.TryResolvePrefab(cmd.PolicyPrefab, out Entity policyEntity) ||
                !world.EntityManager.HasComponent<Game.Prefabs.PolicyData>(policyEntity))
            {
                return;
            }

            Entity target = Entity.Null;
            if (cmd.IsCityTarget)
            {
                target = city.City;
            }
            else if (!registry.TryGetEntity(cmd.TargetNetId, out target))
            {
                return;
            }

            if (target != Entity.Null && !world.EntityManager.HasComponent<Deleted>(target))
            {
                policies.SetPolicy(target, policyEntity, cmd.Active, cmd.Adjustment);
            }
        }
    }

    public class CustomNameHandler : CommandHandler<CustomNameCommand>
    {
        public CustomNameHandler() { TransactionCmd = false; RelayOnServer = false; }

        internal static bool HasSingleTarget(CustomNameCommand cmd) =>
            (cmd.IsCityTarget ? 1 : 0) + (cmd.TargetNetId != 0 ? 1 : 0) +
            (cmd.StreetEdges != null ? 1 : 0) == 1;

        protected override void Handle(CustomNameCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !HasSingleTarget(cmd)) return;
            if (cmd.IsCityTarget)
            {
                world.GetOrCreateSystemManaged<CityConfigurationSystem>().cityName = cmd.Name ?? string.Empty;
            }
            else
            {
                var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
                if (registry == null) return;
                Entity target;
                if (cmd.StreetEdges != null) target = StreetName.Resolve(registry, cmd.StreetEdges);
                else if (!registry.TryGetEntity(cmd.TargetNetId, out target)) return;
                if (target == Entity.Null || world.EntityManager.HasComponent<Deleted>(target)) return;
                world.GetOrCreateSystemManaged<NameSystem>().SetCustomName(target, cmd.Name ?? string.Empty);
                if (world.EntityManager.HasComponent<Route>(target))
                    world.GetExistingSystemManaged<TransportationOverviewUISystem>()?.RequestUpdate();
            }
            if (Command.CurrentRole == MultiplayerRole.Server) CommandInternal.Instance.SendToClients(cmd);
        }
    }

    public class RouteColorHandler : CommandHandler<RouteColorCommand>
    {
        public RouteColorHandler() { TransactionCmd = false; RelayOnServer = true; }

        // Let the game enqueue the route, its vehicles and ColorUpdated together.
        // Adding components while reading RouteVehicle invalidates its buffer.
        private static readonly Action<TransportationOverviewUISystem, Entity, Color32> SetLineColor =
            AccessTools.MethodDelegate<Action<TransportationOverviewUISystem, Entity, Color32>>(
                AccessTools.DeclaredMethod(typeof(TransportationOverviewUISystem), "SetLineColor"));

        protected override void Handle(RouteColorCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetEntity(cmd.RouteNetId, out Entity route) ||
                !Injections.RouteInfoColorPatch.CanSetColor(world.EntityManager, route)) return;
            var overview = world.GetExistingSystemManaged<TransportationOverviewUISystem>();
            if (overview == null) return;
            SetLineColor(overview, route, new Color32(cmd.R, cmd.G, cmd.B, cmd.A));
            var info = world.GetExistingSystemManaged<SelectedInfoUISystem>();
            if (info?.selectedEntity == route) info.RequestUpdate();
        }
    }

    public class ServiceDistrictSyncHandler : CommandHandler<ServiceDistrictSyncCommand>
    {
        public ServiceDistrictSyncHandler() { TransactionCmd = false; RelayOnServer = true; }

        // Null means the sender has no such buffer. An empty list clears it.
        internal static bool TryResolveDistricts(List<ulong> ids, Func<ulong, Entity> resolve, out Entity[] districts)
        {
            districts = null;
            if (ids == null) return true;
            var result = new Entity[ids.Count];
            for (int i = 0; i < result.Length; i++)
            {
                if (ids[i] == 0) return false;
                result[i] = resolve(ids[i]);
                if (result[i] == Entity.Null) return false;
            }

            districts = result;
            return true;
        }

        protected override void Handle(ServiceDistrictSyncCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetEntity(cmd.TargetNetId, out Entity target))
            {
                return;
            }

            EntityManager em = world.EntityManager;
            if (em.HasComponent<Deleted>(target) ||
                (cmd.DistrictNetIds == null && cmd.OverlayDistrictNetIds == null) ||
                (cmd.DistrictNetIds != null && !em.HasBuffer<ServiceDistrict>(target)) ||
                (cmd.OverlayDistrictNetIds != null && !em.HasBuffer<ServiceOverlayDistrict>(target))) return;

            Entity Resolve(ulong id, bool overlay)
            {
                if (!registry.TryGetEntity(id, out Entity district) || em.HasComponent<Deleted>(district)) return Entity.Null;
                bool matches = overlay ? em.HasComponent<OverlayDistrict>(district) : em.HasComponent<District>(district);
                return matches ? district : Entity.Null;
            }

            if (!TryResolveDistricts(cmd.DistrictNetIds, id => Resolve(id, false), out Entity[] districts) ||
                !TryResolveDistricts(cmd.OverlayDistrictNetIds, id => Resolve(id, true), out Entity[] overlays)) return;
            if (districts != null)
            {
                DynamicBuffer<ServiceDistrict> buf = em.GetBuffer<ServiceDistrict>(target);
                buf.ResizeUninitialized(districts.Length);
                for (int i = 0; i < districts.Length; i++) buf[i] = new ServiceDistrict(districts[i]);
            }

            if (overlays != null)
            {
                DynamicBuffer<ServiceOverlayDistrict> buf = em.GetBuffer<ServiceOverlayDistrict>(target);
                buf.ResizeUninitialized(overlays.Length);
                for (int i = 0; i < overlays.Length; i++) buf[i] = new ServiceOverlayDistrict(overlays[i]);
            }

            em.AddComponent<Updated>(target);
            var info = world.GetExistingSystemManaged<SelectedInfoUISystem>();
            if (info?.selectedEntity == target) info.RequestUpdate();
            if (world.GetExistingSystemManaged<ToolSystem>()?.activeTool is SelectionToolSystem selection &&
                selection.selectionType == SelectionType.ServiceDistrict && selection.selectionOwner == target)
                selection.requestSelectionUpdate = true;
        }
    }

    public class VehicleModelSyncHandler : CommandHandler<VehicleModelSyncCommand>
    {
        public VehicleModelSyncHandler() { TransactionCmd = false; RelayOnServer = true; }

        internal static bool TryResolveModels(List<VehicleModelEntry> entries, Func<NetPrefabKey, Entity> resolve,
            out (Entity Primary, Entity Secondary)[] models)
        {
            models = null;
            if (entries == null) return false;
            var result = new (Entity Primary, Entity Secondary)[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry == null || (entry.Primary == null && entry.Secondary == null)) return false;
                // Either slot may intentionally be empty, but an unknown prefab
                // must not erase a valid model from the previous selection.
                Entity primary = entry.Primary == null ? Entity.Null : resolve(entry.Primary);
                Entity secondary = entry.Secondary == null ? Entity.Null : resolve(entry.Secondary);
                if ((entry.Primary != null && primary == Entity.Null) ||
                    (entry.Secondary != null && secondary == Entity.Null)) return false;
                result[i] = (primary, secondary);
            }

            models = result;
            return true;
        }

        protected override void Handle(VehicleModelSyncCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            var prefabs = world?.GetOrCreateSystemManaged<PrefabTableSystem>();
            if (registry == null || prefabs == null || !registry.TryGetEntity(cmd.TargetNetId, out Entity target))
            {
                return;
            }

            EntityManager em = world.EntityManager;
            if (em.HasComponent<Deleted>(target) || !em.HasBuffer<VehicleModel>(target)) return;
            Entity Resolve(NetPrefabKey key) => prefabs.TryResolvePrefab(key, out Entity model) &&
                (em.HasComponent<Game.Prefabs.VehicleData>(model) || em.HasComponent<Game.Prefabs.WorkVehicleData>(model))
                ? model : Entity.Null;
            if (!TryResolveModels(cmd.Models, Resolve, out var models)) return;

            DynamicBuffer<VehicleModel> buf = em.GetBuffer<VehicleModel>(target);
            buf.ResizeUninitialized(models.Length);
            for (int i = 0; i < models.Length; i++)
            {
                buf[i] = new VehicleModel { m_PrimaryPrefab = models[i].Primary, m_SecondaryPrefab = models[i].Secondary };
            }

            var info = world.GetExistingSystemManaged<SelectedInfoUISystem>();
            if (info?.selectedEntity == target) info.RequestUpdate();
        }
    }
}
