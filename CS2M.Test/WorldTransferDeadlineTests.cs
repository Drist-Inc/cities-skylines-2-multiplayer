extern alias ModAssembly;
using System.Diagnostics;
using System.Net;
using System.Threading;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using NUnit.Framework;
using Net = ModAssembly::LiteNetLib;

namespace CS2M.Test
{
    public class WorldTransferDeadlineTests
    {
        private const int Idle = WorldTransferDeadline.DownloadIdleMs;
        private const int Load = WorldTransferDeadline.LoadMs;

        [Test]
        public void SlowTcpAndUdpFallbackHaveNoTotalDurationLimit()
        {
            var deadline = new WorldTransferDeadline();
            long now = WorldTransferDeadline.PreparationMs - 1;
            Assert.That(deadline.Expired(now, false, false, 0, 0, 0, false), Is.Null);
            Assert.That(deadline.Expired(now, true, false, 0, 0, 0, false), Is.Null);
            for (int i = 1; i <= 20; i++)
                Assert.That(deadline.Expired(now += Idle - 1, true, false, i * 1024, 0, 0, false), Is.Null);
            Assert.That(deadline.Expired(now += Idle - 1, true, true, 20480, 0, 0, false), Is.Null);
            for (int block = 1; block <= 20; block++)
                Assert.That(deadline.Expired(now += Idle - 1, true, true, 20480, block, 8, false), Is.Null);
            for (int queue = 7; queue >= 0; queue--)
                Assert.That(deadline.Expired(now += Idle - 1, true, true, 20480, 20, queue, true), Is.Null);
            Assert.That(deadline.Expired(now + Load - 1, true, true, 20480, 20, 0, true), Is.Null);
            Assert.That(deadline.Expired(now + Load, true, true, 20480, 20, 0, true),
                Does.Contain("ClientLevelLoaded"));
        }

        [TestCase(false, 0, 0, 0, false)]
        [TestCase(false, 2048, 0, 0, false)]
        [TestCase(true, 2048, 0, 0, false)]
        [TestCase(true, 0, 4, 72, false)]
        [TestCase(true, 0, 4, 12, true)]
        public void NoProgressExpiresEvenWithKeepalivesOrDuplicateHave(
            bool have, int tcp, int blocks, int queued, bool sent)
        {
            var deadline = new WorldTransferDeadline();
            Assert.That(deadline.Expired(0, true, have, tcp, blocks, queued, sent), Is.Null);
            Assert.That(deadline.Expired(Idle - 1, true, have, tcp, blocks, queued, sent), Is.Null);
            Assert.That(deadline.Expired(Idle, true, have, tcp, blocks, queued, sent),
                Does.Contain("downloading"));
        }

        private static RemotePlayer Guest(int id, bool resync)
        {
            var player = new RemotePlayer(id, "guest", PlayerType.CLIENT);
            player.PlayerStatusChangedEvent -= player.PlayerStatusChanged;
            if (resync) player.SetStatus(PlayerStatus.PLAYING);
            player.Upload = new WorldUpload(id);
            player.SetStatus(PlayerStatus.DOWNLOADING_MAP);
            return player;
        }

