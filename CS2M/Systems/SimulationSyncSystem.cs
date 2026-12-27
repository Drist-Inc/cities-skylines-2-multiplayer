using System;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using Game;
using Game.City;
using Game.Simulation;
using Unity.Entities;

namespace CS2M.Systems
{
    /// <summary>
    ///     Synchronizes simulation speed, pause state, join pause-barrier, frame drift throttling,
    ///     and authoritative treasury balance across server and clients.
    /// </summary>
    public partial class SimulationSyncSystem : GameSystemBase
    {
        private const float SpeedEpsilon = 0.01f;
        private const long ChecksumIntervalMs = 5000;
        private const long WarmupGraceMs = 3000;
        internal int ThrottleCount { get; private set; }

        private SimulationSystem _simulationSystem;
        private CitySystem _citySystem;
        private ClimateSystem _climateSystem;
        private NetworkEntityRegistrySystem _registry;

        private float _lastObservedSpeed = -1f;
        private float _authoritativeSpeed = 1f;
        private float _speedBeforeJoinBarrier = 1f;
        private bool _joinBarrierActive;
        private bool _throttledByServerFrame;
        internal bool JoinPaused => _joinBarrierActive;
        internal bool IsPaused => !_throttledByServerFrame && _simulationSystem?.selectedSpeed == 0f;
        internal int PausedBy { get; private set; } = -1;
        private uint _lastHeartbeatSentFrame;
        private readonly System.Diagnostics.Stopwatch _checksumClock = System.Diagnostics.Stopwatch.StartNew();
        private uint _lastServerFrame;

        protected override void OnCreate()
        {
            base.OnCreate();
            _simulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            _citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            _climateSystem = World.GetOrCreateSystemManaged<ClimateSystem>();
            _registry = World.GetOrCreateSystemManaged<NetworkEntityRegistrySystem>();
            InitializeStatsQueries();
        }

        protected override void OnUpdate()
        {
            if (_simulationSystem == null)
            {
                return;
            }

            LocalPlayer local = NetworkInterface.Instance.LocalPlayer;
            if (local.PlayerStatus != PlayerStatus.PLAYING || local.PlayerType == PlayerType.NONE)
            {
                _lastObservedSpeed = _simulationSystem.selectedSpeed;
                PausedBy = -1;
                _joinBarrierActive = false;
                _throttledByServerFrame = false;
                _lastServerFrame = _lastHeartbeatSentFrame = 0;
                ThrottleCount = 0;
                ClearClimateOverrides();
                return;
            }

            if (_registry != null && _registry.WarmingKinds && ToolSyncState.CanCompareWorld &&
                ToolSyncState.PendingLocalAction == null)
                _registry.WarmEntityKinds(UnityEngine.Time.frameCount);
            SharedCityStats.Poll(local, this);
            if (local.PlayerType == PlayerType.SERVER)
            {
                UpdateServer();
            }
            else if (local.PlayerType == PlayerType.CLIENT)
            {
                UpdateClient();
            }
        }

        // Unity may set speed to 1 after loading, even when the host was paused.
        // Never echo that initialization as a player's request to resume the city.
        internal void BeginClientJoin()
        {
            _lastServerFrame = 0;
            _throttledByServerFrame = false;
            _joinBarrierActive = true;
            SetSpeedInternally(0f);
        }

        internal void SendJoinSpeed(RemotePlayer player)
        {
            // An active barrier broadcasts the saved speed to every joined player
            // on release. Handle a transfer that finished between host updates too.
            if (_joinBarrierActive) return;
            CommandInternal.Instance.SendToClient(player, new SpeedPauseCommand
            {
                SelectedSpeed = _simulationSystem.selectedSpeed,
                FrameIndex = _simulationSystem.frameIndex
            });
        }

