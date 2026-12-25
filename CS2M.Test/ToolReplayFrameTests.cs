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
