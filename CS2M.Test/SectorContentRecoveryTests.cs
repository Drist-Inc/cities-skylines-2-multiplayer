using CS2M.Networking;
using CS2M.Systems;
using NUnit.Framework;
using Unity.Mathematics;

namespace CS2M.Test
{
    public sealed class SectorContentRecoveryTests
    {
        private static SectorRecord Row(ulong id, string key, ulong digest) => new()
        {
            Id = id, Key = key, Detail = "owner", ContentDigest = digest,
            Fingerprint = SectorPrecision.WithContent(id, digest)
        };

        [Test]
        public void PartialSurveyWithEqualCountsCanConfirmARepaintButCannotConfirmEquivalence()
        {
            var local = new SectorRecord[SectorTable.Limit];
            var host = new SectorRecord[SectorTable.Limit];
            for (int i = 0; i < local.Length; ++i)
                local[i] = host[i] = Row((ulong)i + 1, "zone", 7);
            Assert.That(SectorRepair.HasMaterialChange(local, host), Is.False);
            host[host.Length - 1] = Row((ulong)host.Length, "zone", 8);

            var table = new SectorTable();
            table.Finish(3, 10);
            Assert.That(table.Explains(3, local.Length + 1, 12, local, host, false), Is.False);
            var recovery = new ConstructionRecovery();
            bool Observe(long now) => recovery.Observe(now, 3, 10, 12, true,
                SectorRepair.HasMaterialChange(local, host));
            Assert.That(Observe(1000), Is.False);
            Assert.That(Observe(6000), Is.True);
            Assert.That(recovery.Confirmed, Is.True);
        }

        [Test]
        public void ARealContentDifferenceBlocksAnOtherwiseValidBindingSwap()
        {
            var local = new[] { Row(1, "left", 6), Row(2, "right", 7), Row(3, "zone", 8) };
            var host = new[] { Row(1, "right", 7), Row(2, "left", 6), Row(3, "zone", 9) };
            Assert.That(SectorRepair.SameBindingAndContent(local[2], host[2]), Is.False);
            Assert.That(SectorPlan.Match(local, host), Is.Null);
            host[2].ContentDigest = local[2].ContentDigest;
            Assert.That(SectorRepair.SameBindingAndContent(local[2], host[2]), Is.True);
            Assert.That(SectorPlan.Match(new[] { local[0], local[1] }, new[] { host[0], host[1] }),
                Is.EqualTo(new[] { 1, 0 }));
        }

        [Test]
        public void DistrictFingerprintIgnoresStartingPointAndRepeatedClosingVertex()
        {
            ulong Fingerprint(params float3[] points)
            {
                var average = new AreaVertexMean();
                var boundary = new AreaBoundaryHash();
                foreach (var point in points)
                {
                    average.Add(point);
                    boundary.Add(point, 0);
                }
                float3 center = average.Value;
                var row = new SectorRecord
                {
                    Id = 77, X = center.x, Y = center.y, Z = center.z, ContentDigest = boundary.Value
                };
                return SectorPrecision.Fingerprint(row, "AreaPrefab:District");
            }

            var a = new float3(1, 2, 1);
            var b = new float3(-3, 5, 1);
            var c = new float3(-1, 2, -3);
            var d = new float3(5, 1, -3);
            var original = Fingerprint(a, b, c, d);
            Assert.That(Fingerprint(a, b, c, d, a), Is.EqualTo(original));
            Assert.That(Fingerprint(b, c, d, a, b), Is.EqualTo(original));
            Assert.That(Fingerprint(d, c, b, b, a, d), Is.EqualTo(original));
            Assert.That(Fingerprint(a, b, d, c), Is.Not.EqualTo(original));
            Assert.That(Fingerprint(a, a), Is.EqualTo(Fingerprint(a)));
            Assert.That(new AreaVertexMean().Value, Is.EqualTo(float3.zero));
        }
    }
}
