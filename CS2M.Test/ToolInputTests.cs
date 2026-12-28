using CS2M.Systems;
using Game.Zones;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;

namespace CS2M.Test
{
    public class ToolInputTests
    {
        [TestCase(0, 1, false, false, false)]
        [TestCase(1, 1, true, false, false)]
        [TestCase(1, 0, true, false, true)]
        [TestCase(0, 1, true, false, true)]
        [TestCase(2, 1, true, true, false)]
        [TestCase(2, 2, true, true, true)]
        public void OnlyCaptureChangesAppliedByTheZoneTool(int from, int to, bool selected, bool overridden, bool expected)
        {
            var before = new Cell { m_Zone = new ZoneType { m_Index = (ushort)from }, m_State = overridden ? CellFlags.Overridden : 0 };
            var after = new Cell { m_Zone = new ZoneType { m_Index = (ushort)to }, m_State = selected ? CellFlags.Selected : 0 };
            Assert.That(ZoneCapture.Changes(before, after), Is.EqualTo(expected));
        }

        [TestCase(false, 52u)]
        [TestCase(true, 56u)]
        public void CellRunsUsePaintWithNoStaleFloodFillTarget(bool erase, uint flags)
        {
            var key = new NetPrefabKey("ZonePrefab", "Residential");
            var row = ZoneCapture.Row(key, new float3(10, 7, 9), new float3(26, 7, 9), erase);
            Assert.That(row.Prefab, Is.SameAs(key));
            Assert.That(row.OriginalNetId, Is.Zero);
            Assert.That(row.Zoning.Flags, Is.EqualTo(flags));
            Assert.That((row.Zoning.Bx, row.Zoning.Bz, row.Zoning.Cx, row.Zoning.Cz),
                Is.EqualTo((10f, 9f, 26f, 9f)));
        }

        [TestCase(1u)]  // FloodFill
        [TestCase(16u)] // Paint
        public void SecondaryClickRemovesZoningOnlyOnTheFrameThatChangedThePreview(uint mode)
        {
            const uint zone = 4, dezone = 8, overwrite = 32;
            var input = new ToolInputOverrides();
            Assert.That(input.ZoneFlags(mode | zone, 0), Is.EqualTo(mode | zone));
            input.DezoneFrame = 17;
            uint clear = mode | dezone | overwrite;
            Assert.That(input.ZoneFlags(mode | zone, 17), Is.EqualTo(clear));
            Assert.That(input.ZoneFlags(mode | zone | overwrite, 17), Is.EqualTo(clear));
            Assert.That(input.ZoneFlags(clear, 18), Is.EqualTo(clear));
            Assert.That(input.ZoneFlags(mode | zone, 19), Is.EqualTo(mode | zone));
            Assert.That(input.BrushStrength(0.5f, 17), Is.EqualTo(0.5f));
        }

        [Test]
        public void TerrainClickInvertsEachBrushIndependentlyAndDoesNotInvertTheFollowingDrag()
        {
            var input = new ToolInputOverrides { InvertBrushFrame = 22 };
            Assert.That(input.BrushStrength(0.25f, 22), Is.EqualTo(-0.25f));
            Assert.That(input.BrushStrength(-0.75f, 22), Is.EqualTo(0.75f));
            Assert.That(input.BrushStrength(-0.25f, 23), Is.EqualTo(-0.25f));
            Assert.That(input.BrushStrength(0.25f, 24), Is.EqualTo(0.25f));
            Assert.That(input.ZoneFlags(5, 22), Is.EqualTo(5u));
        }

        [Test]
        public void DistrictSelectionOnlyPublishesChangesForTheOriginalOwner()
        {
            var owner = new Entity { Index = 1, Version = 1 };
            var district = new Entity { Index = 2, Version = 1 };
            var overlay = new Entity { Index = 3, Version = 1 };
            var before = new ServiceDistrictSelection(owner) { Districts = { (district, false), (overlay, true) } };
            var after = new ServiceDistrictSelection(owner) { Districts = { (overlay, true), (district, false) } };
            Assert.That(before.ChangedTo(after), Is.False);
            Assert.That(before.ChangedTo(null), Is.False);
            Assert.That(before.ChangedTo(new ServiceDistrictSelection(new Entity { Index = 1, Version = 2 })), Is.False);
            after.Districts.Remove((overlay, true));
            Assert.That(before.ChangedTo(after), Is.True);
            after.Districts.Add((overlay, false));
            Assert.That(before.ChangedTo(after), Is.True);
            after.Districts.Clear();
            Assert.That(before.ChangedTo(after), Is.True);
            Assert.That(after.ChangedTo(before), Is.True);
        }
    }
}
