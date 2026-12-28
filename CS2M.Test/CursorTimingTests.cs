using System;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class CursorTimingTests
    {
        [TestCase(0, 0, 1920, 1080, false)]
        [TestCase(1918, 320, 1920, 1080, false)]
        [TestCase(1920, 2158, 3840, 2160, false)]
        [TestCase(128, 128, 1920, 1080, true)]
        [TestCase(960, 540, 1920, 1080, true)]
        public void EdgeScrollingResumesOnlyInsideTheWindow(int x, int y, int width, int height, bool inside)
        {
            Assert.That(PlayerCursorSystem.InsideMap(x, y, width, height), Is.EqualTo(inside));
        }

        [TestCase(30)]
        [TestCase(45)]
        [TestCase(60)]
        [TestCase(75)]
        [TestCase(144)]
        [TestCase(240)]
        public void SmallMovementsTrackRenderRateUpToSixtyHertz(int fps)
        {
            var timing = new CursorTiming();
            const int seconds = 5;
            int sent = 0;
            for (int frame = 0; frame < fps * seconds; frame++)
            {
                // Include uneven frame durations so a 60 Hz render loop does not drop to 30 Hz.
                double now = (double)frame / fps + (frame % 2 == 0 ? 0.001 : 0);
                if (timing.TrySample(now) && timing.ShouldSend(now, 0.03f * 0.03f, false)) sent++;
            }

            Assert.That(sent, Is.InRange(Math.Min(fps, 45) * seconds - 1, Math.Min(fps, 60) * seconds));
        }

        [Test]
        public void StationaryCursorSendsHeartbeatAndLabelChanges()
        {
            var timing = new CursorTiming();
            Assert.That(timing.ShouldSend(0, 0, false), Is.True);
            Assert.That(timing.ShouldSend(0.5, 0.001f * 0.001f, false), Is.False);
            Assert.That(timing.ShouldSend(1, 0, false), Is.True);
            Assert.That(timing.ShouldSend(1.1, 0, true), Is.True);
            Assert.That(timing.ShouldSend(2, 0, false), Is.False);
            Assert.That(timing.ShouldSend(2.2, 0, false), Is.True);
        }

        [Test]
        public void StallDoesNotQueueOldSamplesAndNewSessionSendsImmediately()
        {
            var timing = new CursorTiming();
            Assert.That(timing.TrySample(0), Is.True);
            Assert.That(timing.TrySample(10), Is.True);
            Assert.That(timing.ShouldSend(10, 0, false), Is.True);
            Assert.That(timing.TrySample(10.001), Is.False);
            timing.Reset();
            Assert.That(timing.TrySample(10.001), Is.True);
            Assert.That(timing.ShouldSend(10.001, 0, false), Is.True);
        }

        [Test]
        public void SmoothingIsFrameIndependentAndNeverOvershoots()
        {
            float step = CursorTiming.Blend(1.0 / 60);
            float twice = step + (1f - step) * step;
            Assert.That(step, Is.InRange(0.6f, 1f));
            Assert.That(twice, Is.EqualTo(CursorTiming.Blend(1.0 / 30)).Within(0.00001f));
            Assert.That(CursorTiming.Blend(0), Is.Zero);
            Assert.That(CursorTiming.Blend(10), Is.EqualTo(1f));
        }

        [Test]
        public void DiscontinuousPositionsSnapToLatestPacket()
        {
            Assert.That(CursorTiming.ShouldSnap(0.02, 4), Is.False);
            Assert.That(CursorTiming.ShouldSnap(0.02, 100 * 100), Is.True);
            Assert.That(CursorTiming.ShouldSnap(0.5, 4), Is.True);
        }
    }
}
