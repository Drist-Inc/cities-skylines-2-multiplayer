using CS2M.API.Commands;
using CS2M.Commands.Data.City;
using CS2M.Systems;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Game.UI.InGame;
using Unity.Entities;
using BuildingFlags = Game.Buildings.BuildingFlags;

namespace CS2M.Commands.Handler.City
{
    public class BuildingHistoricalHandler : CommandHandler<BuildingHistoricalCommand>
    {
        public BuildingHistoricalHandler() { TransactionCmd = false; RelayOnServer = false; }

        // Same eligibility as VisualCustomizeSection.CanBeHistorical.
        internal static bool CanSet(EntityManager em, Entity entity)
        {
            if (!em.HasComponent<Building>(entity) || !em.HasComponent<PrefabRef>(entity) ||
                em.HasComponent<Temp>(entity) || em.HasComponent<Deleted>(entity) ||
                em.HasComponent<Abandoned>(entity)) return false;
            var prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
            return em.HasComponent<SpawnableBuildingData>(prefab) &&
                   !em.HasComponent<PlaceableZonedBuildingData>(prefab);
        }

        internal static BuildingFlags WithHistorical(BuildingFlags flags, bool value) =>
            value ? flags | BuildingFlags.Historical : flags & ~BuildingFlags.Historical;

        protected override void Handle(BuildingHistoricalCommand cmd)
        {
            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetEntity(cmd.BuildingNetId, out var entity) ||
                !CanSet(world.EntityManager, entity)) return;
            var building = world.EntityManager.GetComponentData<Building>(entity);
            var updated = WithHistorical(building.m_Flags, cmd.Historical);
            if (updated != building.m_Flags)
            {
                building.m_Flags = updated;
                world.EntityManager.SetComponentData(entity, building);
                var info = world.GetExistingSystemManaged<SelectedInfoUISystem>();
                if (info?.selectedEntity == entity) info.RequestUpdate();
            }
            if (Command.CurrentRole == MultiplayerRole.Server) CommandInternal.Instance.SendToClients(cmd);
        }
    }
}
