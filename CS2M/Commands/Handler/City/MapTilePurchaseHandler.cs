using System;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.City;
using CS2M.Systems;
using Game.Areas;
using Game.City;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using HarmonyLib;
using Unity.Entities;

namespace CS2M.Commands.Handler.City
{
    // The host also unlocks individual tiles outside PurchaseSelection.
    // A client cannot use those notifications to skip payment or permits.
    public class MapTileUnlockHandler : CommandHandler<MapTileUnlockCommand>
    {
        public MapTileUnlockHandler() { TransactionCmd = false; RelayOnServer = false; }

        protected override void Handle(MapTileUnlockCommand cmd)
        {
            if (Command.CurrentRole != MultiplayerRole.Client || cmd.SenderId != 0) return;
            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null || !registry.TryGetEntity(cmd.TileNetId, out var tile) ||
                !MapTilePurchaseHandler.IsLockedTile(world.EntityManager, tile)) return;
            MapTilePurchaseSystem.UnlockTile(world.EntityManager, tile);
            MapTilePurchaseHandler.RemovePurchasedSelection(world);
        }
    }

    public class MapTilePurchaseHandler : CommandHandler<MapTilePurchaseCommand>
    {
        public MapTilePurchaseHandler() { TransactionCmd = false; RelayOnServer = false; }

        internal delegate bool ReadSelection(MapTilePurchaseSystem system, bool readOnly,
            out DynamicBuffer<SelectionElement> selection);
        internal static readonly ReadSelection GetSelections = AccessTools.MethodDelegate<ReadSelection>(
            AccessTools.DeclaredMethod(typeof(MapTilePurchaseSystem), "TryGetSelections"));
        private static readonly Func<MapTilePurchaseSystem, int> Owned =
            AccessTools.MethodDelegate<Func<MapTilePurchaseSystem, int>>(
                AccessTools.DeclaredMethod(typeof(MapTilePurchaseSystem), "CalculateOwnedTiles"));
        private static readonly Func<MapTilePurchaseSystem, int, double> Baseline =
            AccessTools.MethodDelegate<Func<MapTilePurchaseSystem, int, double>>(
                AccessTools.DeclaredMethod(typeof(MapTilePurchaseSystem), "GetBaselineModifier"));

        internal static bool IsLockedTile(EntityManager em, Entity tile) =>
            em.Exists(tile) && em.HasComponent<MapTile>(tile) && em.HasComponent<Area>(tile) &&
            em.HasComponent<Native>(tile) && !em.HasComponent<Deleted>(tile) && !em.HasComponent<Temp>(tile);

        internal static void RemovePurchasedSelection(World world)
        {
            // UnlockTile changes the archetype, so acquire the buffer only afterwards.
            var system = world.GetExistingSystemManaged<MapTilePurchaseSystem>();
            if (system == null || !GetSelections(system, false, out var selection)) return;
            for (int i = selection.Length - 1; i >= 0; i--)
            {
                var tile = selection[i].m_Entity;
                if (world.EntityManager.HasComponent<MapTile>(tile) && !world.EntityManager.HasComponent<Native>(tile))
                    selection.RemoveAt(i);
            }
        }

        internal static bool TryResolveTiles(List<ulong> ids, int available, Func<ulong, Entity> resolveLocked,
            out Entity[] tiles)
        {
            tiles = null;
            if (ids == null || ids.Count == 0 || ids.Count > available) return false;
            var result = new Entity[ids.Count];
            var unique = new HashSet<Entity>();
            for (int i = 0; i < ids.Count; i++)
            {
                if (ids[i] == 0) return false;
                var tile = resolveLocked(ids[i]);
                if (tile == Entity.Null || !unique.Add(tile)) return false;
                result[i] = tile;
            }
            tiles = result;
            return true;
        }

        private static float BaseCost(MapTilePurchaseSystem system, Entity tile)
        {
            var em = system.EntityManager;
            if (!em.HasComponent<PrefabRef>(tile) || !em.HasBuffer<MapFeatureElement>(tile)) return float.NaN;
            var prefab = em.GetComponentData<PrefabRef>(tile).m_Prefab;
            if (!em.HasComponent<TilePurchaseCostFactor>(prefab) || !em.HasBuffer<MapFeatureData>(prefab))
                return float.NaN;
            var factor = em.GetComponentData<TilePurchaseCostFactor>(prefab).m_Amount;
            var amounts = em.GetBuffer<MapFeatureElement>(tile, true);
            var prices = em.GetBuffer<MapFeatureData>(prefab, true);
            if (amounts.Length == 0 || prices.Length < amounts.Length) return float.NaN;
            // Match UpdateStatus's double-precision feature product and float sum,
            // without replacing the host's local SelectionToolSystem selection.
            float cost = 0;
            for (int i = 0; i < amounts.Length; i++)
                cost += (float)(amounts[i].m_Amount * Baseline(system, i) * 10d * prices[i].m_Cost * factor);
            return cost;
        }

        internal static bool TryPay(ref PlayerMoney funds, float[] costs, int owned, int quote)
        {
            if (costs.Length == 0 || owned < 0 || quote < 0 || quote > funds.money) return false;
            // The game applies increasing multipliers to descending tile prices
            // and rounds the entire selection only once.
            Array.Sort(costs);
            float total = 0;
            for (int i = 0; i < costs.Length; i++)
            {
                float cost = costs[costs.Length - 1 - i];
                if (cost < 0 || float.IsNaN(cost) || float.IsInfinity(cost)) return false;
                total += cost * (owned + i);
            }
            if (Math.Round(total) != quote) return false;
            if (!funds.m_Unlimited) funds.Subtract(quote);
            return true;
        }

        protected override void Handle(MapTilePurchaseCommand cmd)
        {
            bool host = Command.CurrentRole == MultiplayerRole.Server;
            if (host ? cmd.SenderId <= 0 : Command.CurrentRole != MultiplayerRole.Client || cmd.SenderId != 0) return;
            var world = World.DefaultGameObjectInjectionWorld;
            var registry = world?.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            var system = world?.GetExistingSystemManaged<MapTilePurchaseSystem>();
            if (system == null || registry == null) return;
            var em = world.EntityManager;
            Entity Resolve(ulong id) => registry.TryGetEntity(id, out var tile) && IsLockedTile(em, tile)
                ? tile : Entity.Null;
            int limit = host ? system.GetAvailableTiles() : registry.RegisteredCount;
            if (!TryResolveTiles(cmd.TileNetIds, limit, Resolve, out var tiles)) return;

            if (host)
            {
                var city = world.GetExistingSystemManaged<CitySystem>()?.City ?? Entity.Null;
                if (!em.HasComponent<PlayerMoney>(city)) return;
                var funds = em.GetComponentData<PlayerMoney>(city);
                var costs = new float[tiles.Length];
                for (int i = 0; i < tiles.Length; i++) costs[i] = BaseCost(system, tiles[i]);
                if (!TryPay(ref funds, costs, Owned(system), cmd.QuotedCost)) return;
                if (!funds.m_Unlimited) em.SetComponentData(city, funds);
            }

            // The host confirms the whole group to every client including its
            // author. Clients receive the balance separately in SimulationTick.
            foreach (var tile in tiles) MapTilePurchaseSystem.UnlockTile(em, tile);
            if (host) CommandInternal.Instance.SendToClients(cmd);
            RemovePurchasedSelection(world);
        }
    }
}
