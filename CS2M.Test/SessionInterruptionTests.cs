extern alias ModAssembly;
using System.Collections.Generic;
using System.IO;
using System.Net;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using NUnit.Framework;
using Errors = CS2M.Util.PreconditionsUtil.Errors;
using Net = ModAssembly::LiteNetLib;

namespace CS2M.Test
{
    public class SessionInterruptionTests
    {
        [TestCase(PlayerStatus.PLAYING)]
        [TestCase(PlayerStatus.DOWNLOADING_MAP)]
        [TestCase(PlayerStatus.LOADING_MAP)]
        public void TimeoutRetriesOnceOnlyAfterTheOldReaderReleasesTheStream(PlayerStatus status)
        {
            var retry = new ReconnectSchedule();
            for (int cycle = 0; cycle < 1000; cycle++)
            {
                long now = cycle * 30000L;
                Assert.That(retry.Schedule(Net.DisconnectReason.Timeout, now, status), Is.True);
                Assert.That(retry.TakeDue(now + 1999), Is.False);
                Assert.That(retry.TakeDue(now + 2000, loadingMap: true), Is.False);
                Assert.That(retry.TakeDue(now + 15000, loadingMap: true), Is.False);
                Assert.That(retry.TakeDue(now + 15000), Is.True);
                Assert.That(retry.TakeDue(now + 15001), Is.False);
                Assert.That(retry.Attempt, Is.EqualTo(1));
                retry.Reset();
            }
        }

        [Test]
        public void BusyNameCanOnlyUseTheRemainingReconnectAttempts()
        {
            const Errors busy = Errors.USERNAME_NOT_AVAILABLE;
            var retry = new ReconnectSchedule();
            Assert.That(retry.RetryBusyName(busy, 0), Is.False);
            Assert.That(retry.Schedule(Net.DisconnectReason.Timeout, 0, PlayerStatus.PLAYING), Is.True);
            Assert.That(retry.TakeDue(2000), Is.True);
            long now = 2000;
            foreach (int delay in new[] { 5000, 10000, 20000 })
            {
                Assert.That(retry.RetryBusyName(Errors.PASSWORD_INCORRECT, now), Is.False);
                Assert.That(retry.RetryBusyName(busy | Errors.MODS_MISMATCH, now), Is.False);
                Assert.That(retry.RetryBusyName(busy, now), Is.True);
                Assert.That(retry.RetryBusyName(busy, now), Is.False);
                now += delay;
                Assert.That(retry.TakeDue(now - 1), Is.False);
                Assert.That(retry.TakeDue(now), Is.True);
            }
            Assert.That(retry.RetryBusyName(busy, now), Is.False);
            Assert.That(retry.Attempt, Is.EqualTo(4));
            retry.Reset();
            Assert.That(retry.RetryBusyName(busy, now), Is.False);
        }

        [Test]
        public void LeavingDuringTheOldLoadDisarmsEveryRetryIncludingTheLastOne()
        {
            var retry = new ReconnectSchedule();
            for (int stopAfter = 1; stopAfter <= 4; stopAfter++)
            {
                for (int attempt = 1; attempt <= stopAfter; attempt++)
                {
                    Assert.That(retry.Schedule(Net.DisconnectReason.Timeout, 0, PlayerStatus.LOADING_MAP), Is.True);
                    Assert.That(retry.TakeDue(30000, loadingMap: true), Is.False);
                    if (attempt != stopAfter) Assert.That(retry.TakeDue(30000), Is.True);
                }

                retry.Reset();
                Assert.That(retry.TakeDue(long.MaxValue), Is.False);
                Assert.That(retry.Attempt, Is.Zero);
                Assert.That(retry.Schedule(Net.DisconnectReason.ConnectionFailed, 0, PlayerStatus.DIRECT_CONNECT), Is.False);
                Assert.That(retry.Schedule(Net.DisconnectReason.RemoteConnectionClose, 0, PlayerStatus.LOADING_MAP), Is.False);
            }
        }

        private static WorldUpload Ready(int id, System.Func<Stream> open = null)
        {
            var upload = new WorldUpload(id, open);
            upload.MarkSnapshotWritten(id);
            upload.Prepare(new[] { new byte[1] }, 1, enablePatches: false);
            upload.AcceptHave(new WorldTransferCommand
            {
                Kind = WorldTransferKind.Have, TransferId = id, Payload = new byte[] { 1 }
            });
            return upload;
        }

