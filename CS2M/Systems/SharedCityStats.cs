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
        public int Lines { get; set; }
        public int Produced { get; set; }
        public int Consumed { get; set; }
        public int Services { get; set; }
        public int Residents { get; set; }
    }

    internal static class SharedCityStats
    {
        private static bool _watching;
        private static uint _request;
        private static long _next, _expires;
        private static CityStatsCommand _sample;
        private static long _refreshAt;
        private static volatile CityStatsCommand _hostSample;
        internal static int TransportLines => _sample?.Lines ?? -1;
        internal static int ElectricityProduced => _sample?.Produced ?? -1;
        internal static int ElectricityConsumed => _sample?.Consumed ?? -1;
        internal static int ServiceBuildings => _sample?.Services ?? -1;
        internal static int Population => _sample?.Residents ?? -1;

        internal static void Reset()
        {
            _hostSample = null;
            _refreshAt = 0;
            ClearWatch();
        }

        private static void ClearWatch()
        {
            _sample = null;
            _next = _expires = 0;
            _watching = false;
            _request++;
        }

        internal static void SetWatching(bool visible)
        {
            if (_watching && !visible) ClearWatch();
            _watching = visible;
        }

        // Never expose the cached instance to the command transport, which sets SenderId.
        internal static CityStatsCommand ReplyFromCache(uint request)
        {
            var sample = _hostSample;
            return new CityStatsCommand
            {
                RequestId = request, Reply = true,
                Lines = sample?.Lines ?? -1, Services = sample?.Services ?? -1,
                Produced = sample?.Produced ?? -1, Consumed = sample?.Consumed ?? -1,
                Residents = sample?.Residents ?? -1
            };
        }

        internal static void Poll(LocalPlayer local, SimulationSyncSystem system)
        {
            long now = local.NowMs;
            // Sample only from PreSimulation, independently of clicks and network traffic.
            // Keep the last complete snapshot when paused. A cold paused city reports -1.
            if (local.PlayerType == PlayerType.SERVER && now >= _refreshAt)
            {
                _refreshAt = now + 1000;
                if (!system.IsPaused && !system.JoinPaused && !NetworkInterface.Instance.IsTransferringWorld &&
                    GameManager.instance != null && GameManager.instance.gameMode == GameMode.Game &&
                    !GameManager.instance.isGameLoading && !GameManager.instance.terminationToken.IsCancellationRequested)
                {
                    try
                    {
                        _hostSample = system.SampleStats();
                    }
                    catch (Exception ex)
                    {
                        _hostSample = null;
                        _refreshAt = long.MaxValue;
                        Log.Error("[CityStats] Statistics unavailable for this session.", ex);
                    }
                }
            }
            if (!_watching) return;
            if (now >= _expires) _sample = null;
            if (now < _next) return;
            _next = now + 1000;
            if (local.PlayerType == PlayerType.CLIENT)
                local.SendToServer(new CityStatsCommand { RequestId = _request });
            else
                Accept(ReplyFromCache(_request), now);
        }

        internal static void Accept(CityStatsCommand sample, long now)
        {
            if (!_watching || sample == null || !sample.Reply || sample.RequestId != _request) return;
            _sample = sample;
            _expires = now + 4000;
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
            var city = _citySystem?.City ?? Entity.Null;
            return new CityStatsCommand
            {
                Lines = _transportLines.CalculateEntityCount(),
                Services = _serviceBuildings.CalculateEntityCount(),
                Produced = grid?.production ?? -1, Consumed = grid?.consumption ?? -1,
                Residents = city != Entity.Null && EntityManager.Exists(city) && EntityManager.HasComponent<Population>(city)
                    ? EntityManager.GetComponentData<Population>(city).m_Population : -1
            };
        }
    }
}
