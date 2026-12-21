using System;
using System.Linq;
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
        private const int MaxClientLeadFrames = 12;

        private SimulationSystem _simulationSystem;
        private CitySystem _citySystem;

        private float _lastObservedSpeed = -1f;
        private float _authoritativeSpeed = 1f;
        private float _speedBeforeJoinBarrier = 1f;
        private bool _joinBarrierActive;
        private bool _throttledByServerFrame;
        private uint _lastHeartbeatSentFrame;
        private uint _lastServerFrame;

        protected override void OnCreate()
        {
            base.OnCreate();
            _simulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            _citySystem = World.GetOrCreateSystemManaged<CitySystem>();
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
            bool anyPeerLoading = NetworkInterface.Instance.PlayerListConnected.Any(p =>
                p is RemotePlayer &&
                (p.PlayerStatus == PlayerStatus.DOWNLOADING_MAP || p.PlayerStatus == PlayerStatus.LOADING_MAP));

            if (anyPeerLoading)
            {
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

                CommandInternal.Instance.SendToClients(new SimulationTickCommand
                {
                    ServerFrameIndex = frame,
                    SelectedSpeed = currentSpeed,
                    HasMoney = hasMoney,
                    PlayerMoney = money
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
        }

        private void SetSpeedInternally(float speed)
        {
            _simulationSystem.selectedSpeed = speed;
            _lastObservedSpeed = speed;
        }
    }
}
