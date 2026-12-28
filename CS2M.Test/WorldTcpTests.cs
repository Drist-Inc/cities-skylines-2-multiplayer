extern alias ModAssembly;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using NUnit.Framework;
using Net = ModAssembly::LiteNetLib;

namespace CS2M.Test
{
    public class WorldTcpTests
    {
        private const int Size = WorldDownload.BlockSize;
        private const int Total = 3 * Size + 17;

        private static byte[][] Blocks()
        {
            var blocks = new[] { new byte[Size], new byte[Size], new byte[Size], new byte[17] };
            var random = new Random(121);
            foreach (var block in blocks) random.NextBytes(block);
            return blocks;
        }

        private static IPEndPoint FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { return (IPEndPoint)listener.LocalEndpoint; }
            finally { listener.Stop(); }
        }

        private static void Acknowledge(WorldUpload upload, WorldDownload download) =>
            upload.AcceptHave(new WorldTransferCommand
            {
                Kind = WorldTransferKind.Have, TransferId = upload.Id, Payload = download.GetHaveBitmap()
            });

        [Test]
        public async Task CachedAndNonContiguousBlocksRoundTripAndRequireFinalReceipt()
        {
            var endpoint = FreePort();
            var blocks = Blocks();
            var upload = new WorldUpload(11);
            try
            {
                var manifest = upload.Prepare(blocks, Total);
                Assert.That(upload.OfferTcp(manifest, endpoint.Address, endpoint.Port, blocks), Is.True);
                Assert.That(manifest.TcpToken, Has.Length.EqualTo(WorldTcp.TokenSize));
                var download = new WorldDownload(Total, manifest.Payload);
                download.Add(1, blocks[1]);
                var indices = new List<int>();
                await WorldTcp.DownloadAsync(endpoint, manifest.TcpToken, Total, download.GetHaveBitmap(),
                    (i, data) =>
                    {
                        download.Add(i, data);
                        indices.Add(i);
                    }, CancellationToken.None);
                Assert.That(indices, Is.EqualTo(new[] { 0, 2, 3 }));
                Assert.That(download.Complete, Is.True);
                Assert.That(upload.Ready, Is.False);
                Acknowledge(upload, download);
                Assert.That(upload.Ready, Is.True);
            }
            finally { upload.Cancel(); }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task WrongPeerOrTokenCannotReadMap(bool badAddress)
        {
            var endpoint = FreePort();
            var blocks = Blocks();
            var upload = new WorldUpload(12);
            try
            {
                var manifest = upload.Prepare(blocks, Total);
                IPAddress peer = badAddress ? IPAddress.Parse("127.0.0.2") : endpoint.Address;
                Assert.That(upload.OfferTcp(manifest, peer, endpoint.Port, blocks), Is.True);
                if (!badAddress) manifest.TcpToken[15] ^= 0x80;
                int received = 0;
                Task task = WorldTcp.DownloadAsync(endpoint, manifest.TcpToken, Total, new byte[1],
                    (_, _) => received++, CancellationToken.None);
                await Task.WhenAny(task, Task.Delay(4000));
                Assert.That(task.IsFaulted, Is.True);
                _ = task.Exception;
                Assert.That(received, Is.Zero);
            }
            finally { upload.Cancel(); }
        }

        [Test]
        public async Task CompletedDownloadReleasesServerPortForNextPlayer()
        {
            var endpoint = FreePort();
            var blocks = Blocks();
            for (int id = 1; id <= 2; id++)
            {
                var upload = new WorldUpload(id);
                try
                {
                    var manifest = upload.Prepare(blocks, Total);
                    Assert.That(upload.OfferTcp(manifest, endpoint.Address, endpoint.Port, blocks), Is.True);
                    var download = new WorldDownload(Total, manifest.Payload);
                    var receiver = new TcpWorldReceiver(endpoint, manifest.TcpToken, download);
                    var watch = Stopwatch.StartNew();
                    while (!receiver.Done && watch.ElapsedMilliseconds < 5000) await Task.Delay(10);
                    receiver.Stop();
                    Assert.That(receiver.Error, Is.Null);
                    Assert.That(receiver.Transferred, Is.EqualTo(Total));
                    Acknowledge(upload, download);
                }
                finally { upload.Cancel(); }
            }
        }

        [Test]
        public void BusyPortDoesNotOfferTcpAndCancelReleasesTheListener()
        {
            var endpoint = FreePort();
            var blocks = Blocks();
            var first = new WorldUpload(13);
            var second = new WorldUpload(14);
            try
            {
                var one = first.Prepare(blocks, Total);
                var two = second.Prepare(blocks, Total);
                Assert.That(first.OfferTcp(one, endpoint.Address, endpoint.Port, blocks), Is.True);
                Assert.That(second.OfferTcp(two, endpoint.Address, endpoint.Port, blocks), Is.False);
                Assert.That(two.TcpToken, Is.Null);
                first.Cancel();
                Assert.That(second.OfferTcp(two, endpoint.Address, endpoint.Port, blocks), Is.True);
                Assert.That(two.TcpToken, Is.Not.EqualTo(one.TcpToken));
            }
            finally { first.Cancel(); second.Cancel(); }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task StalledFirstBlockRespectsCancellationAndDeadline(bool cancel)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var stop = new CancellationTokenSource();
            try
            {
                var transfer = WorldTcp.DownloadAsync((IPEndPoint)listener.LocalEndpoint,
                    new byte[WorldTcp.TokenSize], Total, new byte[1], (_, _) => Assert.Fail(), stop.Token);
                using var connection = await listener.AcceptTcpClientAsync();
                if (cancel) stop.Cancel();
                await Task.WhenAny(transfer, Task.Delay(4000));
                Assert.That(transfer.IsCompleted, Is.True);
                Assert.That(transfer.IsCanceled, Is.EqualTo(cancel));
                Assert.That(transfer.IsFaulted, Is.EqualTo(!cancel));
                _ = transfer.Exception;
            }
            finally { listener.Stop(); }
        }

        [Test]
        public async Task CorruptTcpBlockFallsBackToReliableUdpForExactlyTheUnverifiedRemainder()
        {
            var hostEvents = new Net.EventBasedNetListener();
            var clientEvents = new Net.EventBasedNetListener();
            var host = new Net.NetManager(hostEvents) { IPv6Enabled = false, ChannelsCount = 2 + WorldTransferPacer.MaxLanes, UpdateTime = 1 };
            var client = new Net.NetManager(clientEvents) { IPv6Enabled = false, ChannelsCount = 2 + WorldTransferPacer.MaxLanes, UpdateTime = 1, AutoRecycle = true };
            var blocks = Blocks();
            var upload = new WorldUpload(15);
            var manifest = upload.Prepare(blocks, Total);
            var download = new WorldDownload(Total, manifest.Payload);
            download.Add(2, blocks[2]);
            var udp = new List<int>();
            Net.NetPeer peer = null;
            hostEvents.ConnectionRequestEvent += request => request.AcceptIfKey("world-test");
            hostEvents.PeerConnectedEvent += connection => peer = connection;
            clientEvents.NetworkReceiveEvent += (_, reader, _, delivery) =>
            {
                Assert.That(delivery, Is.EqualTo(Net.DeliveryMethod.ReliableOrdered));
                int index = reader.GetByte();
                bool compressed = reader.GetByte() != 0;
                download.Add(index, WorldBlockCodec.Decode(reader.GetRemainingBytes(), compressed));
                udp.Add(index);
            };
            try
            {
                // The ephemeral allocator may return a whole run of ports
                // excluded by the other protocol on Windows. Use independent
                // loopback candidates and hold TCP while LiteNetLib binds UDP.
                bool started = false;
                var ports = new Random();
                for (int attempt = 0; attempt < 16 && !started; ++attempt)
                {
                    int port = ports.Next(16000, 46000);
                    var reservation = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                    try
                    {
                        try { reservation.Start(); }
                        catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                        {
                            continue;
                        }
                        started = host.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, port);
                    }
                    finally { reservation.Stop(); }
                }
                Assert.That(started, Is.True);
                Assert.That(client.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                var endpoint = new IPEndPoint(IPAddress.Loopback, host.LocalPort);
                client.Connect(endpoint, "world-test");
                var watch = Stopwatch.StartNew();
                while (peer == null && watch.ElapsedMilliseconds < 5000)
                {
                    host.PollEvents();
                    client.PollEvents();
                    Thread.Sleep(1);
                }
                Assert.That(peer, Is.Not.Null);
                var corrupted = Blocks();
                corrupted[1][0] ^= 1;
                Assert.That(upload.OfferTcp(manifest, peer.Address, host.LocalPort, corrupted), Is.True);
                Task<string> sending = upload.SendAsync(peer, blocks, cmd =>
                {
                    var packet = new byte[2 + cmd.Payload.Length];
                    packet[0] = (byte)cmd.BlockIndex;
                    packet[1] = (byte)(cmd.Compressed ? 1 : 0);
                    cmd.Payload.CopyTo(packet, 2);
                    return packet;
                });
                try
                {
                    await WorldTcp.DownloadAsync(endpoint, manifest.TcpToken, Total, download.GetHaveBitmap(),
                        (i, data) => download.Add(i, data), CancellationToken.None);
                    Assert.Fail("Damaged block was accepted.");
                }
                catch (InvalidDataException) { }
                Assert.That(download.GetHaveBitmap(), Is.EqualTo(new byte[] { 5 }));
                Acknowledge(upload, download);
                while (!download.Complete && watch.ElapsedMilliseconds < 10000)
                {
                    host.PollEvents();
                    client.PollEvents();
                    if (sending.IsFaulted) await sending;
                    Thread.Sleep(1);
                }
                Assert.That(download.Complete, Is.True);
                Assert.That(udp, Is.EquivalentTo(new[] { 1, 3 }));
                TestContext.Out.WriteLine(await sending);
            }
            finally { upload.Cancel(); client.Stop(); host.Stop(); }
        }
    }
}
