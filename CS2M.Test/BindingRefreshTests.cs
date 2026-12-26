extern alias MsgPack;
using System;
using System.Collections.Generic;
using System.Linq;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Commands.Handler.Internal;
using CS2M.Networking;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class BindingRefreshTests
    {
        private static RemotePlayer Player(int id, PlayerStatus status = PlayerStatus.PLAYING)
        {
            var player = new RemotePlayer(id, "peer", PlayerType.CLIENT);
            player.PlayerStatusChangedEvent -= player.PlayerStatusChanged;
            player.SetStatus(status);
            return player;
        }

        private static BindingRefreshCommand Request(int sender, params ulong[] ids) =>
            new() { SenderId = sender, Ids = ids };

        private static BindingRefreshCommand Response(params ulong[] ids) => new()
        {
            Bindings = ids.Select(id => new EntityNetIdBinding { NetId = id, CanonicalKey = "Node|" + id }).ToList()
        };

        [Test]
        public void UsesJoinedOnlyReliableGameplayWithoutTransactionsOrRelay()
        {
            var handler = new BindingRefreshHandler();
            Assert.That(handler.Channel, Is.EqualTo(DeliveryChannel.Gameplay));
            Assert.That(handler.AllowBeforeJoined, Is.False);
            Assert.That(handler.TransactionCmd, Is.False);
            Assert.That(handler.RelayOnServer, Is.False);
        }

        [Test]
        public void FullBatchesRoundTripAsDistinctRequestAndResponseShapes()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(BindingRefreshCommand).Assembly)
                .Build();
            BindingRefreshCommand RoundTrip(BindingRefreshCommand cmd) =>
                (BindingRefreshCommand)MessagePackSerializer.Deserialize<CommandBase>(
                    MessagePackSerializer.Serialize<CommandBase>(cmd, model), model);

            var ids = Enumerable.Range(1, 256).Select(i => (ulong)i).ToArray();
            var request = RoundTrip(Request(7, ids));
            Assert.That(BindingRefreshHandler.TryAcceptRequest(Player(7), request), Is.True);
            Assert.That(request.Ids, Is.EqualTo(ids));
            Assert.That(BindingRefreshHandler.IsValidResponse(request), Is.False);
            var response = RoundTrip(Response(ids));
            Assert.That(BindingRefreshHandler.IsValidResponse(response), Is.True);
            Assert.That(response.Bindings.Select(b => b.NetId), Is.EqualTo(ids));
            Assert.That(response.Bindings[255].CanonicalKey, Is.EqualTo("Node|256"));
            Assert.That(BindingRefreshHandler.IsValidResponse(RoundTrip(Response())), Is.True);
        }

        [Test]
        public void RateLimitIsPerJoinedPlayerAndSeparateFromHistoryReplay()
        {
            var player = Player(1);
            var request = Request(1, 3);
            Assert.That(BindingRefreshHandler.TryAcceptRequest(null, request), Is.False);
            Assert.That(BindingRefreshHandler.TryAcceptRequest(Player(1, PlayerStatus.LOADING_MAP), request), Is.False);
            Assert.That(BindingRefreshHandler.TryAcceptRequest(Player(2), request), Is.False);
            player.ReplayCooldown.Restart();
            bool accepted = BindingRefreshHandler.TryAcceptRequest(player, request);
            bool repeated = BindingRefreshHandler.TryAcceptRequest(player, Request(1, 4));
            Assert.That(accepted, Is.True);
            Assert.That(repeated, Is.False);
            Assert.That(BindingRefreshHandler.TryAcceptRequest(Player(2), Request(2, 4)), Is.True);
        }

        [Test]
        public void MalformedRequestsDoNotConsumeTheCooldown()
        {
            var player = Player(1);
            var oversized = Enumerable.Range(1, 257).Select(i => (ulong)i).ToArray();
            var mixed = Request(1, 11);
            mixed.Bindings = new List<EntityNetIdBinding>();
            foreach (var cmd in new[] { null, Request(1, null), Request(1), Request(1, 0), Request(1, 1, 2, 1),
                         Request(1, oversized), mixed })
            {
                Assert.That(BindingRefreshHandler.TryAcceptRequest(player, cmd), Is.False);
                Assert.That(player.BindingRefreshCooldown.IsRunning, Is.False);
            }
            Assert.That(BindingRefreshHandler.TryAcceptRequest(player, Request(1, ulong.MaxValue)), Is.True);
        }

        [Test]
        public void RejectsNonHostMixedOrInvalidRepliesAsAWhole()
        {
            var spoof = Response(1);
            spoof.SenderId = 2;
            var mixed = Response(1);
            mixed.Ids = Array.Empty<ulong>();
            var missing = Response(1);
            missing.Bindings.Add(null);
            var oversized = Response(Enumerable.Range(1, 257).Select(i => (ulong)i).ToArray());
            foreach (var cmd in new[] { null, new BindingRefreshCommand(), spoof, mixed, missing, oversized,
                         Response(0), Response(1, 2, 1) })
                Assert.That(BindingRefreshHandler.IsValidResponse(cmd), Is.False);

            var invalid = Response(1, 2);
            foreach (string key in new[] { null, "", "  " })
            {
                invalid.Bindings[1].CanonicalKey = key;
                Assert.That(BindingRefreshHandler.IsValidResponse(invalid), Is.False);
            }
        }
    }
}