        [Test]
        public void ReplacingTheHostDetachesEachUploadBeforeCancellationAndRejectsLateAcks()
        {
            var network = new NetworkInterface();
            for (int cycle = 1; cycle <= 128; cycle++)
            {
                var previous = network.CreateConnectedPlayer(null, "client");
                var upload = Ready(cycle);
                previous.Upload = upload;
                network.PlayerListConnected.Add(previous);
                network.PlayerListJoined.Add(previous);
                upload.QueueEdit(new byte[] { 1 });
                bool detached = false;
                using var callback = upload.Stopped.Register(() => detached = previous.Upload == null);
                network.ResetPlayerLists();
                Assert.That(detached, Is.True);
                Assert.That(previous.Upload, Is.Null);
                Assert.That(network.IsTransferringWorld, Is.False);
                Assert.That(upload.Finish(cycle, _ => Assert.Fail("Cancelled edit leaked"), out _), Is.False);

                var replacement = network.CreateConnectedPlayer(null, "client");
                Assert.That(replacement.PlayerId, Is.EqualTo(previous.PlayerId));
                replacement.Upload = Ready(cycle + 1);
                network.PlayerListConnected.Add(replacement);
                network.HandlePlayerDisconnected(previous, "late disconnect");
                Assert.That(network.GetPlayerById(previous.PlayerId), Is.SameAs(replacement));
                Assert.That(replacement.FinishWorldTransfer(cycle, out _), Is.False);
                Assert.That(replacement.Upload.Stopped.IsCancellationRequested, Is.False);
                network.ResetPlayerLists();
            }
        }

        [Test]
        public void SpillAfter16MiBDrainsMixedEditsInOrderAndRemovesTheFile()
        {
            FileStream file = null;
            var upload = Ready(1, () => file = WorldEditQueue.Open());
            var packet = new byte[64 * 1024];
            for (int i = 0; i < 256; i++) Assert.That(upload.QueueEdit(packet), Is.True);
            Assert.That(file, Is.Null);
            Assert.That(upload.QueueEdit(new byte[] { 1 }), Is.True);
            Assert.That(upload.QueueEdit(new byte[] { 2, 3 }), Is.True);
            Assert.That(file.CanRead, Is.True);
            string path = file.Name;
            var delivered = new List<byte[]>();
            Assert.That(upload.Finish(1, delivered.Add, out _, () => false), Is.False);
            Assert.That(upload.AwaitingAck, Is.False);
            Assert.That(delivered, Is.Empty);
            for (int batch = 1; batch <= 64; batch++)
            {
                Assert.That(upload.Finish(1, delivered.Add, out int sent, () => true), Is.False);
                Assert.That(sent, Is.EqualTo(batch * 4));
                Assert.That(upload.AwaitingAck, Is.True);
                if (batch == 1) upload.QueueEdit(new byte[] { 4 });
                upload.Acknowledge(2, sent);
                upload.Acknowledge(1, sent - 1);
                Assert.That(upload.Finish(1, delivered.Add, out _), Is.False);
                upload.Acknowledge(1, sent);
            }
            int budget = 1;
            Assert.That(upload.Finish(1, delivered.Add, out int progress, () => budget-- > 0), Is.False);
            Assert.That(progress, Is.EqualTo(257));
            upload.QueueEdit(new byte[] { 5, 6 });
            upload.Acknowledge(1, progress);
            Assert.That(upload.Finish(1, delivered.Add, out int total, () => true), Is.True);
            Assert.That(total, Is.EqualTo(260));
            for (int i = 0; i < 256; i++) Assert.That(delivered[i], Is.SameAs(packet));
            Assert.That(delivered.GetRange(256, 4), Is.EqualTo(new[]
            {
                new byte[] { 1 }, new byte[] { 2, 3 }, new byte[] { 4 }, new byte[] { 5, 6 }
            }));
            Assert.That(upload.Stopped.IsCancellationRequested, Is.True);
            Assert.That(file.CanRead, Is.False);
            Assert.That(File.Exists(path), Is.False);
        }

        [Test]
        public void CancellingAnUploadDeletesItsSpillAndNeverAdmitsALateAck()
        {
            FileStream file = null;
            var upload = Ready(7, () => file = WorldEditQueue.Open());
            var small = new byte[] { 18 };
            for (int i = 0; i < 8194; i++) upload.QueueEdit(small);
            string path = file.Name;
            Assert.That(upload.Finish(7, _ => { }, out int sent, () => true), Is.False);
            Assert.That(sent, Is.EqualTo(WorldUpload.BatchPackets));
            upload.Cancel();
            upload.Acknowledge(7, sent);
            Assert.That(upload.Finish(7, _ => Assert.Fail(), out _), Is.False);
            Assert.That(file.CanRead, Is.False);
            Assert.That(File.Exists(path), Is.False);
        }

