using System;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class ChildSurfaceTests
    {
        private const string Pole = "StaticObjectPrefab:TrainPowerPole01";
        private const string Bush = "StaticObjectPrefab:GreenBushWildAdult01";

        private static SectorRecord Child(float x, float y, float z, ulong id = 368, ulong owner = 201630,
            string prefab = Pole)
        {
            var row = new SectorRecord
            {
                Id = id, Links = new[] { owner }, X = x, Y = y, Z = z, Detail = "local",
                Rotation = new[] { 0f, 0f, 0f, 1f },
                Key = ToolBindingMatcher.PositionKey("0|t0,10|" + prefab,
                    (int)Math.Round(x * 100f), (int)Math.Round(y * 100f), (int)Math.Round(z * 100f))
            };
            row.Fingerprint = SectorPrecision.Fingerprint(row, prefab);
            return row;
        }

        [Test]
        public void BushCanFollowTheSurfaceVerticallyAtTheSameFootprint()
        {
            var local = Child(-126.956497f, 525.007996f, -3694.03589f, 1193, 1780, Bush);
            var host = Child(-126.956497f, 525.132996f, -3694.03589f, 1193, 1780, Bush);
            Assert.That(ChildPose.CanRestoreSurface(local, host, Bush, false), Is.True);
        }

        [Test]
        public void OnlyNetworkChildrenCanFollowTheObservedTwentyCentimeterShift()
        {
            var local = Child(-451.072693f, 572.836243f, 745.34613f);
            var host = Child(-451.003418f, 572.836243f, 745.534729f);
            host.Detail = "host";
            Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, true), Is.True);
            Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, false), Is.False);
        }

        [Test]
        public void SmallYawChangeRequiresTheCorrespondingForwardKey()
        {
            var local = Child(0, 0, 0);
            var host = Child(.2f, 0, 0);
            host.Rotation = new[] { 0f, .1f, 0f, (float)Math.Sqrt(.99) };
            Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, true), Is.False);
            host.Key = ToolBindingMatcher.PositionKey("0|t2,10|" + Pole, 20, 0, 0);
            Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, true), Is.True);
        }

        [TestCase(0f, 0f, 0f, true, false)]
        [TestCase(0f, .5f, 0f, false, true)]
        [TestCase(0f, .6201477f, 0f, false, true)]
        [TestCase(0f, -.6616211f, 0f, false, true)]
        [TestCase(.001f, -.6616211f, 0f, false, false)]
        [TestCase(0f, 1.001f, 0f, false, false)]
        [TestCase(0f, -.501f, 0f, true, false)]
        [TestCase(.25f, 0f, 0f, true, true)]
        [TestCase(0f, 0f, -.251f, true, false)]
        [TestCase(.2f, 0f, .2f, true, false)]
        [TestCase(.2f, .46f, 0f, true, false)]
        [TestCase(.001f, .125f, 0f, false, false)]
        public void BothHorizontalAndTotalDistanceMustBeInBounds(float x, float y, float z, bool network, bool allowed)
        {
            Assert.That(ChildPose.CanRestoreSurface(Child(0, 0, 0), Child(x, y, z), Pole, network), Is.EqualTo(allowed));
        }

        [TestCase(-1f, true)]
        [TestCase(.98f, true)]
        [TestCase(-.98f, true)]
        [TestCase(.979f, false)]
        [TestCase(-.979f, false)]
        public void RollIsCheckedEvenWhenTheForwardKeyDoesNotChange(float dot, bool allowed)
        {
            var host = Child(0, .125f, 0);
            host.Rotation = new[] { 0f, 0f, (float)Math.Sqrt(1 - dot * dot), dot };
            Assert.That(ChildPose.CanRestoreSurface(Child(0, 0, 0), host, Pole, true), Is.EqualTo(allowed));
        }

        [Test]
        public void EitherMalformedRotationBlocksRestoration()
        {
            var local = Child(0, 0, 0);
            var host = Child(0, .125f, 0);
            foreach (var rotation in new float[][]
            {
                null, new float[3], new float[4], new[] { 0f, 0f, 0f, 1f, 0f },
                new[] { 0f, 0f, 0f, .999f }, new[] { 0f, 0f, 0f, 1.001f },
                new[] { float.NaN, 0f, 0f, 1f }, new[] { 0f, 0f, 0f, float.PositiveInfinity }
            })
            {
                host.Rotation = rotation;
                Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, true), Is.False);
                Assert.That(ChildPose.CanRestoreSurface(host, local, Pole, true), Is.False);
            }
        }

        [Test]
        public void BothRowsNeedTheSameOwnerAndOrderedEndpoints()
        {
            var local = Child(0, 0, 0);
            var host = Child(0, .125f, 0);
            foreach (var links in new ulong[][]
            {
                null, Array.Empty<ulong>(), new ulong[] { 0 }, new[] { local.Id }, new[] { ulong.MaxValue },
                new ulong[] { 70, 71 }, new ulong[] { 70, 71, 0 }, new ulong[] { 70, 71, 72, 73 }
            })
            {
                local.Links = host.Links = links;
                Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, true), Is.False);
            }
            local.Links = new ulong[] { 70, 71, 72 };
            host.Links = new ulong[] { 70, 71, 72 };
            Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, true), Is.True);
            host.Links = new ulong[] { 70, 72, 71 };
            Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, true), Is.False);
            host.Links = new ulong[] { 70 };
            Assert.That(ChildPose.CanRestoreSurface(local, host, Pole, true), Is.False);
        }

        [Test]
        public void IdentityAndFingerprintsMustBeProvenOnBothSides()
        {
            var local = Child(0, 0, 0);
            var host = Child(0, .125f, 0);
            Assert.That(ChildPose.CanRestoreSurface(null, host, Pole, true), Is.False);
            Assert.That(ChildPose.CanRestoreSurface(local, null, Pole, true), Is.False);
            Assert.That(ChildPose.CanRestoreSurface(local, host, Bush, true), Is.False);
            Assert.That(ChildPose.CanRestoreSurface(Child(0, 0, 0, 0), Child(0, .125f, 0, 0), Pole, true), Is.False);
            Assert.That(ChildPose.CanRestoreSurface(local, Child(0, .125f, 0, 369), Pole, true), Is.False);
            Assert.That(ChildPose.CanRestoreSurface(local, Child(0, .125f, 0, owner: 42), Pole, true), Is.False);
            foreach (var invalidate in new Action<SectorRecord>[]
            {
                r => r.Detail = "", r => r.Fingerprint ^= 1, r => r.Fingerprint = 0,
                r => r.Key = local.Key, r => r.Key = r.Key.Replace(Pole, Bush),
                r => r.Key = r.Key.Replace("|0|t0,10|", "|4|t0,10|"),
                r => r.Key = r.Key.Replace("t0,10", "t10,0"), r => r.Curve = new float[12]
            })
            {
                var invalid = Child(0, .125f, 0);
                invalidate(invalid);
                Assert.That(ChildPose.CanRestoreSurface(local, invalid, Pole, true), Is.False);
                Assert.That(ChildPose.CanRestoreSurface(invalid, local, Pole, true), Is.False);
            }
        }
    }
}
