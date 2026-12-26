extern alias MsgPack;
using System;
using System.Collections.Generic;
using System.Linq;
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
    public class BindingInventoryTests
    {
        private static Dictionary<ulong, int> Registry(params ulong[] ids) => ids.ToDictionary(id => id, _ => 1);

        private static RemotePlayer Player(PlayerStatus status = PlayerStatus.PLAYING)
        {
            var player = new RemotePlayer(7, "peer", PlayerType.CLIENT);
            player.PlayerStatusChangedEvent -= player.PlayerStatusChanged;
            player.SetStatus(status);
            return player;
        }

        [Test]
        public void PagesStartAtOneAndWalkBackwardFromTheNewestId()
        {
            var host = Registry(1, 8, 9, 65536, 65537, 131072, 131073, 131080, 131081);
            var newest = BindingInventory.CreatePage(host, 131082, 0, 42);
            Assert.That(newest.FromId, Is.EqualTo(131073UL));
            Assert.That(newest.NextId, Is.EqualTo(65537UL));
            Assert.That(newest.Revision, Is.EqualTo(42));
            Assert.That(newest.Presence, Is.EqualTo(new byte[] { 0x81, 0x01 }));
            Assert.That(BindingInventory.FindMissing(Registry(3, 131080), newest),
                Is.EqualTo(new ulong[] { 131081, 131073 }));

            var middle = BindingInventory.CreatePage(host, 131082, newest.NextId, 42);
            Assert.That(middle.NextId, Is.EqualTo(1UL));
            Assert.That(middle.Presence, Has.Length.EqualTo(8192));
            Assert.That(BindingInventory.FindMissing(Registry(), middle), Is.EqualTo(new ulong[] { 131072, 65537 }));

            var oldest = BindingInventory.CreatePage(host, 131082, middle.NextId, 42);
            Assert.That(oldest.NextId, Is.Zero);
            Assert.That(oldest.Presence[0], Is.EqualTo(0x81));
            Assert.That(oldest.Presence[1], Is.EqualTo(1));
            Assert.That(oldest.Presence[8191], Is.EqualTo(0x80));
            Assert.That(BindingInventory.FindMissing(host, oldest), Is.Empty);
        }

        [Test]
        public void EmptyAndExactlyFullPagesHaveNoExtraPage()
        {
            var empty = BindingInventory.CreatePage(Registry(), 1, 0, 0);
            Assert.That(empty.FromId, Is.EqualTo(1UL));
            Assert.That(empty.NextId, Is.Zero);
            Assert.That(empty.Presence, Is.Empty);
            Assert.That(BindingInventory.FindMissing(Registry(1), empty), Is.Empty);

            var full = BindingInventory.CreatePage(Registry(65536), 65537, 0, 0);
            Assert.That(full.FromId, Is.EqualTo(1UL));
            Assert.That(full.NextId, Is.Zero);
            Assert.That(full.Presence, Has.Length.EqualTo(8192));
            Assert.That(BindingInventory.FindMissing(Registry(), full), Is.EqualTo(new ulong[] { 65536 }));
        }

        [Test]
        public void DifferencesContainOnlyHostIdsAndFitOneRefreshRequest()
        {
            var page = new BindingInventoryCommand { FromId = 1, Presence = Enumerable.Repeat(byte.MaxValue, 8192).ToArray() };
            var missing = BindingInventory.FindMissing(Registry(65536, 65535, 65533), page);
            Assert.That(missing, Has.Length.EqualTo(256));
            Assert.That(missing[0], Is.EqualTo(65534UL));
            Assert.That(missing[1], Is.EqualTo(65532UL));
            Assert.That(missing[255], Is.EqualTo(65278UL));
        }

        [Test]
        public void HighestPageCannotWrapOrCreateAnUnrepresentableNextId()
        {
            const ulong last = ulong.MaxValue - 1;
            var page = BindingInventory.CreatePage(Registry(last), ulong.MaxValue, 0, long.MaxValue);
            Assert.That(page.FromId, Is.EqualTo(ulong.MaxValue - 65534));
            Assert.That(page.Presence, Has.Length.EqualTo(8192));
            Assert.That(page.Presence[8191], Is.EqualTo(0x20));
            Assert.That(BindingInventory.FindMissing(Registry(), page), Is.EqualTo(new[] { last }));
            page.Presence[8191] = 0x40;
            Assert.That(BindingInventory.FindMissing(Registry(), page), Is.Null);
            page.Presence[8191] = 0x80;
            Assert.That(BindingInventory.FindMissing(Registry(), page), Is.Null);
            Assert.That(BindingInventory.CreatePage(Registry(), 0, 0, 0), Is.Null);
            Assert.That(BindingInventory.CreatePage(Registry(), 10, ulong.MaxValue, 0), Is.Null);
        }

        [Test]
        public void RejectsMalformedPagesBeforeComparingIds()
        {
            var page = BindingInventory.CreatePage(Registry(65537), 65538, 0, 1);
            Assert.That(BindingInventory.IsValidResponse(page), Is.True);
            page.SenderId = 1;
            Assert.That(BindingInventory.IsValidResponse(page), Is.False);
            page.SenderId = 0;
            page.NextId = 0;
            Assert.That(BindingInventory.IsValidResponse(page), Is.False);
            page.FromId = 0;
            Assert.That(BindingInventory.IsValidResponse(page), Is.False);
            page.FromId = 2;
            Assert.That(BindingInventory.IsValidResponse(page), Is.False);
            page.FromId = 1;
            page.Presence = null;
            Assert.That(BindingInventory.IsValidResponse(page), Is.False);
            page.Presence = new byte[8193];
            Assert.That(BindingInventory.IsValidResponse(page), Is.False);
            page.Presence = Array.Empty<byte>();
            page.Revision = -1;
            Assert.That(BindingInventory.IsValidResponse(page), Is.False);
        }

        [Test]
        public void RequestsAreRateLimitedPerConnectionOnlyAfterValidation()
        {
            var handler = new BindingInventoryHandler();
            var player = Player();
            var cmd = new BindingInventoryCommand { SenderId = 7, Revision = 42 };
            bool Accept(long now) => handler.TryAcceptRequest(player, cmd, 42, 65537, now);
            Assert.That(handler.TryAcceptRequest(Player(PlayerStatus.LOADING_MAP), cmd, 42, 65537, 0), Is.False);
            Assert.That(handler.TryAcceptRequest(player, cmd, 41, 65537, 0), Is.False);
            player.Upload = new WorldUpload(1);
            Assert.That(Accept(0), Is.False);
            player.Upload = null;
            cmd.FromId = 2;
            Assert.That(Accept(0), Is.False);
            cmd.FromId = 65537;
            Assert.That(Accept(0), Is.False);
            cmd.FromId = 0;
            cmd.Presence = Array.Empty<byte>();
            Assert.That(Accept(0), Is.False);
            cmd.Presence = null;
            cmd.NextId = 1;
            Assert.That(Accept(0), Is.False);
            cmd.NextId = 0;
            Assert.That(Accept(0), Is.True);
            Assert.That(Accept(999), Is.False);
            Assert.That(handler.TryAcceptRequest(Player(), cmd, 42, 65537, 999), Is.True);
            Assert.That(Accept(1000), Is.True);
        }

        [Test]
        public void RequestAndFullReplyRoundTripOnTheSeparateReliableLane()
        {
            var handler = new BindingInventoryHandler();
            Assert.That(handler.Channel, Is.EqualTo(DeliveryChannel.WorldTransfer));
            Assert.That(handler.AllowBeforeJoined, Is.False);
            Assert.That(handler.RelayOnServer, Is.False);
            Assert.That(handler.TransactionCmd, Is.False);

            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(BindingInventoryCommand).Assembly)
                .Build();
            BindingInventoryCommand RoundTrip(BindingInventoryCommand cmd) =>
                (BindingInventoryCommand)MessagePackSerializer.Deserialize<CommandBase>(
                    MessagePackSerializer.Serialize<CommandBase>(cmd, model), model);

            var request = RoundTrip(new BindingInventoryCommand { SenderId = 7, FromId = 65537, Revision = 42 });
            Assert.That(handler.TryAcceptRequest(Player(), request, 42, 131073, 0), Is.True);
            var response = RoundTrip(BindingInventory.CreatePage(Registry(131072), 131073, request.FromId, request.Revision));
            Assert.That(response.Revision, Is.EqualTo(42));
            Assert.That(response.NextId, Is.EqualTo(1UL));
            Assert.That(response.Presence, Has.Length.EqualTo(8192));
            Assert.That(BindingInventory.FindMissing(Registry(), response), Is.EqualTo(new ulong[] { 131072 }));
        }
    }
}
