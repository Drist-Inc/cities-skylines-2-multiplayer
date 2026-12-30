using System;
using System.IO;
using System.Linq;
using CS2M.Mods;
using Game.Net;
using NUnit.Framework;
using Unity.Entities;
using Template = CS2M.Mods.RoadBuilderTemplate;

namespace CS2M.Test
{
    public class RoadBuilderTests
    {
        private const string Key = "r0f3c1419-6dc2-4c0b-aa1c-6e8aa25bf436-12345";
        private static readonly string[] Sources = { "RoadPrefab/Street", "RoadPrefab/A", "RoadPrefab/B" };

        private static Template Sample()
        {
            var road = new Template
            {
                Kind = Template.Family.Road, Name = "Проезд 1", Speed = 12.5f, Slope = 0.1f, Addons = 18,
                Pillar = "Bridge Pillar"
            };
            road.Lanes.Add(new Template.Lane { Section = "Curb", Resolved = "Curb" });
            road.Lanes.Add(new Template.Lane
            {
                Group = "Car", Resolved = "Car 3m", Invert = true,
                Options = { { "width", "3m" }, { "empty", "" }, { "flag", null } }
            });
            return road;
        }

        [Test]
        public void RoundTripIsCanonicalAndPreservesNullAndEmptyOptions()
        {
            var road = Sample();
            var value = road.Encode(Key);
            Assert.That(Template.TryDecode(Key, value, out var clone), Is.True);
            Assert.That(clone.Encode(Key), Is.EqualTo(value));
            Assert.That(clone.Lanes[1].Options["flag"], Is.Null);
            Assert.That(clone.Lanes[1].Options["empty"], Is.Empty);
            Assert.That(clone.Lanes[1].Options.Keys, Is.EqualTo(new[] { "empty", "flag", "width" }));
            clone.OmitSides = true;
            Assert.That(clone.Encode(Key), Is.Not.EqualTo(value));
            clone.OmitSides = false;
            clone.Lanes[1].Resolved = "Car 4m";
            Assert.That(clone.Encode(Key), Is.Not.EqualTo(value));
            Assert.That(road.Lanes[1].Resolved, Is.EqualTo("Car 3m"));
        }

        [TestCase(0, 0)]
        [TestCase(1, 4)]
        [TestCase(1, 8)]
        [TestCase(1, 16)]
        [TestCase(2, 256)]
        [TestCase(3, 512)]
        public void OnlyTheMatchingNetworkFamilyCanUseAnId(int family, int category)
        {
            var road = Sample();
            road.Kind = (Template.Family)family;
            road.Category = (ushort)category;
            if (family >= 2) road.Speed = 0;
            var key = Template.NewKey(road.Kind, Sources);
            var value = road.Encode(key);
            Assert.That(Template.TryDecode(key, value, out _), Is.True);
            Assert.That(Template.TryDecode((family == 0 ? 'p' : 'r') + key.Substring(1), value, out _), Is.False);
            Assert.That(Template.MatchesSource(key, Sources), Is.True);
            Assert.That(Template.IsSharedKey(key), Is.True);
            Assert.That(Template.MatchesSource(key, Sources.Reverse().ToArray()), Is.False);
            Assert.That(Template.MatchesSource(key, new[] { "RoadPrefab/Modified", Sources[1], Sources[2] }), Is.False);
            Assert.That(Template.MatchesSource(Key, Sources), Is.False);
        }

        [Test]
        public void ReloadedConfigsStayOutOfLocalLibraryEvenWhenRoadBuilderRegeneratesTheId()
        {
            var document = new RoadBuilderDocument(null);
            var key = Template.NewKey(Template.Family.Road, Sources);
            Assert.That(document.IsShared(null), Is.False);
            Assert.That(document.IsShared(new { ID = key, OriginalID = key }), Is.True);
            Assert.That(document.IsShared(new { ID = key, OriginalID = Key }), Is.True);
            Assert.That(document.IsShared(new { ID = Key, OriginalID = key }), Is.True);
            Assert.That(document.IsShared(new { ID = Key, OriginalID = Key }), Is.False);
            Assert.That(document.IsShared(new { ID = Key, OriginalID = (string)null }), Is.False);
        }

        [Test]
        public void OnlyTheExactSharedSuffixIsReserved()
        {
            const string tag = "0123456789ABCDEF12345678";
            var prefix = Key.Substring(0, 38);
            var key = prefix + "cs2m_" + tag;
            Assert.That(Template.IsSharedKey(key), Is.True);
            foreach (var other in new[] { null, "", Key, key + "A", key.Substring(0, key.Length - 1),
                         key.ToLowerInvariant(), key.Replace("cs2m_", "CS2M_"), key.Replace("cs2m_", "cs2m-"),
                         key.Replace("ABC", "GBC"), key.Replace("ABC", "A_C"), key.Replace("ABC", "/BC"),
                         prefix.ToUpperInvariant() + "cs2m_" + tag, "x" + key.Substring(1),
                         "r00000000-0000-0000-0000-000000000000-cs2m_" + tag })
                Assert.That(Template.IsSharedKey(other), Is.False, $"Unexpected shared key {other}");
        }