        [TestCase("open")]
        [TestCase("truncated")]
        [TestCase("full")]
        public void FailedSpillRequiresANewSnapshotOnlyAfterTheMatchingLevelLoaded(string fault)
        {
            var buffer = new MemoryStream();
            var upload = Ready(7, () => fault switch
            {
                "open" => throw new IOException(),
                "full" => Stream.Null,
                _ => buffer
            });
            var packet = new byte[65536];
            for (int i = 0; i < 257; i++) upload.QueueEdit(packet);
            if (fault == "truncated") buffer.SetLength(7);
            if (fault == "full")
                for (int i = 0; i < 2048; i++) upload.QueueEdit(packet);
            Assert.That(upload.Finish(6, _ => Assert.Fail(), out _), Is.False);
            Assert.That(upload.Draining, Is.False);
            Assert.That(upload.Stopped.IsCancellationRequested, Is.False);
            Assert.That(upload.Finish(7, _ => { }, out int sent), Is.False);
            Assert.That(sent, Is.EqualTo(fault == "truncated" ? 256 : 0));
            Assert.That(upload.RefreshReason, Is.Not.Null);
            Assert.That(upload.Draining, Is.True);
            Assert.That(upload.QueueEdit(packet), Is.False);
            if (fault == "truncated") Assert.That(buffer.CanRead, Is.False);
            upload.Cancel();
        }

        [Test]
        public void CancelDuringBacklogFlushNeverReportsSuccessOrReplaysTheTail()
        {
            for (int cut = 0; cut < 128; cut++)
            {
                var upload = Ready(cut + 1);
                for (byte i = 0; i < 128; i++) upload.QueueEdit(new[] { i });
                var delivered = new List<byte>();
                bool complete = upload.Finish(upload.Id, packet =>
                {
                    delivered.Add(packet[0]);
                    if (packet[0] == cut) upload.Cancel();
                }, out int sent);
                Assert.That(complete, Is.False);
                Assert.That(sent, Is.EqualTo(cut + 1));
                Assert.That(delivered, Is.Ordered.And.Unique);
                Assert.That(upload.Finish(upload.Id, _ => Assert.Fail("Duplicate edit"), out _), Is.False);
            }
        }

        [Test]
        public void UnexpectedHandshakeCannotEraseTheCurrentJournalOrReplaceTheRoster()
        {
            var network = new NetworkInterface();
            var local = network.LocalPlayer;
            local.PlayerTypeChangedEvent -= local.PlayerTypeChanged;
            local.UpdatePlayerType(PlayerType.SERVER);
            var player = network.CreateConnectedPlayer(null, "existing");
            network.PlayerListConnected.Add(player);
            network.PlayerListJoined.Add(player);
            network.Journal.Append(new ToolActionCommand { SenderId = 0, ActionSeq = 1 }, _ => new byte[] { 1 });
            network.HandlePreconditionsSuccess(new PreconditionsSuccessCommand { AssignedPlayerId = 49 });
            local.PreconditionsError(new PreconditionsErrorCommand());
            network.HandleRemotePlayerLeft(player.PlayerId);
            Assert.That(network.Journal.Revision, Is.EqualTo(1));
            Assert.That(network.GetPlayerById(player.PlayerId), Is.SameAs(player));
            Assert.That(network.PlayerListJoined, Has.Count.EqualTo(2));
            Assert.That(local.PlayerId, Is.Zero);
        }

        [Test]
        public void TwoLoopbackConnectionsWithTheSamePeerIdAreNotInterchangeable()
        {
            static Net.NetManager Manager() => new(new Net.EventBasedNetListener()) { IPv6Enabled = false };
            var host = Manager();
            var oldSession = Manager();
            var newSession = Manager();
            try
            {
                foreach (var manager in new[] { host, oldSession, newSession })
                    Assert.That(manager.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), Is.True);
                var endpoint = new IPEndPoint(IPAddress.Loopback, host.LocalPort);
                var oldPeer = oldSession.Connect(endpoint, "test");
                var newPeer = newSession.Connect(endpoint, "test");
                Assert.That(oldPeer.Id, Is.EqualTo(newPeer.Id));
                var network = new NetworkInterface();
                var player = network.CreateConnectedPlayer(newPeer, "new");
                network.PlayerListConnected.Add(player);
                network.PlayerListJoined.Add(player);
                Assert.That(network.GetPlayerByPeer(oldPeer), Is.Null);
                Assert.That(network.IsPeerJoined(oldPeer), Is.False);
                Assert.That(network.GetPlayerByPeer(newPeer), Is.SameAs(player));
                Assert.That(network.IsPeerJoined(newPeer), Is.True);
            }
            finally
            {
                oldSession.Stop();
                newSession.Stop();
                host.Stop();
            }
        }
    }
}
