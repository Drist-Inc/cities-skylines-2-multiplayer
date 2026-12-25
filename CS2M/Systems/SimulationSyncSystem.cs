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
        private const uint HeartbeatIntervalFrames = 30u;
        private const long ChecksumIntervalMs = 5000;
        private const int MaxClientLeadFrames = 12;

        private SimulationSystem _simulationSystem;
        private CitySystem _citySystem;
        private ClimateSystem _climateSystem;
        private NetworkEntityRegistrySystem _registry;

        private float _lastObservedSpeed = -1f;
        private float _authoritativeSpeed = 1f;
        private float _speedBeforeJoinBarrier = 1f;
        private bool _joinBarrierActive;
        private bool _throttledByServerFrame;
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
                _joinBarrierActive = false;
                _throttledByServerFrame = false;
                ClearClimateOverrides();
                return;
            }

            if (local.PlayerType == PlayerType.SERVER)
            {
                UpdateServer();
            }
            else if (local.PlayerType == PlayerType.CLIENT)
            {
                UpdateClient();
            }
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
                SetSpeedInternally(_speedBeforeJoinBarrier);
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
            if (frame >= _lastHeartbeatSentFrame + HeartbeatIntervalFrames ||
                (currentSpeed == 0f && frame != _lastHeartbeatSentFrame))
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

            if (_checksumClock.ElapsedMilliseconds >= ChecksumIntervalMs && _registry != null &&
                NetworkInterface.Instance.PlayerListJoined.Count > 1 && ToolSyncState.CanCompareWorld)
            {
                _checksumClock.Restart();
                WorldChecksumReport report = _registry.ComputeWorldChecksum();
                CommandInternal.Instance.SendToClients(new WorldChecksumCommand
                {
                    Revision = NetworkInterface.Instance.Journal.Revision,
                    RegisteredCount = report.RegisteredCount,
                    Hash = report.Hash,
                    FrameIndex = report.FrameIndex,
                    Money = report.Money
                });
            }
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
                long diff = (long)_simulationSystem.frameIndex - (long)_lastServerFrame;
                if (diff > MaxClientLeadFrames)
                {
                    if (!_throttledByServerFrame)
                    {
                        _throttledByServerFrame = true;
                        SetSpeedInternally(0f);
                    }
                }
                else if (_throttledByServerFrame && diff <= MaxClientLeadFrames / 2)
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

            _lastServerFrame = cmd.ServerFrameIndex;
            _authoritativeSpeed = cmd.SelectedSpeed;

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
