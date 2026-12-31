using System;
using System.Runtime.CompilerServices;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Networking;
using Game;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Routes;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;

namespace CS2M.Systems
{
    // One pull a second while visible. No lingering subscription on disconnect.
    public sealed class CityStatsCommand : CommandBase
    {
        public uint RequestId { get; set; }
        public bool Reply { get; set; }
        public int Lines { get; set; } = -1;
        public int Produced { get; set; } = -1;
        public int Consumed { get; set; } = -1;
        public int Services { get; set; } = -1;
        public int Residents { get; set; } = -1;
        // A negative balance (including -1) is valid. Unlimited is a game flag.
        public int Money { get; set; }
        public bool HasMoney { get; set; }
        public bool UnlimitedMoney { get; set; }
        public bool HasMoneyDelta { get; set; }
        public int MoneyDelta { get; set; }
        public int WaterCapacity { get; set; } = -1;
        public int WaterDemand { get; set; } = -1;
        public int SewageCapacity { get; set; } = -1;
        public int SewageDemand { get; set; } = -1;
        public long GarbageProduction { get; set; } = -1;

        // All fields are scalars. Never give the transport the cached instance,
        // since it sets SenderId before sending.
        internal CityStatsCommand Copy() => (CityStatsCommand)MemberwiseClone();
        internal CityStatsCommand AsReply(uint request)
        {
            var copy = Copy();
            copy.RequestId = request;
            copy.Reply = true;
            return copy;
        }
    }

    internal static class SharedCityStats
    {
        private const long IntervalMs = 1000;
        private const long LifetimeMs = 4000;
        private static readonly CityStatsCommand Empty = new();
        private static bool _watching;
        private static uint _request;
        private static long _next, _expires, _requestDeadline;
        private static CityStatsCommand _sample;
        private static long _refreshAt;
        private static volatile CityStatsCommand _hostSample;
        internal static int TransportLines => _sample?.Lines ?? -1;
        internal static int ElectricityProduced => _sample?.Produced ?? -1;
        internal static int ElectricityConsumed => _sample?.Consumed ?? -1;
        internal static int ServiceBuildings => _sample?.Services ?? -1;
        internal static int Population => _sample?.Residents ?? -1;
        internal static int Money => _sample?.Money ?? 0;
        internal static bool HasMoney => _sample?.HasMoney ?? false;
        internal static bool UnlimitedMoney => _sample?.UnlimitedMoney ?? false;
        internal static bool HasMoneyDelta => _sample?.HasMoneyDelta ?? false;
        internal static int MoneyDelta => _sample?.MoneyDelta ?? 0;
        internal static int WaterCapacity => _sample?.WaterCapacity ?? -1;
        internal static int WaterDemand => _sample?.WaterDemand ?? -1;
        internal static int SewageCapacity => _sample?.SewageCapacity ?? -1;
        internal static int SewageDemand => _sample?.SewageDemand ?? -1;
        internal static long GarbageProduction => _sample?.GarbageProduction ?? -1;

        internal static void Reset()
        {
            _hostSample = null;
            _refreshAt = 0;
            ClearWatch();
        }

        private static void ClearWatch()
        {
            _sample = null;
            _next = _expires = _requestDeadline = 0;
            _watching = false;
        }

        internal static void SetWatching(bool visible)
        {
            if (_watching && !visible) ClearWatch();
            _watching = visible;
        }

        internal static CityStatsCommand ReplyFromCache(uint request) => (_hostSample ?? Empty).AsReply(request);

        // One outstanding pull. Long RTT cannot keep invalidating replies by
        // issuing a new request every second. A lost one expires automatically.
        internal static bool TryBeginRequest(long now, out uint request)
        {
            request = 0;
            if (!_watching) return false;
            if (now >= _expires) _sample = null;
            if (now < _next || now < _requestDeadline) return false;
            _next = now + IntervalMs;
            _requestDeadline = now + LifetimeMs;
            request = unchecked(++_request);
            return true;
        }

        internal static void Poll(LocalPlayer local, SimulationSyncSystem system)
        {
            long now = local.NowMs;
            // Sample only from PreSimulation, independently of clicks and network traffic.
            // During a pause keep the last utility readings. Construction and
            // loan payments can still change the treasury without a new tick.
            if (local.PlayerType == PlayerType.SERVER && now >= _refreshAt)
            {
                _refreshAt = now + IntervalMs;
                if (GameManager.instance != null && GameManager.instance.gameMode == GameMode.Game &&
                    !GameManager.instance.isGameLoading && !GameManager.instance.terminationToken.IsCancellationRequested)
                {
                    try
                    {
                        _hostSample = system.JoinPaused || NetworkInterface.Instance.IsTransferringWorld || system.IsPaused
                            ? system.SampleCity(_hostSample?.Copy() ?? new CityStatsCommand())
                            : system.SampleStats();
                    }
                    catch (Exception ex)
                    {
                        _hostSample = null;
                        _refreshAt = long.MaxValue;
                        Log.Error("[CityStats] Statistics unavailable for this session.", ex);
                    }
                }
            }
            if (!TryBeginRequest(now, out var request)) return;
            if (local.PlayerType == PlayerType.CLIENT)
                local.SendToServer(new CityStatsCommand { RequestId = request });
            else
                Accept(ReplyFromCache(request), now);
        }

