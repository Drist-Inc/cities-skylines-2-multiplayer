using System.Collections.Generic;
using CS2M.Systems;
using NUnit.Framework;
using Unity.Mathematics;

namespace CS2M.Test
{
    public sealed class ChildPoseScaleTests
    {
        private static ChildPose Light(ulong id, float x, float y = 0, float z = 0) => new()
        {
            Id = id, OwnerId = 201661, Prefab = "StaticObjectPrefab:StreetlightSingle02",
            X = x, Y = y, Z = z, Qw = 1
        };

        [TestCase(2019)]
        [TestCase(12288)]
        public void LongRoadMatchesOneRepeatedPrefabAcrossVerticalCellBoundaries(int count)
        {
            var host = new List<ChildPose>();
            var local = new List<ChildPose>();
            var expected = new int[count];
            for (int i = 0; i < count; i++)
            {
                float height = (i - count / 2) * 8;
                host.Add(Light(202000UL + (ulong)i, 0, height - 1));
                local.Add(Light(0, 0, height + 1));
                expected[i] = count - i - 1;
            }
            local.Reverse();
            Assert.That(ChildPose.PlanBindings(host, local), Is.EqualTo(expected));
            local[0].Y += 0.1f;
            Assert.That(ChildPose.PlanBindings(host, local), Is.All.EqualTo(-1));
        }

        [Test]
        public void DenseRoadLightsPreferUniqueCentimeterMatchesRegardlessOfSurvivingIds()
        {
            var host = new List<ChildPose>();
            var local = new List<ChildPose>();
            var expected = new List<int>();
            // All 4096 points are within the road fallback radius of each other.
            for (int x = -8; x < 8; x++)
            for (int y = -8; y < 8; y++)
            for (int z = -8; z < 8; z++)
            {
                ulong id = 202000UL + (ulong)host.Count;
                expected.Add(4095 - host.Count);
                host.Add(Light(id, x / 32f, y / 32f, z / 32f));
                local.Add(Light(id, x / 32f - .005f, y / 32f - .005f, z / 32f - .005f));
            }
            local.Reverse();
            for (int i = 0; i < local.Count; i++) local[i].Id = host[i].Id;
            Assert.That(ChildPose.PlanBindings(host, local), Is.EqualTo(expected));
            local[0].X = local[1].X;
            local[0].Y = local[1].Y;
            local[0].Z = local[1].Z;
            Assert.That(ChildPose.PlanBindings(host, local), Is.All.EqualTo(-1));
        }

        [Test]
        public void CoincidentSlotsRequireTheirOwnProofAndStrictDistance()
        {
            var host = new List<ChildPose>();
            var local = new List<ChildPose>();
            var expected = new int[1024];
            for (int i = 0; i < expected.Length; i++)
            {
                var a = Light(202000UL + (ulong)i, -.005f);
                var b = Light(0, .005f);
                a.Proof = b.Proof = "slot/" + i;
                host.Add(a);
                local.Add(b);
                expected[i] = expected.Length - 1 - i;
            }
            local.Reverse();
            Assert.That(ChildPose.PlanBindings(host, local), Is.EqualTo(expected));
            local[0].X = .006f;
            Assert.That(ChildPose.PlanBindings(host, local), Is.All.EqualTo(-1));
            local[0].X = .005f;
            local[0].Proof = local[1].Proof;
            Assert.That(ChildPose.PlanBindings(host, local), Is.All.EqualTo(-1));
        }

        [Test]
        public void ExactMatchesStillCountWhenCheckingAmbiguousRoadNeighbors()
        {
            var host = new List<ChildPose> { Light(17, 0), Light(18, 1) };
            var local = new List<ChildPose> { Light(0, 0), Light(0, 1.25f) };
            Assert.That(ChildPose.PlanBindings(host, local), Is.All.EqualTo(-1));
            host.Reverse();
            Assert.That(ChildPose.PlanBindings(host, local), Is.All.EqualTo(-1));
            Assert.That(ChildPose.MatchDecorations(host, new[] { new float3(1, 0, 0), default }), Is.Null);
        }

        private sealed class CountedPositions : List<float3>, IReadOnlyList<float3>
        {
            public int Reads { get; private set; }
            float3 IReadOnlyList<float3>.this[int index]
            {
                get { Reads++; return this[index]; }
            }
        }

        [Test]
        public void CrowdedCellWithNoExactMatchesDoesNotScanEveryPair()
        {
            const int count = 2048;
            var host = new ChildPose[count];
            var positions = new CountedPositions();
            for (int i = 0; i < count; i++)
            {
                host[i] = Light(202000UL + (ulong)i, 0);
                positions.Add(new float3(.012f, 0, 0));
            }
            Assert.That(ChildPose.MatchDecorations(host, positions, new string[count]), Is.Null);
            Assert.That(positions.Reads, Is.LessThan(count * count / 2));
        }

        [Test]
        public void ExtremeCoordinatesCannotOverflowNeighborSearchOrMatchNonfinitePoses()
        {
            var host = new[] { Light(17, float.MinValue), Light(18, float.MaxValue) };
            var positions = new[] { new float3(float.MaxValue, 0, 0), new float3(float.MinValue, 0, 0) };
            Assert.That(ChildPose.MatchDecorations(host, positions), Is.EqualTo(new[] { 1, 0 }));
            positions[0].z = float.PositiveInfinity;
            Assert.That(ChildPose.MatchDecorations(host, positions), Is.Null);
            positions[0].z = 0;
            host[1].Y = float.NaN;
            Assert.That(ChildPose.MatchDecorations(host, positions), Is.Null);
        }

        [Test]
        public void ScopeLimitAlsoAppliesToStandaloneGroups()
        {
            var host = new ChildPose[ChildPose.Limit + 1];
            var positions = new float3[host.Length];
            for (int i = 0; i < host.Length; i++)
            {
                host[i] = Light(202000UL + (ulong)i, i * 8);
                positions[i] = new float3(i * 8, 0, 0);
            }
            Assert.That(ChildPose.MatchDecorations(host, positions), Is.Null);
        }
    }
}
