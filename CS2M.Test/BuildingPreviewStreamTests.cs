using System;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class BuildingPreviewStreamTests
    {
        [TestCase(30)]
        [TestCase(60)]
        [TestCase(144)]
        public void SamplesAtThirtyHertzWithoutBurstingAfterAStall(int fps)
        {
            var stream = new BuildingPreviewStream();
            int samples = 0;
            for (int i = 0; i < fps * 5; i++)
                if (stream.TrySample((double)i / fps)) samples++;
            Assert.That(samples, Is.EqualTo(150));
            Assert.That(stream.TrySample(12), Is.True);
            Assert.That(stream.TrySample(12.001), Is.False);
        }

        [Test]
        public void SendsLotInMetresAndRotatesAroundItsCenter()
        {
            var stream = new BuildingPreviewStream();
            var initial = stream.GetUpdate(0, -20, 7, 9, 0, 1, 3, 5);
            Assert.That(initial.Values, Is.EqualTo(new[] { -20f, 7f, 9f, 0f, 24f, 40f }));
            uint first = initial.Sequence;
            var rotated = stream.GetUpdate(0.04, -20, 7, 9, 0.9f, 0, 3, 5);
            Assert.That(rotated.Sequence, Is.GreaterThan(first));
            Assert.That(rotated.Values, Is.EqualTo(new[] { -20f, 7f, 9f, (float)(Math.PI / 2), 24f, 40f }));
            var resized = stream.GetUpdate(0.08, -20, 7, 9, 1, 0, 3, 4);
            Assert.That(resized.Values[5], Is.EqualTo(32f));
        }

        [Test]
        public void SuppressesJitterButRefreshesBeforeExpiryAndClearsOnce()
        {
            var stream = new BuildingPreviewStream();
            Assert.That(stream.Clear(), Is.Null);
            uint first = stream.GetUpdate(0, 0, 0, 0, 0, 1, 1, 1).Sequence;
            Assert.That(stream.GetUpdate(0.05, 0.001f, 0, 0, 0.0001f, 1, 1, 1), Is.Null);
            var moved = stream.GetUpdate(0.1, 0.03f, 0, 0, 0, 1, 1, 1);
            Assert.That(moved.Sequence, Is.GreaterThan(first));
            uint sequence = moved.Sequence;
            double refresh = 0.1 + BuildingPreviewStream.ExpirySeconds / 3;
            Assert.That(stream.GetUpdate(refresh, 0.03f, 0, 0, 0, 1, 1, 1).Sequence, Is.GreaterThan(sequence));
            Assert.That(stream.Clear().Values, Is.Empty);
            Assert.That(stream.Clear(), Is.Null);
        }

        [Test]
        public void InvalidPlacementClearsAPreviousLotAndReloadPreservesSequence()
        {
            var stream = new BuildingPreviewStream();
            Assert.That(stream.GetUpdate(0, 0, 0, 0, 0, 1, 0, 5), Is.Null);
            Assert.That(stream.GetUpdate(0, 0, 0, 0, 0, 1, 513, 5), Is.Null);
            Assert.That(stream.GetUpdate(0, 0, 0, 0, 0, 0, 2, 5), Is.Null);
            Assert.That(stream.GetUpdate(0, 0, 0, 0, float.NaN, 1, 2, 5), Is.Null);
            stream.GetUpdate(0, 0, 0, 0, -1, 0, 2, 5);
            var cancel = stream.GetUpdate(0.04, float.PositiveInfinity, 0, 0, -1, 0, 2, 5);
            Assert.That(cancel.Values, Is.Empty);
            uint last = cancel.Sequence;
            stream.Reset();
            Assert.That(stream.GetUpdate(0, 0, 0, 0, -1, 0, 2, 5).Sequence, Is.GreaterThan(last));
        }
    }
}
