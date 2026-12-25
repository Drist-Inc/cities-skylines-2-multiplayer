using CS2M.Commands.Data.Internal;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class RoadPreviewStreamTests
    {
        [Test]
        public void ChangingToUtilityRefreshesEvenIfTheCurveDidNotMove()
        {
            var stream = new RoadPreviewStream();
            Assert.That(stream.GetUpdate(1, 0).Utility, Is.False);
            Assert.That(stream.GetUpdate(1, .05, true).Utility, Is.True);
            Assert.That(stream.GetUpdate(1, .09, true), Is.Null);
            Assert.That(stream.GetUpdate(0, .13, true).Utility, Is.False);
        }

        [TestCase(30)]
        [TestCase(60)]
        [TestCase(144)]
        public void SamplesAtThirtyHertzWithoutCatchingUpAfterAStall(int fps)
        {
            var stream = new RoadPreviewStream();
            int samples = 0;
            for (int i = 0; i < fps * 5; i++)
                if (stream.TrySample((double)i / fps)) samples++;

            Assert.That(samples, Is.EqualTo(150));
            Assert.That(stream.TrySample(15), Is.True);
            Assert.That(stream.TrySample(15.001), Is.False);
        }

        [Test]
        public void RefreshesAnUnchangedPreviewBeforeExpiryAndClearsOnce()
        {
            var stream = new RoadPreviewStream();
            Assert.That(stream.GetUpdate(0, 0), Is.Null);
            stream.Coordinates[9] = 100;
            uint first = stream.GetUpdate(1, 0).Sequence;
            stream.Coordinates[9] += 0.001f;
            Assert.That(stream.GetUpdate(1, 0.1), Is.Null);
            var repeat = stream.GetUpdate(1, RoadPreviewStream.ExpirySeconds / 3);
            Assert.That(repeat.Sequence, Is.GreaterThan(first));
            Assert.That(repeat.Curves[9], Is.EqualTo(100f));
            Assert.That(stream.GetUpdate(0, 0.4).Curves, Is.Empty);
            Assert.That(stream.GetUpdate(0, 1.5), Is.Null);
        }

        [Test]
        public void UpdatesMovedAndRemovedSegmentsWithoutSendingOldCoordinates()
        {
            var stream = new RoadPreviewStream();
            stream.Coordinates[9] = 40;
            stream.Coordinates[21] = 80;
            Assert.That(stream.GetUpdate(2, 0).Curves, Has.Length.EqualTo(24));
            stream.Coordinates[21] = 81;
            Assert.That(stream.GetUpdate(2, 0.04).Curves[21], Is.EqualTo(81f));
            Assert.That(stream.GetUpdate(1, 0.08).Curves, Has.Length.EqualTo(12));
        }

        [Test]
        public void ResyncPreservesSequenceAndInvalidGeometryDoesNotProduceAPacket()
        {
            var stream = new RoadPreviewStream();
            Assert.That(stream.GetUpdate(PlayerRoadPreviewCommand.MaxSegments + 1, 0), Is.Null);
            stream.Coordinates[9] = float.PositiveInfinity;
            Assert.That(stream.GetUpdate(1, 0), Is.Null);
            stream.Coordinates[9] = 100f;
            uint first = stream.GetUpdate(1, 0.04).Sequence;
            stream.Reset();
            Assert.That(stream.GetUpdate(1, 0.08).Sequence, Is.GreaterThan(first));
        }
    }
}
