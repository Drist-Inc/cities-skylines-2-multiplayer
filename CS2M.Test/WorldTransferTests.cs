extern alias ModAssembly;
extern alias MsgPack;
using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Net = ModAssembly::LiteNetLib;

namespace CS2M.Test
{
    public class WorldTransferTests
    {
        [TestCase("127.0.0.1", false)]
        [TestCase("::1", false)]
        [TestCase("::ffff:127.0.0.1", false)]
        [TestCase("192.168.10.3", true)]
        [TestCase("::ffff:10.0.0.2", true)]
        [TestCase("2001:db8::1", true)]
        public void LoopbackSkipsPatchesWithoutExcludingVpnClients(string address, bool expected) =>
            Assert.That(WorldUpload.UseFramePatches(IPAddress.Parse(address)), Is.EqualTo(expected));

        [Test]
        public void ManifestRemainsCompatibleWithReleased132()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(WorldTransferCommand).Assembly)
                .Build();
            var cmd = new WorldTransferCommand
            {
                Kind = WorldTransferKind.Manifest, TransferId = 7,
                Manifest = new WorldManifest { SnapshotRevision = 3, TotalBytes = 17, Prefixes = new byte[] { 22 } },
                TcpToken = new byte[] { 42 }, Payload = new byte[] { 67 }
            };
            // Fixture emitted by the released 1.3.2 DLL. Its formatter rejects
            // additional keys even at the end of WorldManifest.
            var legacy = Convert.FromBase64String("FwgAAAHCAgEDAwDEARYBAwIRBMQBQwUABsQBKgcH");
            var wire = MessagePackSerializer.Serialize<CommandBase>(cmd, model);
            Assert.That(wire, Is.EqualTo(legacy));
            var parsed = (WorldTransferCommand)MessagePackSerializer.Deserialize<CommandBase>(legacy, model);
            Assert.That(parsed.Manifest.SnapshotRevision, Is.EqualTo(3));
            Assert.That(parsed.Manifest.TotalBytes, Is.EqualTo(17));
            Assert.That(parsed.Manifest.Prefixes, Is.EqualTo(new byte[] { 22 }));
            Assert.That(parsed.TcpToken, Is.EqualTo(new byte[] { 42 }));
            Assert.That(parsed.Payload, Is.EqualTo(new byte[] { 67 }));
        }

        [Test]
        public void UntilManifestAndMatchingBitmapArriveSenderStaysIdle()
        {
            var upload = new WorldUpload(9);
            var have = new WorldTransferCommand { Kind = WorldTransferKind.Have, TransferId = 9, Payload = new byte[1] };
            upload.AcceptHave(have);
            Assert.That(upload.Ready, Is.False);
            upload.Prepare(new[] { new byte[1] }, 1);
            have.TransferId = 8;
            upload.AcceptHave(have);
            Assert.That(upload.Ready, Is.False);
            have.TransferId = 9;
            upload.AcceptHave(have);
            Assert.That(upload.Ready, Is.True);
            Assert.That(Enumerable.Range(0, 4).Select(WorldUpload.Channel), Is.EqualTo(new byte[] { 1, 3, 4, 5 }));
        }

        [Test]
        public async Task LoopbackResumesMixedBlocksAndTransfersChangedBlockAgain()
        {
            const int count = 65;
            const int length = (count - 1) * WorldDownload.BlockSize + 19;
            var random = new Random(11);
            var blocks = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                blocks[i] = new byte[i == count - 1 ? 19 : WorldDownload.BlockSize];
                if (i % 2 == 0) random.NextBytes(blocks[i]);
                else blocks[i][0] = (byte)i; // compressible but unique, not a city of identical blocks
            }
            var previous = new WorldDownload(length, WorldDownload.BuildManifest(blocks, length));
            for (int i = 0; i < 13; i++) previous.Add(i, blocks[i]);
            blocks[2] = new byte[WorldDownload.BlockSize];
            (blocks[0], blocks[17]) = (blocks[17], blocks[0]); // only old index 0 was cached

            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(WorldTransferCommand).Assembly)
                .Build();
            byte[] Serialize(WorldTransferCommand cmd) => MessagePackSerializer.Serialize<CommandBase>(cmd, model);
            WorldTransferCommand Read(Net.NetPacketReader reader) =>
                (WorldTransferCommand)MessagePackSerializer.Deserialize<CommandBase>(reader.GetRemainingBytes(), model);

            var hostEvents = new Net.EventBasedNetListener();
            var guestEvents = new Net.EventBasedNetListener();
            var server = new Net.NetManager(hostEvents) { ChannelsCount = 2 + WorldTransferPacer.MaxLanes, UpdateTime = 1, AutoRecycle = true, IPv6Enabled = false, EnableStatistics = true };
            var client = new Net.NetManager(guestEvents) { ChannelsCount = 2 + WorldTransferPacer.MaxLanes, UpdateTime = 1, AutoRecycle = true, IPv6Enabled = false };
            var upload = new WorldUpload(42);
            WorldDownload download = null;
            Task<string> sending = null;
            int sent = 0, compressed = 0;
            hostEvents.ConnectionRequestEvent += r => r.AcceptIfKey("test");
            hostEvents.PeerConnectedEvent += peer =>
            {
                peer.Send(Serialize(upload.Prepare(blocks, length)), 0, Net.DeliveryMethod.ReliableOrdered);
                sending = upload.SendAsync(peer, blocks, Serialize);
            };
            hostEvents.NetworkReceiveEvent += (_, reader, _, _) => upload.AcceptHave(Read(reader));
            guestEvents.NetworkReceiveEvent += (peer, reader, channel, _) =>
            {
                var msg = Read(reader);
                Assert.That(msg.TransferId, Is.EqualTo(upload.Id));
                if (msg.Kind == WorldTransferKind.Manifest)
                {
                    Assert.That(channel, Is.Zero);
                    download = new WorldDownload(msg.Manifest.TotalBytes, msg.Payload, previous);
                    peer.Send(Serialize(new WorldTransferCommand
                    {
                        TransferId = msg.TransferId, Kind = WorldTransferKind.Have, Payload = download.GetHaveBitmap()
                    }), 0, Net.DeliveryMethod.ReliableOrdered);
                    return;
                }
                Assert.That(msg.Kind, Is.EqualTo(WorldTransferKind.Block));
                Assert.That(channel, Is.InRange((byte)1, (byte)(WorldTransferPacer.MaxLanes + 1)));
                Assert.That(channel, Is.Not.EqualTo((byte)2));
                Assert.That(download.Add(msg.BlockIndex, WorldBlockCodec.Decode(msg.Payload, msg.Compressed)), Is.True);
                sent++;
                if (msg.Compressed) compressed++;
            };

            try
            {
                Assert.That(server.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                Assert.That(client.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                client.Connect(new IPEndPoint(IPAddress.Loopback, server.LocalPort), "test");
                var watch = Stopwatch.StartNew();
                while (download?.Complete != true && watch.ElapsedMilliseconds < 15000)
                {
                    server.PollEvents();
                    client.PollEvents();
                    if (sending?.IsFaulted == true) await sending;
                    Thread.Sleep(1);
                }

                Assert.That(download?.Complete, Is.True);
                TestContext.Out.WriteLine(await sending);
                Assert.That(download.MemoryHits, Is.EqualTo(12));
                Assert.That(download.RelocatedHits, Is.EqualTo(1));
                Assert.That(sent, Is.EqualTo(count - 12));
                Assert.That(compressed, Is.InRange(1, sent - 1));
                using var result = download.ToStream();
                for (int i = 0; i < count; i++)
                    Assert.That(blocks[i].SequenceEqual(result.GetSlices()[i]), Is.True);
            }
            finally
            {
                upload.Cancel();
                client.Stop();
                server.Stop();
            }
        }
    }
}