        private static void CachedMap(RemotePlayer player)
        {
            var upload = player.Upload;
            upload.MarkSnapshotWritten();
            upload.Prepare(new[] { new byte[1] }, 1);
            upload.AcceptHave(new WorldTransferCommand
            {
                Kind = WorldTransferKind.Have, TransferId = upload.Id, Payload = new byte[] { 1 }
            });
            player.SetStatus(PlayerStatus.LOADING_MAP);
            Assert.That(player.ExpireTransfer(upload, 0), Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MissingLoadedReplyReleasesOnlyTheStalledPlayer(bool resync)
        {
            var stalled = Guest(1, resync);
            var other = Guest(2, false);
            CachedMap(stalled);
            CachedMap(other);
            var upload = stalled.Upload;
            var healthy = other.Upload;
            upload.QueueEdit(new byte[] { 1 });
            Assert.That(stalled.ExpireTransfer(upload, Load), Does.Contain("ClientLevelLoaded"));
            Assert.That(stalled.Upload, Is.Null);
            Assert.That(upload.Stopped.IsCancellationRequested, Is.True);
            Assert.That(stalled.FinishWorldTransfer(upload.Id, out _), Is.False);
            Assert.That(healthy.Stopped.IsCancellationRequested, Is.False);
            Assert.That(other.FinishWorldTransfer(healthy.Id, out _), Is.True);
            Assert.That(other.PlayerStatus, Is.EqualTo(PlayerStatus.PLAYING));
            Assert.That(other.ExpireTransfer(healthy, Load), Is.Null);
        }

        [Test]
        public void StaleDeadlineCannotInterruptLaterResyncOrDisconnect()
        {
            var player = Guest(1, false);
            CachedMap(player);
            var first = player.Upload;
            Assert.That(player.FinishWorldTransfer(first.Id, out _), Is.True);
            var second = player.Upload = new WorldUpload(2);
            player.SetStatus(PlayerStatus.DOWNLOADING_MAP);
            Assert.That(player.ExpireTransfer(first, Load + 1), Is.Null);
            Assert.That(player.Upload, Is.SameAs(second));
            Assert.That(second.Stopped.IsCancellationRequested, Is.False);
            player.HandleDisconnect();
            Assert.That(second.Stopped.IsCancellationRequested, Is.True);
            Assert.That(player.ExpireTransfer(second, Load + 1), Is.Null);
        }

        [Test]
        public void StalledSnapshotHasItsOwnTimeout()
        {
            var player = Guest(1, false);
            var upload = player.Upload;
            Assert.That(player.ExpireTransfer(upload, WorldTransferDeadline.PreparationMs - 1), Is.Null);
            Assert.That(player.ExpireTransfer(upload, WorldTransferDeadline.PreparationMs), Does.Contain("snapshot"));
            Assert.That(player.Upload, Is.Null);
            Assert.That(upload.Stopped.IsCancellationRequested, Is.True);
        }

        [Test]
        public void LoopbackTimeoutDisconnectsTheStalledPeer()
        {
            var events = new Net.EventBasedNetListener();
            var host = new Net.NetManager(events) { IPv6Enabled = false, UpdateTime = 1 };
            var guest = new Net.NetManager(new Net.EventBasedNetListener()) { IPv6Enabled = false, UpdateTime = 1 };
            RemotePlayer player = null;
            bool disconnected = false;
            events.ConnectionRequestEvent += request => request.AcceptIfKey("test");
            events.PeerConnectedEvent += peer =>
            {
                player = new RemotePlayer(peer, 1, "guest", PlayerType.CLIENT);
                player.PlayerStatusChangedEvent -= player.PlayerStatusChanged;
                player.Upload = new WorldUpload(1);
                player.SetStatus(PlayerStatus.DOWNLOADING_MAP);
                CachedMap(player);
                Assert.That(player.ExpireTransfer(player.Upload, Load), Does.Contain("ClientLevelLoaded"));
            };
            events.PeerDisconnectedEvent += (peer, _) =>
            {
                Assert.That(peer, Is.SameAs(player.NetPeer));
                player.HandleDisconnect();
                disconnected = true;
            };
            try
            {
                Assert.That(host.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                Assert.That(guest.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                guest.Connect(new IPEndPoint(IPAddress.Loopback, host.LocalPort), "test");
                var elapsed = Stopwatch.StartNew();
                while (!disconnected && elapsed.ElapsedMilliseconds < 5000)
                {
                    host.PollEvents();
                    guest.PollEvents();
                    Thread.Sleep(1);
                }
                Assert.That(disconnected, Is.True);
                Assert.That(player.Upload, Is.Null);
            }
            finally
            {
                guest.Stop();
                host.Stop();
            }
        }
    }
}
