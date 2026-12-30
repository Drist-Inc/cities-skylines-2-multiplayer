using CS2M.Systems;
using NUnit.Framework;
using Unity.Mathematics;

namespace CS2M.Test
{
    public sealed class EcsOutcomeFingerprintTests
    {
        private static ulong Pose(float3 position, quaternion rotation)
        {
            var hash = new OutcomeHash();
            hash.Point(position);
            hash.Rotation(rotation);
            return hash.Value;
        }

        [Test]
        public void SmallPoseNoiseAndQuaternionSignDoNotChangePlacement()
        {
            var p = new float3(300, -20, 72);
            var q = quaternion.identity;
            ulong original = Pose(p, q);
            Assert.That(original, Is.Not.Zero);
            Assert.That(Pose(p + 0.01f, new quaternion(-q.value)), Is.EqualTo(original));
            Assert.That(Pose(p, quaternion.RotateY(0.001f)), Is.EqualTo(original));
            Assert.That(Pose(p + new float3(0, 0.5f, 0), q), Is.Not.EqualTo(original));
            Assert.That(Pose(p, quaternion.RotateZ(0.3f)), Is.Not.EqualTo(original));
        }

        [Test]
        public void HeightSentinelsAndInvalidCoordinatesDoNotBecomeGroundLevel()
        {
            ulong Height(float y) => Pose(new float3(0, y, 0), quaternion.identity);
            Assert.That(Height(float.MinValue), Is.Not.EqualTo(Height(0)));
            Assert.That(Height(float.NaN), Is.Not.EqualTo(Height(0)));
            Assert.That(Height(float.MaxValue), Is.Not.EqualTo(Height(float.MinValue)));
        }

        [Test]
        public void UnorderedConnectionsRetainIdsAndMultiplicity()
        {
            ulong Links(params ulong[] ids)
            {
                var set = new OutcomeSet();
                foreach (ulong id in ids) set.Add(id);
                return set.Value;
            }
            Assert.That(Links(4, 8, 2), Is.EqualTo(Links(2, 4, 8)));
            Assert.That(Links(4, 8, 2), Is.Not.EqualTo(Links(4, 8, 3)));
            Assert.That(Links(4, 8, 2), Is.Not.EqualTo(Links(4, 8, 2, 2, 2)));
        }

        [Test]
        public void BoundariesIgnoreWindingAndStartButKeepConnectivity()
        {
            ulong Loop(params ulong[] ids)
            {
                var set = new OutcomeSet();
                for (int i = 0; i < ids.Length; i++)
                    set.Boundary(ids[i], ids[(i + 1) % ids.Length]);
                return set.Value;
            }
            Assert.That(Loop(1, 2, 3, 4), Is.EqualTo(Loop(2, 1, 4, 3, 2)));
            Assert.That(Loop(1, 2, 3, 4), Is.Not.EqualTo(Loop(1, 3, 2, 4)));
        }

        [Test]
        public void DirectedLinksPreserveEndpointAndWaypointOrder()
        {
            ulong Route(params ulong[] ids)
            {
                var hash = new OutcomeHash();
                foreach (ulong id in ids) hash.Add(id);
                return hash.Value;
            }
            Assert.That(Route(4, 8), Is.Not.EqualTo(Route(8, 4)));
            Assert.That(Route(4, 8, 2, 9), Is.Not.EqualTo(Route(4, 2, 8, 9)));
        }
    }
}
