extern alias MsgPack;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.Internal;
using CS2M.Networking;
using CS2M.Util;
using Game;
using MsgPack::MessagePack;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ConnectionLifecycleTests
    {
        [TestCase(GameMode.Game, Purpose.LoadGame, true, true)]
        [TestCase(GameMode.Game, Purpose.LoadGame, false, false)]
        [TestCase(GameMode.Game, Purpose.NewGame, false, false)]
        [TestCase(GameMode.Game, Purpose.NewGame, true, false)]
        [TestCase(GameMode.MainMenu, Purpose.LoadGame, true, false)]
        [TestCase(GameMode.MainMenu, Purpose.LoadGame, false, false)]
        public void OnlyTheReceivedSnapshotPreservesTheSession(GameMode mode, Purpose purpose,
            bool loadingSave, bool keep) =>
            Assert.That(LocalPlayer.KeepSessionOnPreload(mode, purpose, loadingSave), Is.EqualTo(keep));

        [TestCase(GameMode.Game, true, false)]
        [TestCase(GameMode.Game, false, true)]
        [TestCase(GameMode.MainMenu, false, false)]
        public void HostWaitsForCityWarmup(GameMode mode, bool loading, bool ready) =>
            Assert.That(NetworkInterface.CanHostCity(mode, loading), Is.EqualTo(ready));

        [Test]
        public void ChatSurvivesMapReplacementWithoutOpeningTheServerToUnjoinedSenders()
        {
            var chat = new ChatMessageHandler();
            Assert.That(chat.AllowBeforeJoined, Is.False);
            Assert.That(NetworkManager.CanReceiveOnClient(PlayerStatus.CONNECTION_ESTABLISHED, chat), Is.False);
            Assert.That(NetworkManager.CanReceiveOnClient(PlayerStatus.DOWNLOADING_MAP, chat), Is.True);
            Assert.That(NetworkManager.CanReceiveOnClient(PlayerStatus.LOADING_MAP, chat), Is.True);
            Assert.That(NetworkManager.CanReceiveOnClient(PlayerStatus.INACTIVE, chat), Is.False);
        }

        [Test]
        public void ConcurrentJoinReceivesRosterChangesUntilItsOwnCityIsReady()
        {
            var network = new NetworkInterface();
            var first = network.CreateConnectedPlayer(null, "A");
            var second = network.CreateConnectedPlayer(null, "B");
            network.PlayerListConnected.Add(first);
            network.PlayerListConnected.Add(second);
            network.PlayerListJoined.Add(first);
            var join = new PlayerJoinedHandler();
            var leave = new PlayerLeftHandler();
            var tick = new SimulationTickHandler();
            Assert.That(NetworkManager.BroadcastTargets(network, join, false), Does.Contain(second));
            Assert.That(NetworkManager.BroadcastTargets(network, tick, false), Does.Not.Contain(second));
            network.PlayerListConnected.Remove(first);
            network.PlayerListJoined.Remove(first);
            Assert.That(NetworkManager.BroadcastTargets(network, leave, false), Does.Contain(second));
            foreach (var status in new[] { PlayerStatus.DOWNLOADING_MAP, PlayerStatus.LOADING_MAP })
            {
                Assert.That(NetworkManager.CanReceiveOnClient(status, join), Is.True);
                Assert.That(NetworkManager.CanReceiveOnClient(status, leave), Is.True);
                Assert.That(NetworkManager.CanReceiveOnClient(status, new WorldTransferHandler()), Is.True);
                Assert.That(NetworkManager.CanReceiveOnClient(status, tick), Is.False);
            }
            network.PlayerListJoined.Add(second);
            Assert.That(NetworkManager.BroadcastTargets(network, tick, false), Does.Contain(second));
            Assert.That(NetworkManager.CanReceiveOnClient(PlayerStatus.PLAYING, tick), Is.True);
        }

        [Test]
        public void ClientExpiresMissingHandshakeAndManifestEvenIfTheTransportStaysConnected()
        {
            var deadline = new ClientJoinDeadline();
            deadline.Status(PlayerStatus.CONNECTION_ESTABLISHED, 100);
            long now = 100 + NetworkManager.HandshakeTimeoutMs;
            Assert.That(deadline.Expired(now - 1), Is.False);
            Assert.That(deadline.Expired(now), Is.True);
            deadline.Status(PlayerStatus.DOWNLOADING_MAP, now);
            now += WorldTransferDeadline.PreparationMs;
            Assert.That(deadline.Expired(now - 1), Is.False);
            Assert.That(deadline.Expired(now), Is.True);
            deadline.Status(PlayerStatus.INACTIVE, now);
            Assert.That(deadline.Expired(long.MaxValue), Is.False);
        }

        [Test]
        public void ClientExtendsDownloadOnlyForRealProgressAndStopsTheClockOnLoad()
        {
            const int idle = WorldTransferDeadline.DownloadIdleMs;
            var deadline = new ClientJoinDeadline();
            deadline.Status(PlayerStatus.DOWNLOADING_MAP, 0);
            long now = WorldTransferDeadline.PreparationMs - 1;
            deadline.Manifest(now);
            for (int i = 1; i <= 8; i++)
            {
                now += idle - 1;
                Assert.That(deadline.Expired(now), Is.False);
                deadline.Received(i < 4 ? 0 : i * 1000, i * 100, now);
            }
            deadline.Received(8000, 800, now + idle - 1);
            Assert.That(deadline.Expired(now + idle), Is.True);
            deadline.Status(PlayerStatus.LOADING_MAP, now);
            Assert.That(deadline.Expired(long.MaxValue), Is.False);
        }

        [Test]
        public void BothHandshakeDirectionsPreserveEmptyInventoriesAndIndependentDlcIds()
        {
            var model = CoreTests.HandshakeModel();
            var ids = new List<int> { 0, 31, 32, 63, 64, int.MaxValue };
            foreach (var message in new PreconditionsDataCommand[]
            {
                new PreconditionsCheckCommand { LoadedMods = new() },
                new PreconditionsErrorCommand { Errors = PreconditionsUtil.Errors.DLCS_MISMATCH }
            })
            {
                message.Mods = new();
                message.DlcIds = ids;
                var data = MessagePackSerializer.Serialize<CommandBase>(message, model);
                var decoded = (PreconditionsDataCommand)MessagePackSerializer.Deserialize<CommandBase>(data, model);
                Assert.That(decoded.DlcIds, Is.EqualTo(ids));
                Assert.That(decoded.Mods, Is.Empty);
                if (decoded is not PreconditionsCheckCommand check) continue;
                var result = new PreconditionsUtil.Result();
                PreconditionsUtil.CheckMods(result, new(), new(), check);
                Assert.That(result.Errors, Is.EqualTo(PreconditionsUtil.Errors.NONE));
            }
        }
    }
}
