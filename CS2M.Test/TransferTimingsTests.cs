using CS2M.API.Networking;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class TransferTimingsTests
    {
        [Test]
        public void JoinReportsIndependentStagesAndWaitsForAuthoritativeSimulationState()
        {
            var time = new TransferTimings();
            time.Status(PlayerStatus.DIRECT_CONNECT, 1000);
            time.Status(PlayerStatus.DOWNLOADING_MAP, 1200);
            time.BeginCache(1800);
            time.EndCache(2048, 2050);
            time.Received(3072, 90);
            time.Received(4096, 340); // cumulative payload, including UDP after partial TCP transfer
            time.Status(PlayerStatus.LOADING_MAP, 3300);
            time.Status(PlayerStatus.PLAYING, 7650);
            time.Playing(7777, false, true);
            Assert.That(time.Phase, Is.EqualTo(TransferPhase.Simulation));
            Assert.That(time.Elapsed(TransferPhase.Simulation, 7777), Is.EqualTo(127));
            time.Playing(8000, false, false);
            time.Playing(10999, false, false);
            Assert.That(time.Phase, Is.EqualTo(TransferPhase.Summary));
            Assert.That(time.Elapsed(TransferPhase.Host, 10999), Is.EqualTo(800));
            Assert.That(time.Elapsed(TransferPhase.Cache, 10999), Is.EqualTo(250));
            Assert.That(time.Elapsed(TransferPhase.Network, 10999), Is.EqualTo(1250));
            Assert.That(time.Elapsed(TransferPhase.Map, 10999), Is.EqualTo(4350));
            Assert.That(time.Elapsed(TransferPhase.Simulation, 10999), Is.EqualTo(350));
            Assert.That(time.CachedBytes, Is.EqualTo(2048));
            Assert.That(time.PayloadBytes, Is.EqualTo(340));
            time.Playing(11000, false, false);
            Assert.That(time.Phase, Is.EqualTo(TransferPhase.Idle));
        }

        [Test]
        public void FullResyncCountsOnlyTheFullRequestAndCanReuseTheEntireSnapshot()
        {
            var time = new TransferTimings();
            time.Status(PlayerStatus.PLAYING, 0);
            time.Playing(1200, false, false);
            Assert.That(time.Phase, Is.EqualTo(TransferPhase.Idle));
            time.Playing(3000, true, false);
            time.Playing(3500, true, false);
            time.Status(PlayerStatus.DOWNLOADING_MAP, 4000);
            time.BeginCache(4000);
            time.EndCache(8192, 4500);
            time.Status(PlayerStatus.LOADING_MAP, 4500);
            Assert.That(time.Elapsed(TransferPhase.Host, 5500), Is.EqualTo(1000));
            Assert.That(time.Elapsed(TransferPhase.Cache, 5500), Is.EqualTo(500));
            Assert.That(time.Elapsed(TransferPhase.Network, 5500), Is.Zero);
            Assert.That(time.Elapsed(TransferPhase.Map, 5500), Is.EqualTo(1000));
            Assert.That(time.CachedBytes, Is.EqualTo(8192));
            Assert.That(time.PayloadBytes, Is.Zero);
        }

        [TestCase(PlayerStatus.GET_SERVER_INFO)]
        [TestCase(PlayerStatus.INACTIVE)]
        public void DisconnectRetryAndResyncTimeoutClearOldNumbers(PlayerStatus disconnected)
        {
            var time = new TransferTimings();
            time.Status(PlayerStatus.DOWNLOADING_MAP, 0);
            time.BeginCache(10);
            time.EndCache(256, 200);
            time.Received(512, 42);
            time.Status(disconnected, 300);
            Assert.That(time.Phase, Is.EqualTo(TransferPhase.Idle));
            time.Playing(500, true, false);
            time.Playing(700, false, false);
            Assert.That(time.Phase, Is.EqualTo(TransferPhase.Idle));
            time.Status(PlayerStatus.DIRECT_CONNECT, 900);
            Assert.That(time.Elapsed(TransferPhase.Host, 925), Is.EqualTo(25));
            Assert.That(time.Elapsed(TransferPhase.Cache, 925), Is.Zero);
            Assert.That(time.CachedBytes, Is.Zero);
            Assert.That(time.PayloadBytes, Is.Zero);
        }

        [Test]
        public void SpeedExcludesReusedBlocksAndEtaFollowsVerifiedBytesEvenWithDeltas()
        {
            var time = new TransferTimings();
            time.Status(PlayerStatus.DOWNLOADING_MAP, 0);
            time.BeginCache(20);
            time.EndCache(8192, 250);
            time.Received(10240, 128);
            time.Sample(749);
            Assert.That(time.PayloadRate, Is.Zero);
            time.Sample(750);
            Assert.That(time.PayloadRate, Is.EqualTo(256));
            Assert.That(time.VerifiedRate, Is.EqualTo(4096));
            time.Sample(1250);
            Assert.That(time.PayloadRate, Is.Zero);
            Assert.That(time.VerifiedRate, Is.Zero);
        }
    }
}