        [Test]
        public void GeometryTracksDirectionButDoesNotCarryLocalThumbnailSettings()
        {
            var road = Sample();
            road.OmitSides = true;
            var original = road.Encode(Key);
            // Kind, category, addons, speed and slope precede the geometry option and the name.
            using var input = new BinaryReader(new MemoryStream(original));
            input.BaseStream.Position = 13;
            Assert.That(input.ReadBoolean(), Is.True);
            Assert.That(input.ReadUInt16(), Is.EqualTo(System.Text.Encoding.UTF8.GetByteCount(road.Name)));
            road.Lanes[1].Invert = false;
            Assert.That(road.Encode(Key), Is.Not.EqualTo(original));
        }

        [Test]
        public void DisallowsPathsAndArbitraryPresetIdentifiers()
        {
            foreach (var key in new[] { null, "", "RoadConfig", "../config", "con", Key + "\\file", Key + "/a",
                         Key + ".json", Key + ":foo", Key + "\0", Key + "\r", Key + new string('a', 100),
                         "r00000000-0000-0000-0000-000000000000-test" })
                Assert.That(Template.ValidKey(key), Is.False);
        }

        [Test]
        public void RejectsUnknownBitsNonfiniteNumbersMalformedLengthsAndFlags()
        {
            var value = Sample().Encode(Key);
            for (int n = 0; n < value.Length; n++)
                Assert.That(Template.TryDecode(Key, value.Take(n).ToArray(), out _), Is.False);
            Assert.That(Template.TryDecode(Key, value.Concat(new byte[] { 0 }).ToArray(), out _), Is.False);
            Assert.That(Template.TryDecode(Key, new byte[32769], out _), Is.False);
            foreach (int i in new[] { 0, 2, 4, 13, 14, 15, 16 })
            {
                var invalid = value.ToArray();
                invalid[i] = 255;
                Assert.That(Template.TryDecode(Key, invalid, out _), Is.False, $"offset {i}");
            }
            foreach (int i in new[] { 5, 9 })
            foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -1, 2000 })
            {
                var invalid = value.ToArray();
                BitConverter.GetBytes(bad).CopyTo(invalid, i);
                Assert.That(Template.TryDecode(Key, invalid, out _), Is.False);
            }
        }

        [Test]
        public void RejectsAmbiguousLaneSelectorsAndOversizedTemplates()
        {
            var road = Sample();
            road.Lanes[0].Group = "Car";
            Assert.Throws<InvalidDataException>(() => road.Encode(Key));
            road.Lanes[0].Group = null;
            road.Lanes[0].Resolved = "Another curb";
            Assert.Throws<InvalidDataException>(() => road.Encode(Key));
            road.Lanes.RemoveAt(0);
            while (road.Lanes.Count < 33) road.Lanes.Add(road.Lanes[0]);
            Assert.Throws<InvalidDataException>(() => road.Encode(Key));
            road.Lanes.Clear();
            Assert.Throws<InvalidDataException>(() => road.Encode(Key));
        }

        [Test]
        public void CreationRequiresBothEndpointsInOrderAndDistinctFromTheEdge()
        {
            var segment = new Entity { Index = 10, Version = 1 };
            var a = new Entity { Index = 11, Version = 1 };
            var b = new Entity { Index = 12, Version = 1 };
            var edge = new Edge { m_Start = a, m_End = b };
            Assert.That(RoadBuilderDocument.CorrectTargets(new[] { segment, a, b }, edge), Is.True);
            Assert.That(RoadBuilderDocument.CorrectTargets(new[] { segment, b, a }, edge), Is.False);
            Assert.That(RoadBuilderDocument.CorrectTargets(new[] { segment, b }, edge), Is.False);
            Assert.That(RoadBuilderDocument.CorrectTargets(new[] { a, a, b }, edge), Is.False);
            edge.m_End = a;
            Assert.That(RoadBuilderDocument.CorrectTargets(new[] { segment, a, a }, edge), Is.False);
        }

        [Test]
        public void SnapshotCannotInsertLocalPresetsOrEraseTemplates()
        {
            var key = Template.NewKey(Template.Family.Road, Sources);
            var empty = Array.Empty<byte>();
            var original = Sample().Encode(key);
            var edit = Sample();
            edit.Name = "Проезд 2";
            var changed = edit.Encode(key);
            Assert.That(Template.ValidValue(key, empty), Is.True);
            Assert.That(Template.ValidValue(key, null), Is.False);
            Assert.That(Template.ValidTransition(key, empty, original, 3, true, out _), Is.False);
            Assert.That(Template.ValidTransition(Key, empty, original, 0, true, out _), Is.False);
            Assert.That(Template.ValidTransition(Key, original, changed, 0, true, out _), Is.False);
            Assert.That(Template.ValidTransition(key, original, empty, 0, true, out _), Is.False);
            Assert.That(Template.ValidTransition(key, empty, original, 0, true, out _), Is.True);
            Assert.That(Template.ValidTransition(key, original, changed, 0, true, out _), Is.True);
            Assert.That(Template.ValidTransition(key, original, empty, 0, false, out _), Is.False);
            Assert.That(Template.ValidTransition(key, empty, original, 0, false, out _), Is.False);
            Assert.That(Template.ValidTransition(key, original, changed, 3, false, out _), Is.False);
            Assert.That(Template.ValidTransition(key, empty, original, 3, false, out _), Is.True);
            Assert.That(Template.ValidTransition(key, original, changed, 0, false, out _), Is.True);
        }
    }
}
