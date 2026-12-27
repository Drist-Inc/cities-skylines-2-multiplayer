using CS2M.Injections;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ClientMapLoadingTests
    {
        [TestCase(0, .04, .04, .112f)]
        [TestCase(0, .10, .10, .13f)]
        [TestCase(0, .34, .34, .15f)]
        [TestCase(1, .34, .34, .15f)]
        [TestCase(24, .34, .34, .15f)]
        [TestCase(25, .34, .34, .12f)]
        [TestCase(48, .34, .34, .12f)]
        [TestCase(49, .34, .34, .11f)]
        [TestCase(-1, .34, .34, .11f)]
        [TestCase(0, .016, .34, .11f)]
        [TestCase(0, .34, .016, .11f)]
        [TestCase(0, .033, .033, .11f)]
        public void ExtendsOnlyConsecutiveSlowFramesWithABoundedMeshQueue(int remaining, double first,
            double second, float expected)
        {
            Assert.That(ClientLodRamp.Next(.1f, .11f, 1, remaining, first, second),
                Is.EqualTo(expected).Within(1e-6));
        }

        [TestCase(.4f, .01f, 1f)]
        [TestCase(.4f, .42f, 1f)]
        [TestCase(.4f, .4f, 1f)]
        [TestCase(.99f, 1f, 1f)]
        [TestCase(.5f, .51f, 0f)]
        [TestCase(.5f, .51f, float.NaN)]
        public void PreservesNativeResetsAndOtherMods(float previous, float current, float target)
        {
            Assert.That(ClientLodRamp.Next(previous, current, target, 0, .3, .3), Is.EqualTo(current));
        }

        [Test]
        public void StepIsRelativeToTheConfiguredDetailAndClamped()
        {
            Assert.That(ClientLodRamp.Next(.20f, .22f, 2, 0, .2, .2), Is.EqualTo(.30f).Within(1e-6));
            Assert.That(ClientLodRamp.Next(1.96f, 1.98f, 2, 0, .2, .2), Is.EqualTo(2f));
        }
    }
}
