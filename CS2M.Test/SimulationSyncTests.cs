extern alias MsgPack;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.City;
using CS2M.Commands.Handler.Internal;
using CS2M.Systems;
using Game;
using Game.City;
using Game.Simulation;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class SimulationSyncTests
    {
        [Test]
        public void SameFrameAndDelayedTicksCannotUndoPauseOrResume()
        {
            var clock = new ClientSimulationClock();
            var speed = new SpeedPauseCommand { FrameIndex = 42, SelectedSpeed = 0 };
            clock.ConfirmSpeed(speed);
            Assert.That(clock.Advance(41), Is.False);
            Assert.That(clock.Advance(42), Is.True);
            Assert.That(clock.Speed, Is.Zero);
            Assert.That(clock.ShouldWait(80, false), Is.False);

            speed.SelectedSpeed = 4;
            clock.ConfirmSpeed(speed);
            Assert.That(clock.Advance(42), Is.True);
            Assert.That(clock.Speed, Is.EqualTo(4));
            Assert.That(clock.Advance(50), Is.True);
            // A newer heartbeat can arrive before an ordered speed confirmation.
            speed.SelectedSpeed = 2;
            clock.ConfirmSpeed(speed);
            Assert.That(clock.Advance(49), Is.False);
            Assert.That(clock.Speed, Is.EqualTo(2));
            Assert.That(new SpeedPauseHandler().RelayOnServer, Is.False);
            Assert.That(new SpeedPauseHandler().Channel, Is.EqualTo(DeliveryChannel.Gameplay));
        }

        [TestCase(0f, 1f)]
        [TestCase(2f, 0f)]
        [TestCase(4f, 1f)]
        public void FirstNativeFrameRestoresTheHostSpeedWithoutSuppressingLaterClicks(float host, float preference)
        {
            var clock = new ClientSimulationClock();
            clock.ConfirmSpeed(new SpeedPauseCommand { FrameIndex = 42, SelectedSpeed = host });
            Assert.That(clock.RestoreJoinSpeed(host, true), Is.False);
            Assert.That(clock.RestoreJoinSpeed(preference, true), Is.True);
            Assert.That(clock.RestoreJoinSpeed(preference, false), Is.True);
            Assert.That(clock.Speed, Is.EqualTo(host));
            Assert.That(clock.RestoreJoinSpeed(preference, false), Is.False);
        }

        [Test]
        public void FrameZeroAndWrapKeepTheDriftLimitAndReleaseThreshold()
        {
            var clock = new ClientSimulationClock();
            clock.ConfirmSpeed(new SpeedPauseCommand { FrameIndex = uint.MaxValue, SelectedSpeed = 4 });
            Assert.That(clock.Advance(0), Is.True);
            Assert.That(clock.Advance(uint.MaxValue), Is.False);
            Assert.That(clock.ShouldWait(12, false), Is.False);
            Assert.That(clock.ShouldWait(13, false), Is.True);
            Assert.That(clock.Advance(6), Is.True);
            Assert.That(clock.ShouldWait(13, true), Is.True);
            Assert.That(clock.Advance(7), Is.True);
            Assert.That(clock.ShouldWait(13, true), Is.False);
            Assert.That(clock.Speed, Is.EqualTo(4));
        }

        [TestCase(float.NaN, false)]
        [TestCase(float.PositiveInfinity, false)]
        [TestCase(float.NegativeInfinity, false)]
        [TestCase(-1f, false)]
        [TestCase(0f, true)]
        [TestCase(4f, true)]
        public void OnlyFiniteNonnegativeSpeedsReachTheSimulation(float speed, bool valid) =>
            Assert.That(SimulationPacing.ValidSpeed(speed), Is.EqualTo(valid));

        [Test]
        public void PausedTreasuryRetriesOncePerSecondWithoutAdvancingTheSimulation()
        {
            Assert.That(SimulationPacing.Due(0, 0, 0f, 999), Is.False);
            Assert.That(SimulationPacing.Due(0, 0, 0f, 1000), Is.True);
            Assert.That(SimulationPacing.Due(25, 25, 0f, 1600), Is.True);
            Assert.That(SimulationPacing.Due(25, 25, 1f, 1600), Is.False);
        }

        [Test]
        public void LoanAndBalanceUseOneHostSampleWithoutCreditingASecondTime()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(SimulationTickCommand).Assembly)
                .Build();
            var sample = new SimulationTickCommand
            {
                HasMoney = true, PlayerMoney = 6000, HasLoan = true, LoanAmount = 5000,
                LoanLastModified = 33, ServerFrameIndex = 36
            };
            var bytes = MessagePackSerializer.Serialize<CommandBase>(sample, model);
            var received = (SimulationTickCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, model);
            var funds = new PlayerMoney(1000);
            Loan loan = default;
            Assert.That(new LoanChangeHandler().RelayOnServer, Is.False);
            Assert.That(SimulationSyncSystem.ReconcileBalance(received, ref funds), Is.True);
            Assert.That(SimulationSyncSystem.ReconcileLoan(received, ref loan), Is.True);
            Assert.That(SimulationSyncSystem.ReconcileBalance(received, ref funds), Is.False);
            Assert.That(SimulationSyncSystem.ReconcileLoan(received, ref loan), Is.False);
            Assert.That(funds.money, Is.EqualTo(6000));
            Assert.That((loan.m_Amount, loan.m_LastModified), Is.EqualTo((5000, 33u)));

            received.LoanAmount = 0;
            received.PlayerMoney = -1;
            Assert.That(SimulationSyncSystem.ReconcileLoan(received, ref loan), Is.True);
            Assert.That(SimulationSyncSystem.ReconcileBalance(received, ref funds), Is.True);
            Assert.That(loan.m_Amount, Is.Zero);
            Assert.That(funds.money, Is.EqualTo(-1));
        }

        [Test]
        public void UnlimitedModeCopiesTheRealBalanceIncludingLoanPaymentsWithoutChangingTheHost()
        {
            var host = new PlayerMoney(-20) { m_Unlimited = true };
            var funds = new PlayerMoney(1000);
            var sample = new SimulationTickCommand
            {
                HasMoney = true, UnlimitedMoney = true, PlayerMoney = SimulationSyncSystem.StoredBalance(host)
            };
            Assert.That(host.m_Unlimited, Is.True);
            Assert.That(sample.PlayerMoney, Is.EqualTo(-20));
            Assert.That(SimulationSyncSystem.ReconcileBalance(sample, ref funds), Is.True);
            Assert.That(funds.m_Unlimited, Is.True);
            Assert.That(SimulationSyncSystem.ReconcileBalance(sample, ref funds), Is.False);
            host.Add(5000);
            sample.PlayerMoney = SimulationSyncSystem.StoredBalance(host);
            Assert.That(SimulationSyncSystem.ReconcileBalance(sample, ref funds), Is.True);
            Assert.That(funds.m_Unlimited, Is.True);
            funds.m_Unlimited = false;
            Assert.That(funds.money, Is.EqualTo(4980));
            funds.m_Unlimited = true;
            sample.UnlimitedMoney = false;
            sample.PlayerMoney = -40;
            Assert.That(SimulationSyncSystem.ReconcileBalance(sample, ref funds), Is.True);
            Assert.That(funds.money, Is.EqualTo(-40));
        }

        [Test]
        public void WeatherRestoresPriorOverridesAndLeavesNewerLocalChangesAlone()
        {
            var temperature = new OverridableProperty<float>(() => 15f) { overrideValue = 28f };
            var sync = new ClimateOverride();
            sync.Apply(temperature, 12f);
            sync.Apply(temperature, 13f);
            Assert.That(temperature.overrideValue, Is.EqualTo(13f));
            sync.Restore();
            Assert.That(temperature.overrideState, Is.True);
            Assert.That(temperature.overrideValue, Is.EqualTo(28f));
            temperature.overrideState = false;
            sync.Apply(temperature, -2f);
            sync.Restore();
            Assert.That(temperature.overrideState, Is.False);
            sync.Apply(temperature, -4f);
            temperature.overrideValue = 22f;
            sync.Restore();
            Assert.That(temperature.overrideValue, Is.EqualTo(22f));
            Assert.That(temperature.overrideState, Is.True);
        }
    }
}
