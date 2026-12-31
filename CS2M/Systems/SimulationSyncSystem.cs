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
        private ClimateOverride _temperature, _precipitation, _cloudiness;
        private NetworkEntityRegistrySystem _registry;

        private float _lastObservedSpeed = -1f;
        private ClientSimulationClock _clientClock;
        private float _speedBeforeJoinBarrier = 1f;
        private bool _joinBarrierActive;
        private bool _throttledByServerFrame;
        internal bool JoinPaused => _joinBarrierActive;
        internal bool IsPaused => !_throttledByServerFrame && _simulationSystem?.selectedSpeed == 0f;
        internal int PausedBy { get; private set; } = -1;
        private uint _lastHeartbeatSentFrame;
        private readonly System.Diagnostics.Stopwatch _checksumClock = System.Diagnostics.Stopwatch.StartNew();
        private long _lastHeartbeatSentAt;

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
                _clientClock = default;
                _lastHeartbeatSentFrame = 0;
                _lastHeartbeatSentAt = 0;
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
            _clientClock = default;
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
                // Existing players can take out a loan or build during this pause.
                if (NetworkInterface.Instance.PlayerListJoined.Count > 1) SendHeartbeat(0f);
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
            }

            SendHeartbeat(currentSpeed);

            long elapsed = _checksumClock.ElapsedMilliseconds;
            if (elapsed >= ChecksumIntervalMs && _registry != null &&
                (!_registry.WarmingKinds || elapsed >= ChecksumIntervalMs + WarmupGraceMs) &&
                NetworkInterface.Instance.PlayerListJoined.Count > 1 && ToolSyncState.CanCompareWorld)
            {
                _checksumClock.Restart();
                CommandInternal.Instance.SendToClients(SampleWorld(_registry));
            }
        }

        private void SendHeartbeat(float currentSpeed)
        {
            uint frame = _simulationSystem.frameIndex;
            long now = NetworkInterface.Instance.LocalPlayer.NowMs;
            if (SimulationPacing.Due(frame, _lastHeartbeatSentFrame, currentSpeed, now - _lastHeartbeatSentAt))
            {
                _lastHeartbeatSentFrame = frame;
                _lastHeartbeatSentAt = now;
                Entity city = _citySystem?.City ?? Entity.Null;
                bool hasMoney = city != Entity.Null && EntityManager.HasComponent<PlayerMoney>(city);
                bool hasLoan = city != Entity.Null && EntityManager.HasComponent<Loan>(city);
                var money = hasMoney ? EntityManager.GetComponentData<PlayerMoney>(city) : default;
                var loan = hasLoan ? EntityManager.GetComponentData<Loan>(city) : default;
                bool hasClimate = _climateSystem != null;
                CommandInternal.Instance.SendToClients(new SimulationTickCommand
                {
                    ServerFrameIndex = frame,
                    SelectedSpeed = currentSpeed,
                    HasMoney = hasMoney,
                    PlayerMoney = StoredBalance(money),
                    UnlimitedMoney = money.m_Unlimited,
                    HasLoan = hasLoan,
                    LoanAmount = loan.m_Amount,
                    LoanLastModified = loan.m_LastModified,
                    HasClimate = hasClimate,
                    Temperature = hasClimate ? (float)_climateSystem.temperature : 0f,
                    Precipitation = hasClimate ? (float)_climateSystem.precipitation : 0f,
                    Cloudiness = hasClimate ? (float)_climateSystem.cloudiness : 0f
                });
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
            if (_clientClock.RestoreJoinSpeed(currentSpeed, Game.SceneFlow.GameManager.instance?.isGameLoading == true))
            {
                SetSpeedInternally(_clientClock.Speed);
                return;
            }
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
            if (_clientClock.ShouldWait(_simulationSystem.frameIndex, _throttledByServerFrame))
            {
                if (!_throttledByServerFrame)
                {
                    _throttledByServerFrame = true;
                    ThrottleCount++;
                }
                if (currentSpeed != 0f) SetSpeedInternally(0f);
            }
            else if (_throttledByServerFrame)
            {
                _throttledByServerFrame = false;
                SetSpeedInternally(_clientClock.Speed);
            }
        }

        public void ApplyRemoteSpeed(SpeedPauseCommand cmd)
        {
            if (_simulationSystem == null || !SimulationPacing.ValidSpeed(cmd.SelectedSpeed))
            {
                return;
            }

            // Restoring an existing pause after a join isn't a new pause by the host.
            if (cmd.SelectedSpeed != 0f) PausedBy = -1;
            else if (!cmd.IsJoinBarrier && !_joinBarrierActive) PausedBy = cmd.SenderId;
            _joinBarrierActive = cmd.IsJoinBarrier;
            _throttledByServerFrame = false;
            SetSpeedInternally(cmd.SelectedSpeed);
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                cmd.FrameIndex = _simulationSystem.frameIndex;
                // Preserve SenderId for the pause indicator.
                CommandInternal.Instance.SendToOtherClients(cmd, null);
            }
            else
            {
                _clientClock.ConfirmSpeed(cmd);
            }
            Log.Debug($"[SimSync] Applied remote speed={cmd.SelectedSpeed} (barrier={cmd.IsJoinBarrier}, frame={cmd.FrameIndex})");
        }

        public void ApplyServerHeartbeat(SimulationTickCommand cmd)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerType != PlayerType.CLIENT)
            {
                return;
            }

            if (!_clientClock.Advance(cmd.ServerFrameIndex)) return;

            // LoanSystem.ChangeLoan queues a change to both components. Running
            // it here could credit the loan twice after receiving the balance.
            Entity city = _citySystem?.City ?? Entity.Null;
            if (city != Entity.Null && cmd.HasMoney && EntityManager.HasComponent<PlayerMoney>(city))
            {
                var current = EntityManager.GetComponentData<PlayerMoney>(city);
                if (ReconcileBalance(cmd, ref current)) EntityManager.SetComponentData(city, current);
            }
            if (city != Entity.Null && cmd.HasLoan && EntityManager.HasComponent<Loan>(city))
            {
                var loan = EntityManager.GetComponentData<Loan>(city);
                if (ReconcileLoan(cmd, ref loan)) EntityManager.SetComponentData(city, loan);
            }

            // Reconcile weather / climate with server
            if (cmd.HasClimate && _climateSystem != null)
            {
                _temperature.Apply(_climateSystem.temperature, cmd.Temperature);
                _precipitation.Apply(_climateSystem.precipitation, cmd.Precipitation);
                _cloudiness.Apply(_climateSystem.cloudiness, cmd.Cloudiness);
            }
        }

        // The getter returns a display limit in unlimited mode. Loans and
        // saves still use the stored balance, so read it from a value copy.
        internal static int StoredBalance(PlayerMoney money)
        {
            money.m_Unlimited = false;
            return money.money;
        }

        internal static bool ReconcileBalance(SimulationTickCommand sample, ref PlayerMoney current)
        {
            if (!sample.HasMoney || current.m_Unlimited == sample.UnlimitedMoney &&
                StoredBalance(current) == sample.PlayerMoney) return false;
            current = new PlayerMoney(sample.PlayerMoney) { m_Unlimited = sample.UnlimitedMoney };
            return true;
        }

        internal static bool ReconcileLoan(SimulationTickCommand sample, ref Loan loan)
        {
            if (!sample.HasLoan || sample.LoanAmount < 0 ||
                loan.m_Amount == sample.LoanAmount && loan.m_LastModified == sample.LoanLastModified) return false;
            loan.m_Amount = sample.LoanAmount;
            loan.m_LastModified = sample.LoanLastModified;
            return true;
        }

        private void ClearClimateOverrides()
        {
            _temperature.Restore();
            _precipitation.Restore();
            _cloudiness.Restore();
        }

        private void SetSpeedInternally(float speed)
        {
            _simulationSystem.selectedSpeed = speed;
            _lastObservedSpeed = speed;
        }
    }

    // Preserve overrides owned by the player or another mod, including ones
    // edited just before disconnect. Never touch the weather in solo play.
    internal struct ClimateOverride
    {
        private OverridableProperty<float> _property;
        private bool _previousState;
        private float _previous, _applied;

        internal void Apply(OverridableProperty<float> property, float value)
        {
            if (_property != property) Restore();
            if (_property == null || !property.overrideState || property.overrideValue != _applied)
            {
                _property = property;
                _previousState = property.overrideState;
                _previous = property.overrideValue;
            }
            _applied = value;
            property.overrideValue = value;
        }

        internal void Restore()
        {
            if (_property != null && _property.overrideState && _property.overrideValue == _applied)
            {
                _property.overrideValue = _previous;
                _property.overrideState = _previousState;
            }
            _property = null;
        }
    }
}
