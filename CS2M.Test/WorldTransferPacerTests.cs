using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class WorldTransferPacerTests
    {
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(180)]
        public void StableRouteAddsOneLanePerSampleAndRespectsMaximum(int rtt)
        {
            var pacer = new WorldTransferPacer();
            const long existingLosses = 2000;
            Assert.That(pacer.SelectLane(0, rtt, existingLosses, _ => 0), Is.Zero);
            Assert.That(pacer.SelectLane(399, rtt, existingLosses, _ => 0), Is.Zero);
            Assert.That(pacer.LaneCount, Is.EqualTo(1));

            for (int sample = 1; sample <= WorldTransferPacer.MaxLanes; sample++)
            {
                int lane = pacer.SelectLane(sample * 600, rtt, existingLosses, _ => 0);
                Assert.That(pacer.LaneCount, Is.EqualTo(System.Math.Min(sample + 1, WorldTransferPacer.MaxLanes)));
                Assert.That(lane, Is.InRange(0, pacer.LaneCount - 1));
            }
        }

        [Test]
        public void UsesShortestQueueAndRotatesOnTiesWithoutWaitingForATimer()
        {
            var pacer = new WorldTransferPacer();
            pacer.SelectLane(0, 40, 0, _ => 0);
            Assert.That(pacer.SelectLane(600, 40, 0, lane => lane == 0 ? 20 : 2), Is.EqualTo(1));
            Assert.That(pacer.SelectLane(600, 40, 0, _ => 0), Is.Zero);
            Assert.That(pacer.SelectLane(600, 40, 0, _ => 0), Is.EqualTo(1));
            Assert.That(pacer.SelectLane(600, 40, 0, _ => 36), Is.EqualTo(-1));
            Assert.That(pacer.SelectLane(600, 40, 0, lane => lane == 0 ? 35 : 40), Is.Zero);
        }

        [TestCase(130, 0)]
        [TestCase(60, 10)]
        public void CongestionHalvesParallelismOncePerSampleAndRecovers(int rtt, long losses)
        {
            var pacer = new WorldTransferPacer();
            for (int i = 0; i < 4; i++)
            {
                pacer.SelectLane(i * 600, 60, 0, _ => 0);
            }

            Assert.That(pacer.LaneCount, Is.EqualTo(4));
            for (int i = 0; i < 20; i++)
            {
                int lane = pacer.SelectLane(2400 + i, rtt, losses, _ => 0);
                Assert.That(lane, Is.InRange(0, 1));
                Assert.That(pacer.LaneCount, Is.EqualTo(2));
            }

            pacer.SelectLane(3000, 60, losses, _ => 0);
            Assert.That(pacer.LaneCount, Is.EqualTo(3));
        }

        [Test]
        public void SteadyPartialAcksDoNotPermanentlyPreventGrowth()
        {
            var pacer = new WorldTransferPacer();
            pacer.SelectLane(0, 10, 0, _ => 0);
            pacer.SelectLane(600, 12, 8, _ => 0);
            Assert.That(pacer.LaneCount, Is.EqualTo(1));
            pacer.SelectLane(1200, 13, 16, _ => 0);
            Assert.That(pacer.LaneCount, Is.EqualTo(2));
        }

        [Test]
        public void RepeatedQueueChecksWithoutSendsDoNotOpenMoreLanes()
        {
            var pacer = new WorldTransferPacer();
            for (int i = 0; i < 2000; i++)
            {
                Assert.That(pacer.SelectLane(i, 50, 0, _ => 64), Is.EqualTo(-1));
            }

            Assert.That(pacer.LaneCount, Is.EqualTo(1));
        }
    }
}
