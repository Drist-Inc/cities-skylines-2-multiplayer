extern alias MsgPack;
using System;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.Internal;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class PlayerRoadPreviewTests
    {
        [Test]
        public void ASelectedJunctionRemainsVisibleWhenItsCourseCollapsesToOnePoint()
        {
            var batch = new ToolPreviewBatch();
            var node = new Unity.Mathematics.float3(-47.15943f, 411.6169f, -2301.964f);
            batch.Curve(new Colossal.Mathematics.Bezier4x3(node, node, node, node), 12f, false);
            batch.Line(node, node, 12f, true);
            var page = batch.Update(0);
            Assert.That(page.IsValid(), Is.True);
            Assert.That(page.Data[0], Is.EqualTo(1));
            Assert.That(page.Data[1], Is.EqualTo(6));
            Assert.That(page.Data[2], Is.EqualTo(node.x));
            Assert.That(page.Data[4], Is.EqualTo(node.z));
            Assert.That(page.Data[ToolPreviewBatch.Stride], Is.EqualTo(-1));
            batch.Begin();
            Assert.That(batch.Update(.04).Pages, Is.Zero);
        }

        [Test]
        public void DraggingOnlyTheHandlesPreviewsTheNewCurveAndCancellingClearsIt()
        {
            var start = new Colossal.Mathematics.Bezier4x3();
            start.d.z = 64;
            var drag = start;
            var batch = new ToolPreviewBatch();
            Assert.That(TransformSync.CurveChanged(start, drag), Is.False);
            drag.b.x = 7;
            Assert.That(TransformSync.CurveChanged(start, drag), Is.True);
            batch.Curve(drag, 4, false);
            var page = batch.Update(0);
            Assert.That(page.IsValid(), Is.True);
            Assert.That(page.Data[5], Is.EqualTo(7));
            batch.Begin();
            drag.b.x = 0;
            drag.c.x = -6;
            Assert.That(TransformSync.CurveChanged(start, drag), Is.True);
            batch.Curve(drag, 4, false);
            Assert.That(batch.Update(.04).Data[8], Is.EqualTo(-6));
            batch.Begin();
            var clear = batch.Update(.08);
            Assert.That(clear.IsValid(), Is.True);
            Assert.That(clear.Pages, Is.Zero);
            Assert.That(batch.Update(.12), Is.Null);
        }

        private static RemotePlayer Player(int id, PlayerStatus status = PlayerStatus.PLAYING)
        {
            var player = new RemotePlayer(id, "peer", PlayerType.CLIENT);
            player.PlayerStatusChangedEvent -= player.PlayerStatusChanged;
            player.SetStatus(status);
            return player;
        }

        private static PlayerRoadPreviewCommand Preview(int sender, uint sequence, bool clear = false) => new()
        {
            SenderId = sender,
            Sequence = sequence,
            Curves = clear ? Array.Empty<float>() : new float[12]
        };

        [Test]
        public void FullPreviewFitsOneSmallDatagramWithSenderAndSequence()
        {
            var points = new float[PlayerRoadPreviewCommand.MaxSegments * 12];
            for (int i = 0; i < points.Length; i++)
                points[i] = i % 2 == 0 ? i * 31.123f : -i * 43.777f;
            points[0] = 65536;
            points[1] = -65536;

            var original = new PlayerRoadPreviewCommand
            {
                SenderId = int.MaxValue, Sequence = uint.MaxValue, Curves = points, Utility = true
            };
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(PlayerRoadPreviewCommand).Assembly)
                .Build();
            byte[] data = MessagePackSerializer.Serialize<CommandBase>(original, model);
            Assert.That(data.Length, Is.LessThanOrEqualTo(540));
            var decoded = (PlayerRoadPreviewCommand)MessagePackSerializer.Deserialize<CommandBase>(data, model);
            Assert.That(decoded.SenderId, Is.EqualTo(original.SenderId));
            Assert.That(decoded.Sequence, Is.EqualTo(original.Sequence));
            Assert.That(decoded.Utility, Is.True);
            Assert.That(decoded.Curves, Has.Length.EqualTo(points.Length));
            for (int i = 0; i < points.Length; i++)
                Assert.That(decoded.Curves[i], Is.EqualTo(points[i]).Within(0.01f));
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(float.NegativeInfinity)]
        [TestCase(-65537f)]
        [TestCase(65537f)]
        public void InvalidCoordinatesCannotProduceAPayload(float value)
        {
            var points = new float[12];
            points[11] = value;
            var cmd = new PlayerRoadPreviewCommand { Curves = points };
            Assert.That(cmd.Payload, Is.Null);
        }

        [Test]
        public void InvalidPayloadIsNeitherAcceptedNorAllowedToAdvanceSequence()
        {
            var handler = new PlayerRoadPreviewHandler();
            RemotePlayer peer = Player(7);
            var cmd = Preview(7, 42);
            Assert.That(cmd.Curves, Is.Not.Null);
            cmd.Payload = null;
            Assert.That(handler.TryAccept(peer, cmd), Is.False);
            cmd.Payload = new byte[35];
            Assert.That(handler.TryAccept(peer, cmd), Is.False);
            cmd.Payload = new byte[36 * (PlayerRoadPreviewCommand.MaxSegments + 1)];
            Assert.That(handler.TryAccept(peer, cmd), Is.False);
            cmd.Payload = new byte[36];
            cmd.Payload[35] = 0x7f;
            Assert.That(handler.TryAccept(peer, cmd), Is.False);
            Assert.That(handler.TryAccept(peer, Preview(7, 41)), Is.True);
        }

        [Test]
        public void StaleUpdatesCannotRestoreClearedPreviewEvenAtSequenceWrap()
        {
            var handler = new PlayerRoadPreviewHandler();
            RemotePlayer first = Player(1);
            Assert.That(handler.TryAccept(first, Preview(1, uint.MaxValue)), Is.True);
            Assert.That(handler.TryAccept(first, Preview(1, 0, clear: true)), Is.True);
            Assert.That(handler.TryAccept(first, Preview(1, uint.MaxValue)), Is.False);
            Assert.That(handler.TryAccept(first, Preview(1, 0)), Is.False);
            Assert.That(handler.TryAccept(first, Preview(1, 1)), Is.True);
            Assert.That(handler.TryAccept(Player(1), Preview(1, 0)), Is.True);
            Assert.That(handler.TryAccept(Player(2), Preview(2, 0)), Is.True);
        }

        [Test]
        public void OnlyJoinedSendersCanUseTheTransientChannelWithoutAutomaticRelay()
        {
            var handler = new PlayerRoadPreviewHandler();
            Assert.That(handler.Channel, Is.EqualTo(DeliveryChannel.Transient));
            Assert.That(handler.TransactionCmd, Is.False);
            Assert.That(handler.RelayOnServer, Is.False);
            Assert.That(handler.AllowBeforeJoined, Is.False);
            Assert.That(handler.TryAccept(null, Preview(1, 1)), Is.False);
            Assert.That(handler.TryAccept(Player(1), Preview(2, 1)), Is.False);
            Assert.That(handler.TryAccept(Player(1, PlayerStatus.LOADING_MAP), Preview(1, 1)), Is.False);
            Assert.That(handler.TryAccept(Player(0), Preview(0, 1)), Is.True);
        }
    }
}
