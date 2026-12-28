using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.Internal;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldJoinEditsTests
    {
        [Test]
        public void CheckpointsStayOnTheOrderedGameplayChannelAndCannotBeRelayed()
        {
            var handler = new WorldEditsHandler();
            Assert.That(handler.Channel, Is.EqualTo(DeliveryChannel.Gameplay));
            Assert.That(handler.AllowBeforeJoined, Is.True);
            Assert.That(handler.TransactionCmd, Is.False);
            Assert.That(handler.RelayOnServer, Is.False);
        }

        [Test]
        public void OnlyTheFinalCheckpointAllowsLocalChangesAfterPanelAndConstructionReplay()
        {
            var stream = new ConstructionReceiver();
            var join = new WorldJoinEdits();
            stream.Reset(32);
            join.Begin(7, 32);
            join.Receive(new WorldEditsCommand { TransferId = 6, Final = true, Revision = 100 }, stream);
            join.Poll(stream, 0, 0);
            Assert.That(join.Ready, Is.False);
            Assert.That(join.Target, Is.EqualTo(32));
            join.Receive(new WorldEditsCommand { TransferId = 7, Revision = 34, Sent = 64 }, stream);
            Assert.That(stream.HasGap, Is.False);
            Assert.That(join.Poll(stream, WorldUpload.BatchPackets, 0), Is.Null);
            Assert.That(join.Poll(stream, 0, WorldUpload.BatchPackets), Is.Null);
            var ack = join.Poll(stream, 0, 0);
            Assert.That(ack.TransferId, Is.EqualTo(7));
            Assert.That(ack.Sent, Is.EqualTo(64));
            Assert.That(ack.Final, Is.False);
            Assert.That(join.Poll(stream, 0, 0), Is.Null);
            Assert.That(join.Ready, Is.False);

            stream.Accept(33);
            stream.Complete(33);
            join.Receive(new WorldEditsCommand { TransferId = 7, Revision = 34, Sent = 65, Final = true }, stream);
            Assert.That(stream.HasGap, Is.True);
            Assert.That(stream.ShouldRequest(1), Is.True);
            Assert.That(stream.Accept(34), Is.True);
            join.Poll(stream, 0, 0);
            Assert.That(join.Ready, Is.False);
            stream.Complete(34);
            join.Poll(stream, 0, 1);
            Assert.That(join.Ready, Is.False);
            join.Poll(stream, 0, 0);
            Assert.That(join.Ready, Is.True);

            join.Begin(8, 34);
            join.Receive(new WorldEditsCommand { TransferId = 7, Revision = 34, Final = true }, stream);
            join.Poll(stream, 0, 0);
            Assert.That(join.Ready, Is.False);
            join.Receive(new WorldEditsCommand { TransferId = 8, Revision = 34, Final = true }, stream);
            join.Poll(stream, 0, 0);
            Assert.That(join.Ready, Is.True);
        }

        [Test]
        public void GapCannotBlockTheCheckpointNeededToReplayItOrOverflowThePanelInbox()
        {
            var stream = new ConstructionReceiver();
            var join = new WorldJoinEdits();
            join.Begin(7, 0);
            stream.Observe(2);
            int spaceForOneBatch = PanelInbox.PerPeer - WorldUpload.BatchPackets;
            join.Receive(new WorldEditsCommand { TransferId = 7, Revision = 2, Sent = 64 }, stream);
            Assert.That(join.Poll(stream, 0, spaceForOneBatch).PanelLimit, Is.False);
            join.Receive(new WorldEditsCommand { TransferId = 7, Revision = 2, Sent = 128 }, stream);
            Assert.That(join.Poll(stream, 0, spaceForOneBatch + 1).PanelLimit, Is.True);
            Assert.That(join.Ready, Is.False);
        }

        [Test]
        public void FailedReplayStaysLockedUntilTheBindingRepairSucceeds()
        {
            var stream = new ConstructionReceiver();
            var join = new WorldJoinEdits();
            join.Begin(1, 0);
            stream.Accept(1);
            stream.Complete(1, ConstructionReceiver.IncompleteBindings);
            join.Receive(new WorldEditsCommand { TransferId = 1, Revision = 1, Final = true }, stream);
            join.Poll(stream, 0, 0);
            Assert.That(join.Ready, Is.False);
            stream.ConfirmBindings(1);
            join.Poll(stream, 0, 0);
            Assert.That(join.Ready, Is.True);
        }
    }
}