        private void UpdateServer()
        {
            if (NetworkInterface.Instance.IsTransferringWorld)
            {
                if (_joinBarrierActive && _simulationSystem.selectedSpeed != 0f)
                    SetSpeedInternally(0f);

                if (!_joinBarrierActive)
                {
                    _joinBarrierActive = true;
                    _speedBeforeJoinBarrier = _simulationSystem.selectedSpeed;
                    SetSpeedInternally(0f);
                    CommandInternal.Instance.SendToClients(new SpeedPauseCommand
                    {
                        SelectedSpeed = 0f,
                        FrameIndex = _simulationSystem.frameIndex,
                        IsJoinBarrier = true
                    });
                    Log.Info("[SimSync] Join pause-barrier engaged while a player transfers/loads the map.");
                }
                return;
            }

            if (_joinBarrierActive)
            {
                _joinBarrierActive = false;
                // The server can warm up during transfer. A newly joined client
                // needs its own first interval after deserializing a large registry.
                if (_registry != null && _registry.RegisteredCount >= EntityKindWarmup.Threshold)
                    _checksumClock.Restart();
                SetSpeedInternally(_speedBeforeJoinBarrier);
                _authoritativeSpeed = _speedBeforeJoinBarrier;
                CommandInternal.Instance.SendToClients(new SpeedPauseCommand
                {
                    SelectedSpeed = _speedBeforeJoinBarrier,
                    FrameIndex = _simulationSystem.frameIndex,
                    IsJoinBarrier = false
                });
                Log.Info($"[SimSync] Join pause-barrier released (restored speed={_speedBeforeJoinBarrier}).");
            }

            float currentSpeed = _simulationSystem.selectedSpeed;
            if (_lastObservedSpeed >= 0f && Math.Abs(currentSpeed - _lastObservedSpeed) > SpeedEpsilon)
            {
                _lastObservedSpeed = currentSpeed;
                _authoritativeSpeed = currentSpeed;
                if (!IgnoreHelper.Instance.IsIgnored())
                {
                    PausedBy = currentSpeed == 0f ? Command.LocalPlayerId : -1;
                    CommandInternal.Instance.SendToClients(new SpeedPauseCommand
                    {
                        SelectedSpeed = currentSpeed,
                        FrameIndex = _simulationSystem.frameIndex,
                        IsJoinBarrier = false
                    });
                }
            }
            else if (_lastObservedSpeed < 0f)
            {
                _lastObservedSpeed = currentSpeed;
                _authoritativeSpeed = currentSpeed;
            }

            // Periodic authoritative heartbeat (frameIndex + speed + treasury)
            uint frame = _simulationSystem.frameIndex;
            if (SimulationPacing.Due(frame, _lastHeartbeatSentFrame, currentSpeed))
            {
                _lastHeartbeatSentFrame = frame;
                bool hasMoney = false;
                int money = 0;
                if (_citySystem != null && _citySystem.City != Entity.Null &&
                    EntityManager.HasComponent<PlayerMoney>(_citySystem.City))
                {
                    hasMoney = true;
                    money = EntityManager.GetComponentData<PlayerMoney>(_citySystem.City).money;
                }

                bool hasClimate = _climateSystem != null;
                CommandInternal.Instance.SendToClients(new SimulationTickCommand
                {
                    ServerFrameIndex = frame,
                    SelectedSpeed = currentSpeed,
                    HasMoney = hasMoney,
                    PlayerMoney = money,
                    HasClimate = hasClimate,
                    Temperature = hasClimate ? (float)_climateSystem.temperature : 0f,
                    Precipitation = hasClimate ? (float)_climateSystem.precipitation : 0f,
                    Cloudiness = hasClimate ? (float)_climateSystem.cloudiness : 0f
                });
            }

            long elapsed = _checksumClock.ElapsedMilliseconds;
            if (elapsed >= ChecksumIntervalMs && _registry != null &&
                (!_registry.WarmingKinds || elapsed >= ChecksumIntervalMs + WarmupGraceMs) &&
                NetworkInterface.Instance.PlayerListJoined.Count > 1 && ToolSyncState.CanCompareWorld)
            {
                _checksumClock.Restart();
                CommandInternal.Instance.SendToClients(SampleWorld(_registry));
            }
        }

        internal static WorldChecksumCommand SampleWorld(NetworkEntityRegistrySystem registry)
        {
            long revision = NetworkInterface.Instance.Journal.Revision;
            WorldChecksumReport report = registry.ComputeWorldChecksum();
            registry.Sectors.Finish(revision, report.Hash);
            return new WorldChecksumCommand
            {
                Revision = revision, RegisteredCount = report.RegisteredCount, Hash = report.Hash,
                FrameIndex = report.FrameIndex, Money = report.Money
            };
        }

