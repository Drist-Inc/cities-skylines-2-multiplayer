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
using Unity.Entities;
using UnityEngine;

namespace CS2M.Commands.Handler.City
{
    public class TaxRateHandler : CommandHandler<TaxRateCommand>
    {
        public TaxRateHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(TaxRateCommand cmd)
        {
            var tax = World.DefaultGameObjectInjectionWorld?.GetOrCreateSystemManaged<TaxSystem>();
            if (tax == null) return;

            switch (cmd.Kind)
            {
                case TaxChangeKind.Area:
                    tax.SetTaxRate((TaxAreaType)cmd.Key, cmd.Rate);
                    break;
                case TaxChangeKind.ResidentialJobLevel:
                    tax.SetResidentialTaxRate(cmd.Key, cmd.Rate);
                    break;
                case TaxChangeKind.CommercialResource:
                    tax.SetCommercialTaxRate((Resource)cmd.ResourceKey, cmd.Rate);
                    break;
                case TaxChangeKind.IndustrialResource:
                    tax.SetIndustrialTaxRate((Resource)cmd.ResourceKey, cmd.Rate);
                    break;
                case TaxChangeKind.OfficeResource:
                    tax.SetOfficeTaxRate((Resource)cmd.ResourceKey, cmd.Rate);
                    break;
            }
        }
    }

    public class ServiceBudgetHandler : CommandHandler<ServiceBudgetCommand>
    {
        public ServiceBudgetHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(ServiceBudgetCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var prefabs = world?.GetOrCreateSystemManaged<PrefabTableSystem>();
            var budget = world?.GetOrCreateSystemManaged<CityServiceBudgetSystem>();
            if (prefabs == null || budget == null) return;

            if (prefabs.TryResolvePrefab(cmd.ServicePrefab, out Entity serviceEntity))
            {
                budget.SetServiceBudget(serviceEntity, cmd.Percentage);
            }
        }
    }

    public class ServiceFeeHandler : CommandHandler<ServiceFeeCommand>
    {
        public ServiceFeeHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(ServiceFeeCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var citySystem = world?.GetOrCreateSystemManaged<CitySystem>();
            if (citySystem == null || citySystem.City == Entity.Null) return;

            EntityManager em = world.EntityManager;
            if (em.HasBuffer<ServiceFee>(citySystem.City))
            {
                DynamicBuffer<ServiceFee> fees = em.GetBuffer<ServiceFee>(citySystem.City);
                ServiceFeeSystem.SetFee((PlayerResource)cmd.Resource, fees, cmd.Amount);
            }
        }
    }

    public class LoanChangeHandler : CommandHandler<LoanChangeCommand>
    {
        public LoanChangeHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(LoanChangeCommand cmd)
        {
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

            if (prefabs.TryResolvePrefab(cmd.NodePrefab, out Entity nodeEntity))
            {
                devTree.Purchase(nodeEntity);
            }
        }
    }

    public class MapTileUnlockHandler : CommandHandler<MapTileUnlockCommand>
    {
        public MapTileUnlockHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(MapTileUnlockCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return;

            if (registry.TryGetEntity(cmd.TileNetId, out Entity tile))
            {
                MapTilePurchaseSystem.UnlockTile(world.EntityManager, tile);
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

            if (!prefabs.TryResolvePrefab(cmd.PolicyPrefab, out Entity policyEntity))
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

            if (target != Entity.Null)
            {
                policies.SetPolicy(target, policyEntity, cmd.Active, cmd.Adjustment);
            }
        }
    }

    public class CustomNameHandler : CommandHandler<CustomNameCommand>
    {
        public CustomNameHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(CustomNameCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            var names = world?.GetOrCreateSystemManaged<NameSystem>();
            var city = world?.GetOrCreateSystemManaged<CitySystem>();
            if (registry == null || names == null || city == null) return;

            Entity target = Entity.Null;
            if (cmd.IsCityTarget)
            {
                target = city.City;
            }
            else if (!registry.TryGetEntity(cmd.TargetNetId, out target))
            {
                return;
            }

            if (target != Entity.Null)
            {
                names.SetCustomName(target, cmd.Name ?? string.Empty);
            }
        }
    }

