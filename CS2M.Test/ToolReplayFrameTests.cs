using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class ToolReplayFrameTests
    {
        [SetUp, TearDown]
        public void Clear()
        {
            ToolSyncState.RemotePreview = null;
            ToolSyncState.Reset();
        }

        [Test]
        public void AcknowledgementDoesNotDisplaceLocalToolOrJumpPastAnotherAction()
        {
            var incoming = ToolSyncState.Incoming;
            var road = new ToolActionCommand();
            incoming.Enqueue(new EntityNetIdBindCommand());
            incoming.Enqueue(road);
            incoming.Enqueue(new EntityNetIdBindCommand());
            Assert.That(ToolSyncState.ReserveRemoteFrame(true), Is.False);
            incoming.Dequeue();
            Assert.That(ToolSyncState.ReserveRemoteFrame(false), Is.False);
            Assert.That(ToolSyncState.ReserveRemoteFrame(true), Is.True);
            Assert.That(incoming.Peek(), Is.SameAs(road));
        }

        [Test]
        public void LongBurstYieldsToActiveToolButNeverSplitsAPreview()
        {
            var road = new ToolActionCommand();
            ToolSyncState.Incoming.Enqueue(road);
            ToolSyncState.OfferInputAfterCommit();
            Assert.That(ToolSyncState.ReserveRemoteFrame(true, true), Is.False);
            Assert.That(ToolSyncState.ReserveRemoteFrame(true, true), Is.True);
            ToolSyncState.OfferInputAfterCommit();
            ToolSyncState.RemotePreview = road;
            Assert.That(ToolSyncState.ReserveRemoteFrame(true, true), Is.True);
            ToolSyncState.RemotePreview = null;
            ToolSyncState.OfferInputAfterCommit();
            Assert.That(ToolSyncState.ReserveRemoteFrame(true), Is.True);
        }

        [Test]
        public void TwoLostHeartbeatsDoNotForceAStopAtEqualSpeed()
        {
            uint previous = 0, delivered = 0;
            for (uint frame = 1; frame <= 240; frame++)
            {
                if (SimulationPacing.Due(frame, previous, 1))
                {
                    previous = frame;
                    if (frame % 12 == 0) delivered = frame;
                }
                Assert.That(frame - delivered, Is.LessThanOrEqualTo(SimulationPacing.MaxLead));
            }
            Assert.That(SimulationPacing.Due(241, 240, 0), Is.True);
            Assert.That(SimulationPacing.Due(241, 241, 0), Is.False);
            Assert.That(SimulationPacing.Due(2, uint.MaxValue - 1, 1), Is.True);
        }

        [TestCase(true, true, false, false)]
        [TestCase(true, false, false, false)]
        [TestCase(false, true, false, false)]
        [TestCase(false, false, true, false)]
        [TestCase(false, false, false, true)]
        public void ClientCannotOverruleJoinPauseEvenOnTheFinalFrame(bool transferring, bool paused,
            bool requestBarrier, bool allowed)
        {
            Assert.That(SimulationPacing.AllowClientSpeed(transferring, paused, requestBarrier), Is.EqualTo(allowed));
        }

        [Test]
        public void ChecksumWaitsForFinalCommit()
        {
            var road = new ToolActionCommand();
            ToolSyncState.Incoming.Enqueue(road);
            Assert.That(ToolSyncState.CanCompareWorld, Is.False);
            ToolSyncState.Incoming.Dequeue();
            ToolSyncState.PendingRemoteAction = road;
            Assert.That(ToolSyncState.CanCompareWorld, Is.False);
            ToolSyncState.PendingRemoteAction = null;
            Assert.That(ToolSyncState.CanCompareWorld, Is.True);
        }

        [Test]
        public void DisconnectDropsActionsAndReservesOneCleanupFrameForExistingPreview()
        {
            var road = new ToolActionCommand();
            ToolSyncState.Guard.ObserveChecksum(false);
            ToolSyncState.Incoming.Enqueue(road);
            ToolSyncState.RemotePreview = road;
            ToolSyncState.Reset();
            Assert.That(ToolSyncState.Guard.ConsecutiveMismatches, Is.Zero);
            Assert.That(ToolSyncState.Incoming, Is.Empty);
            Assert.That(ToolSyncState.ReserveRemoteFrame(false), Is.True);
            ToolSyncState.RemotePreview = null;
            Assert.That(ToolSyncState.ReserveRemoteFrame(false), Is.False);
        }
    }
}
