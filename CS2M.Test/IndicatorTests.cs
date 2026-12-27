using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class IndicatorTests
    {
        [Test]
        public void CursorUsesUiCoordinatesAndHidesOutsideTheViewport()
        {
            Assert.That(IndicatorMath.Project(.25f, .875f, 1, 2, false,
                out float x, out float y, out _, out bool outside), Is.True);
            Assert.That(x, Is.EqualTo(.25f));
            Assert.That(y, Is.EqualTo(.125f));
            Assert.That(outside, Is.False);
            Assert.That(IndicatorMath.Project(1.01f, .5f, 1, 2, false,
                out _, out _, out _, out _), Is.False);
        }

        [TestCase(1.5f, .5f, 1f, .93f, .5f, 0f)]
        [TestCase(-.5f, .5f, -1f, .93f, .5f, 0f)]
        [TestCase(.5f, .5f, -1f, .5f, .88f, 90f)]
        [TestCase(1.5f, 1.5f, 1f, .88f, .12f, -26.565f)]
        public void ArrowUsesTheInsetEdgeAndScreenAspect(float u, float v, float depth,
            float expectedX, float expectedY, float expectedAngle)
        {
            Assert.That(IndicatorMath.Project(u, v, depth, 2, true,
                out float x, out float y, out float angle, out bool outside), Is.True);
            Assert.That(outside, Is.True);
            Assert.That(x, Is.EqualTo(expectedX).Within(.0001));
            Assert.That(y, Is.EqualTo(expectedY).Within(.0001));
            Assert.That(angle, Is.EqualTo(expectedAngle).Within(.001));
        }

        [TestCase(float.NaN, 0f, 1f, 1f)]
        [TestCase(1f, float.PositiveInfinity, 1f, 1f)]
        [TestCase(1f, 0f, float.NegativeInfinity, 1f)]
        [TestCase(1f, 0f, 1f, 0f)]
        public void InvalidCoordinatesDoNotReachTheHud(float u, float v, float depth, float aspect)
        {
            Assert.That(IndicatorMath.Project(u, v, depth, aspect, true,
                out _, out _, out _, out _), Is.False);
        }

        [Test]
        public void LabelKeepsCompleteCharactersWithinTheLimit()
        {
            string start = new string('a', 22);
            Assert.That(IndicatorMath.Clean(start + "\U0001F331b"), Is.EqualTo(start + "\U0001F331"));
            Assert.That(IndicatorMath.Clean(start + "b\U0001F331"), Is.EqualTo(start + "b"));
            Assert.That(IndicatorMath.Clean("Иван\ntext"), Is.EqualTo("Иван"));
            Assert.That(IndicatorMath.Clean("Иван\u202etext"), Is.EqualTo("Иван"));
        }

        [Test]
        public void AppearanceClampsSizeAndFallsBackToThePlayerColor()
        {
            Assert.That(IndicatorMath.Size(10), Is.EqualTo(50));
            Assert.That(IndicatorMath.Size(138), Is.EqualTo(150));
            Assert.That(IndicatorMath.Size(210, 75, 150), Is.EqualTo(150));
            Assert.That(IndicatorMath.ColorIndex(0, 7), Is.EqualTo(2));
            Assert.That(IndicatorMath.ColorIndex(7, 7), Is.EqualTo(7));
        }
    }
}
