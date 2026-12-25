extern alias MsgPack;
using System;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.Internal;
using CS2M.Networking;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class PlayerBuildingPreviewTests
    {
        private static RemotePlayer Player(int id, PlayerStatus status = PlayerStatus.PLAYING)
        {
            var player = new RemotePlayer(id, "peer", id == 0 ? PlayerType.SERVER : PlayerType.CLIENT);
            player.PlayerStatusChangedEvent -= player.PlayerStatusChanged;
            player.SetStatus(status);
            return player;
        }

        private static PlayerBuildingPreviewCommand Preview(int sender, uint sequence, bool clear = false) => new()
        {
            SenderId = sender,
            Sequence = sequence,
            Values = clear ? Array.Empty<float>() : new[] { -1204.25f, 27.5f, 882.75f, -1.32f, 48f, 80f }
        };

        [TestCase(false)]
        [TestCase(true)]
        public void FootprintAndClearRoundTripInOneSmallPacket(bool clear)
        {
            var original = Preview(int.MaxValue, uint.MaxValue, clear);
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(PlayerBuildingPreviewCommand).Assembly)
                .Build();
            var bytes = MessagePackSerializer.Serialize<CommandBase>(original, model);
            Assert.That(bytes.Length, Is.LessThanOrEqualTo(64));
            var decoded = (PlayerBuildingPreviewCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, model);
            Assert.That(decoded.SenderId, Is.EqualTo(original.SenderId));
            Assert.That(decoded.Sequence, Is.EqualTo(original.Sequence));
            Assert.That(decoded.Values, Is.EqualTo(original.Values));
            Assert.That(decoded.IsValid(), Is.True);
        }

        [TestCase(0, float.NaN)]
        [TestCase(1, float.NegativeInfinity)]
        [TestCase(2, float.PositiveInfinity)]
        [TestCase(0, -100001f)]
        [TestCase(2, 100001f)]
        [TestCase(3, float.NaN)]
        [TestCase(3, 6.29f)]
        [TestCase(3, -6.29f)]
        [TestCase(4, float.NaN)]
        [TestCase(4, 0f)]
        [TestCase(4, 4097f)]
        [TestCase(5, -1f)]
        [TestCase(5, float.PositiveInfinity)]
        [TestCase(5, 4097f)]
        public void RejectsInvalidGeometryWithoutConsumingTheSequence(int index, float value)
        {
            var handler = new PlayerBuildingPreviewHandler();
            var peer = Player(3);
            var invalid = Preview(3, 12);
            invalid.Values[index] = value;
            Assert.That(handler.TryAccept(peer, invalid), Is.False);
            Assert.That(handler.TryAccept(peer, Preview(3, 11)), Is.True);
        }

        [Test]
        public void MissingOrMalformedDataCannotClearAPreview()
        {
            var handler = new PlayerBuildingPreviewHandler();
            var peer = Player(3);
            var command = Preview(3, 1);
            command.Values = new[] { 100000f, 0f, -100000f, (float)(2 * Math.PI), 4096f, 4096f };
            Assert.That(handler.TryAccept(peer, command), Is.True);
            command.Sequence++;
            command.Values = null;
            Assert.That(handler.TryAccept(peer, command), Is.False);
            command.Values = new float[5];
            Assert.That(handler.TryAccept(peer, command), Is.False);
            command.Values = new[] { 0f, 0f, 0f, 0f, 48f, 80f, 1f };
            Assert.That(handler.TryAccept(peer, command), Is.False);
            Assert.That(handler.TryAccept(peer, Preview(3, 2, clear: true)), Is.True);
        }

        [Test]
        public void SequenceIsScopedToTheConnectionAndProtectsClearAcrossWrap()
        {
            var handler = new PlayerBuildingPreviewHandler();
            var peer = Player(1);
            Assert.That(handler.TryAccept(peer, Preview(1, uint.MaxValue)), Is.True);
            Assert.That(handler.TryAccept(peer, Preview(1, 0, clear: true)), Is.True);
            Assert.That(handler.TryAccept(peer, Preview(1, uint.MaxValue)), Is.False);
            Assert.That(handler.TryAccept(peer, Preview(1, 0)), Is.False);
            Assert.That(handler.TryAccept(peer, Preview(1, 1)), Is.True);
            Assert.That(handler.TryAccept(Player(1), Preview(1, 0)), Is.True);
            Assert.That(handler.TryAccept(Player(2), Preview(2, 0)), Is.True);
        }

        [Test]
        public void RelayRequiresAJoinedSenderAndUsesTheTransientChannel()
        {
            var handler = new PlayerBuildingPreviewHandler();
            Assert.That(handler.Channel, Is.EqualTo(DeliveryChannel.Transient));
            Assert.That(handler.TransactionCmd, Is.False);
            Assert.That(handler.RelayOnServer, Is.False);
            Assert.That(handler.AllowBeforeJoined, Is.False);
            Assert.That(handler.TryAccept(null, Preview(1, 1)), Is.False);
            Assert.That(handler.TryAccept(Player(1), null), Is.False);
            Assert.That(handler.TryAccept(Player(1), Preview(0, 1)), Is.False);
            Assert.That(handler.TryAccept(Player(1, PlayerStatus.LOADING_MAP), Preview(1, 1)), Is.False);
            Assert.That(handler.TryAccept(Player(0), Preview(0, 1)), Is.True);
        }
    }
}