    public class RouteColorHandler : CommandHandler<RouteColorCommand>
    {
        public RouteColorHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(RouteColorCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetEntity(cmd.RouteNetId, out Entity route))
            {
                return;
            }

            EntityManager em = world.EntityManager;
            var color = new Color32(cmd.R, cmd.G, cmd.B, cmd.A);
            if (em.HasComponent<Game.Routes.Color>(route))
            {
                em.SetComponentData(route, new Game.Routes.Color(color));
            }
            else
            {
                em.AddComponentData(route, new Game.Routes.Color(color));
            }

            if (em.HasBuffer<RouteVehicle>(route))
            {
                DynamicBuffer<RouteVehicle> vehicles = em.GetBuffer<RouteVehicle>(route);
                for (int i = 0; i < vehicles.Length; i++)
                {
                    Entity v = vehicles[i].m_Vehicle;
                    if (em.Exists(v))
                    {
                        em.AddComponentData(v, new Game.Routes.Color(color));
                    }
                }
            }

            em.AddComponent<Updated>(route);
        }
    }

    public class EntityDeleteHandler : CommandHandler<EntityDeleteCommand>
    {
        public EntityDeleteHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(EntityDeleteCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetEntity(cmd.TargetNetId, out Entity entity))
            {
                return;
            }

            EntityManager em = world.EntityManager;
            if (em.Exists(entity) && !em.HasComponent<Deleted>(entity))
            {
                em.AddComponent<Deleted>(entity);
            }
        }
    }

    public class ServiceDistrictSyncHandler : CommandHandler<ServiceDistrictSyncCommand>
    {
        public ServiceDistrictSyncHandler() { TransactionCmd = false; RelayOnServer = true; }

        protected override void Handle(ServiceDistrictSyncCommand cmd)
        {
            World world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetEntity(cmd.TargetNetId, out Entity target))
            {
                return;
            }

            EntityManager em = world.EntityManager;
            if (!em.Exists(target)) return;

            bool changed = false;
            if (cmd.DistrictNetIds != null && em.HasBuffer<ServiceDistrict>(target))
            {
                DynamicBuffer<ServiceDistrict> buf = em.GetBuffer<ServiceDistrict>(target);
                buf.Clear();
                foreach (ulong dId in cmd.DistrictNetIds)
                {
                    if (registry.TryGetEntity(dId, out Entity dEnt) && em.Exists(dEnt))
                    {
                        buf.Add(new ServiceDistrict(dEnt));
                    }
                }
                changed = true;
            }

            if (cmd.OverlayDistrictNetIds != null && em.HasBuffer<ServiceOverlayDistrict>(target))
            {
                DynamicBuffer<ServiceOverlayDistrict> buf = em.GetBuffer<ServiceOverlayDistrict>(target);
                buf.Clear();
                foreach (ulong dId in cmd.OverlayDistrictNetIds)
                {
                    if (registry.TryGetEntity(dId, out Entity dEnt) && em.Exists(dEnt))
                    {
                        buf.Add(new ServiceOverlayDistrict(dEnt));
                    }
                }
                changed = true;
            }

            if (changed)
            {
                em.AddComponent<Updated>(target);
            }
        }
    }

    public class VehicleModelSyncHandler : CommandHandler<VehicleModelSyncCommand>
    {
        public VehicleModelSyncHandler() { TransactionCmd = false; RelayOnServer = true; }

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
            if (!em.Exists(target) || !em.HasBuffer<VehicleModel>(target)) return;

            DynamicBuffer<VehicleModel> buf = em.GetBuffer<VehicleModel>(target);
            buf.Clear();
            if (cmd.Models != null)
            {
                foreach (VehicleModelEntry entry in cmd.Models)
                {
                    prefabs.TryResolvePrefab(entry.Primary, out Entity p);
                    prefabs.TryResolvePrefab(entry.Secondary, out Entity s);
                    buf.Add(new VehicleModel { m_PrimaryPrefab = p, m_SecondaryPrefab = s });
                }
            }

            em.AddComponent<Updated>(target);
        }
    }
}