        internal static void Accept(CityStatsCommand sample, long now)
        {
            if (!_watching || sample == null || !sample.Reply || sample.RequestId != _request ||
                now >= _requestDeadline) return;
            _sample = sample;
            // Count time in transit towards the TTL and consume this ID once.
            _expires = _requestDeadline;
            _requestDeadline = 0;
        }
    }

    public sealed class CityStatsHandler : CommandHandler<CityStatsCommand>
    {
        private sealed class Throttle { internal long Next; }
        private readonly ConditionalWeakTable<RemotePlayer, Throttle> _rates = new();

        public CityStatsHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
        }

        protected override void Handle(CityStatsCommand cmd)
        {
            var net = NetworkInterface.Instance;
            var local = net.LocalPlayer;
            if (cmd == null || local.PlayerStatus != PlayerStatus.PLAYING) return;
            if (local.PlayerType == PlayerType.CLIENT)
            {
                if (cmd.SenderId == 0) SharedCityStats.Accept(cmd, local.NowMs);
                return;
            }
            if (local.PlayerType != PlayerType.SERVER || cmd.Reply) return;
            var player = net.GetPlayerById(cmd.SenderId);
            if (player == null || player.PlayerStatus != PlayerStatus.PLAYING || player.Upload != null) return;
            var rate = _rates.GetValue(player, _ => new Throttle());
            if (local.NowMs < rate.Next) return;
            rate.Next = local.NowMs + 750;
            net.SendToClient(player, SharedCityStats.ReplyFromCache(cmd.RequestId));
        }
    }

    public partial class SimulationSyncSystem
    {
        private EntityQuery _transportLines, _serviceBuildings;

        private void InitializeStatsQueries()
        {
            var exclude = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() };
            _transportLines = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<TransportLine>() }, None = exclude
            });
            _serviceBuildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>() },
                Any = new[] {
                    ComponentType.ReadOnly<FireStation>(), ComponentType.ReadOnly<Hospital>(),
                    ComponentType.ReadOnly<PoliceStation>(), ComponentType.ReadOnly<School>(),
                    ComponentType.ReadOnly<GarbageFacility>(), ComponentType.ReadOnly<DeathcareFacility>(),
                    ComponentType.ReadOnly<Prison>(), ComponentType.ReadOnly<WelfareOffice>(),
                    ComponentType.ReadOnly<EmergencyShelter>(), ComponentType.ReadOnly<PostFacility>(),
                    ComponentType.ReadOnly<MaintenanceDepot>(), ComponentType.ReadOnly<AdminBuilding>()
                }, None = exclude
            });
        }

        internal CityStatsCommand SampleStats()
        {
            var grid = World.GetExistingSystemManaged<ElectricityStatisticsSystem>();
            var water = World.GetExistingSystemManaged<WaterStatisticsSystem>();
            var garbage = World.GetExistingSystemManaged<GarbageAccumulationSystem>();
            var budget = World.GetExistingSystemManaged<CityServiceBudgetSystem>();
            var stats = new CityStatsCommand
            {
                // Same hourly estimate as ToolbarBottomUISystem.moneyDelta.
                HasMoneyDelta = budget != null, MoneyDelta = budget?.GetMoneyDelta() ?? 0,
                Lines = _transportLines.CalculateEntityCount(),
                Services = _serviceBuildings.CalculateEntityCount(),
                Produced = grid?.production ?? -1, Consumed = grid?.consumption ?? -1,
                // Same units as the native infoviews: m3/month and kg/month.
                WaterCapacity = water?.freshCapacity ?? -1,
                WaterDemand = water?.freshConsumption ?? -1,
                SewageCapacity = water?.sewageCapacity ?? -1,
                SewageDemand = water?.sewageConsumption ?? -1,
                GarbageProduction = garbage?.garbageAccumulation ?? -1
            };
            return SampleCity(stats);
        }

        internal CityStatsCommand SampleCity(CityStatsCommand stats)
        {
            var city = _citySystem?.City ?? Entity.Null;
            if (city == Entity.Null || !EntityManager.Exists(city)) return stats;
            if (EntityManager.HasComponent<Population>(city))
                stats.Residents = EntityManager.GetComponentData<Population>(city).m_Population;
            if (EntityManager.HasComponent<PlayerMoney>(city))
            {
                var treasury = EntityManager.GetComponentData<PlayerMoney>(city);
                stats.HasMoney = true;
                stats.Money = treasury.money;
                stats.UnlimitedMoney = treasury.m_Unlimited;
            }
            return stats;
        }
    }
}
