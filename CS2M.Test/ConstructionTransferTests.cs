extern alias ModAssembly;
extern alias MsgPack;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.City;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Net = ModAssembly::LiteNetLib;

namespace CS2M.Test
{
    public class ConstructionTransferTests
    {
        private static void AcceptManifest(WorldUpload upload)
        {
            upload.Prepare(new[] { new byte[1] }, 1);
            upload.AcceptHave(new WorldTransferCommand
            {
                Kind = WorldTransferKind.Have, TransferId = upload.Id, Payload = new byte[1]
            });
        }

        [Test]
        public void ChangedCityRetriesDocumentsBeforeBufferingEdits()
        {
            var sent = new List<byte[]>();
            var upload = new WorldUpload(7);
            Assert.That(upload.MarkSnapshotWritten(42, 41), Is.False);
            Assert.That(upload.SnapshotRevision, Is.Zero);
            upload.QueueEdit(new byte[] { 43 });
            Assert.That(upload.MarkSnapshotWritten(43, 43), Is.True);
            upload.QueueEdit(new byte[] { 44 });
            Assert.That(upload.MarkSnapshotWritten(44, 44), Is.False);
            Assert.That(upload.SnapshotRevision, Is.EqualTo(43));
            AcceptManifest(upload);
            Assert.That(upload.Finish(7, sent.Add, out int count), Is.True);
            Assert.That(count, Is.EqualTo(1));
            Assert.That(sent[0], Is.EqualTo(new byte[] { 44 }));
        }

        [Test]
        public void CancelAndStaleAcknowledgementsCannotFlushTheWrongMap()
        {
            var sent = new List<byte[]>();
            var upload = new WorldUpload(7);
            upload.MarkSnapshotWritten();
            upload.QueueEdit(new byte[] { 1 });
            Assert.That(upload.Finish(7, sent.Add, out _), Is.False);
            AcceptManifest(upload);
            Assert.That(upload.Finish(6, sent.Add, out _), Is.False);
            upload.Cancel();
            Assert.That(upload.Finish(7, sent.Add, out _), Is.False);
            Assert.That(sent, Is.Empty);
        }

        [Test]
        public void OneWarningPerDesyncEpisode()
        {
            var guard = new ToolReplayGuard();
            Assert.That(guard.ShouldWarn(), Is.True);
            for (int i = 0; i < 10; i++)
            {
                guard.ObserveChecksum(false);
                Assert.That(guard.ShouldWarn(), Is.False);
            }
            guard.ObserveChecksum(true);
            Assert.That(guard.ShouldWarn(), Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LoopbackDeliversConstructionOnceInOrderAcrossMapLoad(bool resync)
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(WorldTransferCommand).Assembly)
                .Build();
            byte[] Edit(uint seq, string tool) => MessagePackSerializer.Serialize<CommandBase>(new ToolActionCommand
            {
                ToolName = tool, ActionSeq = seq,
                AssignedBindings = { new EntityNetIdBinding { NetId = 100 + seq, CanonicalKey = "object-" + seq } }
            }, model);

            var hostEvents = new Net.EventBasedNetListener();
            var guestEvents = new Net.EventBasedNetListener();
            var host = new Net.NetManager(hostEvents) { IPv6Enabled = false, AutoRecycle = true, UpdateTime = 1 };
            var guest = new Net.NetManager(guestEvents) { IPv6Enabled = false, AutoRecycle = true, UpdateTime = 1 };
            var upload = new WorldUpload(4);
            var received = new List<uint>();
            RemotePlayer player = null;
            hostEvents.ConnectionRequestEvent += r => r.AcceptIfKey("test");
            hostEvents.PeerConnectedEvent += peer =>
            {
                player = new RemotePlayer(peer, 1, "guest", PlayerType.CLIENT);
                // The normal event writes to Unity's native logger.
                player.PlayerStatusChangedEvent -= player.PlayerStatusChanged;
                if (resync) player.SetStatus(PlayerStatus.PLAYING);
                player.Upload = upload;
                player.SetStatus(PlayerStatus.DOWNLOADING_MAP);
                player.DeliverConstruction(Edit(1, "Already saved"), null);
                upload.MarkSnapshotWritten();
                player.DeliverConstruction(Edit(2, "Object Tool"), null);
                AcceptManifest(upload);
                var rate = new TaxRateCommand { Kind = TaxChangeKind.Total, Rate = 14 };
                Assert.That(NetworkManager.RequiresPanelPhase(rate), Is.True);
                player.DeliverConstruction(MessagePackSerializer.Serialize<CommandBase>(rate, model), null);
                player.DeliverConstruction(Edit(3, "Net Tool"), null);
                player.SetStatus(PlayerStatus.LOADING_MAP);
                peer.Send(new byte[] { 4 }, 0, Net.DeliveryMethod.ReliableOrdered);
            };
            hostEvents.NetworkReceiveEvent += (peer, reader, _, _) =>
            {
                var loaded = (ClientLevelLoadedCommand)MessagePackSerializer.Deserialize<CommandBase>(reader.GetRemainingBytes(), model);
                player.DeliverConstruction(Edit(4, "Object Tool"), resync ? peer : null);
                Assert.That(player.FinishWorldTransfer(loaded.TransferId, out int sent), Is.True);
                Assert.That(sent, Is.EqualTo(4));
                Assert.That(player.FinishWorldTransfer(loaded.TransferId, out _), Is.False);
                player.DeliverConstruction(Edit(5, "Own local edit"), peer);
                player.DeliverConstruction(Edit(6, "Net Tool"), null);
            };
            bool loadedMap = false;
            guestEvents.NetworkReceiveEvent += (peer, reader, channel, delivery) =>
            {
                var bytes = reader.GetRemainingBytes();
                if (bytes.Length == 1)
                {
                    loadedMap = true;
                    var reply = new ClientLevelLoadedCommand { TransferId = bytes[0] };
                    peer.Send(MessagePackSerializer.Serialize<CommandBase>(reply, model), 0, Net.DeliveryMethod.ReliableOrdered);
                    return;
                }
                Assert.That(loadedMap, Is.True);
                var command = MessagePackSerializer.Deserialize<CommandBase>(bytes, model);
                Assert.That(channel, Is.EqualTo((byte)DeliveryChannel.Gameplay));
                Assert.That(delivery, Is.EqualTo(Net.DeliveryMethod.ReliableOrdered));
                if (command is TaxRateCommand rate)
                {
                    Assert.That(rate.Kind, Is.EqualTo(TaxChangeKind.Total));
                    Assert.That(rate.Rate, Is.EqualTo(14));
                    received.Add(0);
                    return;
                }
                var action = (ToolActionCommand)command;
                Assert.That(action.AssignedBindings[0].NetId, Is.EqualTo(100 + action.ActionSeq));
                received.Add(action.ActionSeq);
            };
            try
            {
                Assert.That(host.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                Assert.That(guest.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                guest.Connect(new IPEndPoint(IPAddress.Loopback, host.LocalPort), "test");
                var watch = Stopwatch.StartNew();
                while (!received.Contains(6) && watch.ElapsedMilliseconds < 5000)
                {
                    host.PollEvents();
                    guest.PollEvents();
                    Thread.Sleep(1);
                }
                Assert.That(received, Is.EqualTo(new uint[] { 2, 0, 3, 4, 6 }));
            }
            finally
            {
                upload.Cancel();
                guest.Stop();
                host.Stop();
            }
        }
    }
}
