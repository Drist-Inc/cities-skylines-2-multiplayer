using System;
using CS2M.Systems;
using Game.Net;
using Game.Prefabs;
using Game.Zones;
using NUnit.Framework;
using Unity.Mathematics;

namespace CS2M.Test
{
    public sealed class SectorContentTests
    {
        [Test]
        public void ZoneShapeRespectsBindingPrecision()
        {
            ulong Digest(float x)
            {
                var hash = new OutcomeHash();
                hash.ZoneShape(new Game.Zones.Block { m_Direction = new float2(x, 1) });
                return hash.Value;
            }
            Assert.That(Digest(0.004999f), Is.EqualTo(Digest(0.005001f)));
            Assert.That(Digest(0.5f), Is.Not.EqualTo(Digest(0.005001f)));
        }

        private static SectorRecord Block(float x, ulong content)
        {
            const string prefab = "ZoneBlockPrefab:Block";
            var row = new SectorRecord
            {
                Id = 20, X = x, ContentDigest = content, Detail = "owner",
                Key = ToolBindingMatcher.PositionKey("8|z2,2,10,0|" + prefab, (int)Math.Round(x * 100), 0, 0),
                Links = new ulong[] { 70 }
            };
            row.Fingerprint = SectorPrecision.Fingerprint(row, prefab);
            return row;
        }

        [Test]
        public void SameCellsUsePrefabNamesAcrossLocalIndicesAndIgnorePreviewState()
        {
            int resolutions = 0;
            ulong Paint(ushort index, CellFlags flags, bool swap = false)
            {
                var types = new ZoneCellHashes(type =>
                {
                    ++resolutions;
                    return SectorPrecision.PrefabHash(type.m_Index == index ? "ZonePrefab:Homes" : "ZonePrefab:Stores");
                });
                var homes = new Cell { m_Zone = new ZoneType { m_Index = index }, m_State = flags };
                var shops = new Cell { m_Zone = new ZoneType { m_Index = 42 } };
                var hash = new OutcomeHash();
                types.Add(ref hash, homes);
                types.Add(ref hash, swap ? shops : homes);
                types.Add(ref hash, swap ? homes : shops);
                types.Add(ref hash, new Cell { m_Zone = ZoneType.None });
                return hash.Value;
            }

            var a = Block(10.049f, Paint(3, CellFlags.Selected));
            Assert.That(resolutions, Is.EqualTo(2));
            var same = Block(10.049f, Paint(8, 0));
            var rounded = Block(10.051f, Paint(8, 0));
            var changed = Block(a.X, Paint(3, 0, true));
            Assert.That(same.Fingerprint, Is.EqualTo(a.Fingerprint));
            Assert.That(SectorPrecision.Classify(a, rounded), Is.EqualTo(SectorPrecision.Rounding));
            Assert.That(SectorRepair.IsMaterialChange(a, rounded), Is.False);
            Assert.That(changed.Fingerprint, Is.Not.EqualTo(a.Fingerprint));
            Assert.That(SectorRepair.IsMaterialChange(a, changed), Is.True);
            Assert.That(SectorPrecision.Classify(a, changed), Is.EqualTo("content"));
            Assert.That(resolutions, Is.EqualTo(8));
        }

        [Test]
        public void DistrictWithSameCenterStillHasToMatchItsBoundary()
        {
            ulong Boundary(params float3[] points)
            {
                var boundary = new AreaBoundaryHash();
                foreach (var p in points) boundary.Add(p, 0);
                return SectorPrecision.WithContent(55, boundary.Value);
            }
            var a = new float3(1, 0, 1);
            var b = new float3(1, 0, -1);
            Assert.That(Boundary(a, b, -a, -b), Is.EqualTo(Boundary(-a, b, a, -b, -a)));
            Assert.That(Boundary(a, b, -a, -b), Is.Not.EqualTo(Boundary(a * 2, b, -a * 2, -b)));
        }

        [Test]
        public void StopOrderAndConnectionsMatterEvenWhenAllPositionsMatch()
        {
            ulong Line(ulong first, ulong second, ulong stop)
            {
                var hash = new OutcomeHash();
                hash.Waypoint(first, 9);
                hash.Waypoint(second, stop);
                hash.Waypoint(3, 9);
                return SectorPrecision.WithContent(10, hash.Value);
            }
            Assert.That(Line(1, 2, 8), Is.Not.EqualTo(Line(2, 1, 8)));
            Assert.That(Line(1, 2, 8), Is.Not.EqualTo(Line(1, 2, 0)));
        }

        [Test]
        public void ChangingRoadSideRequiresMatchingContentBeforeSwappingBindings()
        {
            ulong Road(int left, int right)
            {
                var hash = new OutcomeHash();
                hash.Upgrade(new Upgraded { m_Flags = new CompositionFlags(0,
                    (CompositionFlags.Side)left, (CompositionFlags.Side)right) });
                return hash.Value;
            }
            var a = new SectorRecord { Id = 1, Key = "one", Detail = "a", ContentDigest = Road(1, 0), Fingerprint = 11 };
            var b = new SectorRecord { Id = 2, Key = "two", Detail = "b", ContentDigest = Road(0, 1), Fingerprint = 12 };
            var local = new[] { a, b };
            var host = new[]
            {
                new SectorRecord { Id = 1, Key = "two", Detail = "b", ContentDigest = b.ContentDigest, Fingerprint = 13 },
                new SectorRecord { Id = 2, Key = "one", Detail = "a", ContentDigest = a.ContentDigest, Fingerprint = 14 }
            };
            Assert.That(SectorPlan.Match(local, host), Is.EqualTo(new[] { 1, 0 }));
            host[0].ContentDigest = a.ContentDigest;
            Assert.That(SectorPlan.Match(local, host), Is.Null);
        }
    }
}