        private void UpdateClient()
        {
            if (_joinBarrierActive)
            {
                if (_simulationSystem.selectedSpeed != 0f)
                {
                    SetSpeedInternally(0f);
                }
                return;
            }

            float currentSpeed = _simulationSystem.selectedSpeed;
            if (!_throttledByServerFrame &&
                _lastObservedSpeed >= 0f &&
                Math.Abs(currentSpeed - _lastObservedSpeed) > SpeedEpsilon)
            {
                _lastObservedSpeed = currentSpeed;
                if (!IgnoreHelper.Instance.IsIgnored())
                {
                    PausedBy = currentSpeed == 0f ? Command.LocalPlayerId : -1;
                    CommandInternal.Instance.SendToServer(new SpeedPauseCommand
                    {
                        SelectedSpeed = currentSpeed,
                        FrameIndex = _simulationSystem.frameIndex,
                        IsJoinBarrier = false
                    });
                }
            }
            else if (_lastObservedSpeed < 0f)
            {
                _lastObservedSpeed = currentSpeed;
            }

            // Prevent client from running far ahead of server simulation clock
            if (_lastServerFrame > 0 && _authoritativeSpeed > 0f)
            {
                int diff = unchecked((int)(_simulationSystem.frameIndex - _lastServerFrame));
                if (diff > SimulationPacing.MaxLead)
                {
                    if (!_throttledByServerFrame)
                    {
                        _throttledByServerFrame = true;
                        ThrottleCount++;
                        SetSpeedInternally(0f);
                    }
                }
                else if (_throttledByServerFrame && diff <= SimulationPacing.MaxLead / 2)
                {
                    _throttledByServerFrame = false;
                    SetSpeedInternally(_authoritativeSpeed);
                }
            }
        }

        public void ApplyRemoteSpeed(SpeedPauseCommand cmd)
        {
            if (_simulationSystem == null)
            {
                return;
            }

            // Restoring an existing pause after a join isn't a new pause by the host.
            if (cmd.SelectedSpeed != 0f) PausedBy = -1;
            else if (!cmd.IsJoinBarrier && !_joinBarrierActive) PausedBy = cmd.SenderId;
            _joinBarrierActive = cmd.IsJoinBarrier;
            _authoritativeSpeed = cmd.SelectedSpeed;
            _throttledByServerFrame = false;
            SetSpeedInternally(cmd.SelectedSpeed);
            Log.Debug($"[SimSync] Applied remote speed={cmd.SelectedSpeed} (barrier={cmd.IsJoinBarrier}, frame={cmd.FrameIndex})");
        }

        public void ApplyServerHeartbeat(SimulationTickCommand cmd)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerType != PlayerType.CLIENT)
            {
                return;
            }

            if (_lastServerFrame != 0 && unchecked((int)(cmd.ServerFrameIndex - _lastServerFrame)) < 0) return;
            _lastServerFrame = cmd.ServerFrameIndex;
            _authoritativeSpeed = cmd.SelectedSpeed;
            if (cmd.SelectedSpeed != 0f) PausedBy = -1;

            if (!_joinBarrierActive && !_throttledByServerFrame &&
                Math.Abs(_simulationSystem.selectedSpeed - cmd.SelectedSpeed) > SpeedEpsilon)
            {
                SetSpeedInternally(cmd.SelectedSpeed);
            }

            // Reconcile treasury balance with authoritative server value
            if (cmd.HasMoney && _citySystem != null && _citySystem.City != Entity.Null &&
                EntityManager.HasComponent<PlayerMoney>(_citySystem.City))
            {
                PlayerMoney current = EntityManager.GetComponentData<PlayerMoney>(_citySystem.City);
                if (!current.m_Unlimited && current.money != cmd.PlayerMoney)
                {
                    EntityManager.SetComponentData(_citySystem.City, new PlayerMoney(cmd.PlayerMoney));
                }
            }

            // Reconcile weather / climate with server
            if (cmd.HasClimate && _climateSystem != null)
            {
                _climateSystem.temperature.overrideValue = cmd.Temperature;
                _climateSystem.temperature.overrideState = true;
                _climateSystem.precipitation.overrideValue = cmd.Precipitation;
                _climateSystem.precipitation.overrideState = true;
                _climateSystem.cloudiness.overrideValue = cmd.Cloudiness;
                _climateSystem.cloudiness.overrideState = true;
            }
        }

        private void ClearClimateOverrides()
        {
            if (_climateSystem == null) return;
            _climateSystem.temperature.overrideState = false;
            _climateSystem.precipitation.overrideState = false;
            _climateSystem.cloudiness.overrideState = false;
        }

        private void SetSpeedInternally(float speed)
        {
            _simulationSystem.selectedSpeed = speed;
            _lastObservedSpeed = speed;
        }
    }
}
