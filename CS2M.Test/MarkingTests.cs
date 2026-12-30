using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CS2M.Mods;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class MarkingTests
    {
        private const string Key = "N_-4_24_3";

        private static MarkingDocument Sample() => new()
        {
            Key = Key,
            Targets = { 17 },
            NodeCount = 1,
            Geometry = new byte[32],
            Layout =
            {
                CustomName = "Переход",
                HideVanillaLines = true,
                CustomAnchors = { new() { Id = "tail", Kind = 3, X = -2, Z = 7 } },
                AnchorOffsets = { new() { Id = "lane", Dx = .25f } },
                Curves =
                {
                    new()
                    {
                        Id = "line", StartAnchorId = "lane", EndAnchorId = "tail",
                        Rules =
                        {
                            new()
                            {
                                Id = "dash", ToT = 1, FromHitIndex = -1, ToHitIndex = -1,
                                Style = { Kind = 2, Color = 1, Width = .16f, DashLength = 2, GapLength = 2, SharkBase = .5f }
                            }
                        }
                    }
                },
                Fillers =
                {
                    new()
                    {
                        Id = "island", SeedZ = 7, StripeWidth = .4f, StripeSpacing = 2,
                        BoundaryArcs = { new() { CurveId = "border", T1 = 1 } },
                        FallbackXY = { -1, 7, -2, 6, 0, 6 }
                    }
                },
                Symbols = { new() { Id = "limit", HostCurveId = "line", HostT = .3f, Width = 2, Length = 3, Text = "40" } }
            }
        };

        private static bool Fits(MarkingDocument doc) => doc.Fits(-1, 0, 6, 10,
            new HashSet<string> { "lane" }, new HashSet<string> { "border" });

        [Test]
        public void MarkingRoundTripIncludesRulesAnchorsSymbolsAndFills()
        {
            var bytes = MarkingFormat.Encode(Sample());
            var doc = MarkingFormat.Decode(Key, bytes);
            Assert.That(doc.Layout.CustomName, Is.EqualTo("Переход"));
            Assert.That(doc.Layout.Curves.Single().Rules.Single().Style.Width, Is.EqualTo(.16f));
            Assert.That(doc.Layout.Fillers.Single().BoundaryArcs.Single().CurveId, Is.EqualTo("border"));
            Assert.That(doc.Layout.Symbols.Single().Text, Is.EqualTo("40"));
            Assert.That(doc.Layout.AnchorOffsets.Single().Dx, Is.EqualTo(.25f));
            Assert.That(Fits(doc), Is.True);
            Assert.That(MarkingFormat.Encode(doc), Is.EqualTo(bytes));
        }

        [Test]
        public void NoContentMeansRemovalOnlyForCanonicalJunctionKeys()
        {
            var codec = new MarkingAdapter(null);
            var clear = MarkingFormat.Encode(new MarkingDocument());
            Assert.That(clear, Is.Empty);
            Assert.That(codec.IsValid(Key, clear), Is.True);
            Assert.That(codec.IsValid("../save.json", clear), Is.False);
            Assert.That(codec.IsValid("E_00_0_2", clear), Is.False);
            Assert.That(codec.IsValid("H_11_-3_5", clear), Is.True);
            Assert.That(codec.IsValid("C_1_2_0", clear), Is.True);
        }

        [Test]
        public void RejectsWrongJunctionTruncationTrailingDataAndInvalidUtf8()
        {
            var codec = new MarkingAdapter(null);
            var valid = MarkingFormat.Encode(Sample());
            Assert.That(codec.IsValid(Key, valid), Is.True);
            Assert.That(codec.IsValid("E_-4_24_3", valid), Is.False);
            Assert.That(codec.IsValid(Key, valid.Take(valid.Length - 1).ToArray()), Is.False);
            Assert.That(codec.IsValid(Key, valid.Concat(new byte[] { 0 }).ToArray()), Is.False);
            Assert.That(codec.IsValid(Key, new byte[ModDocuments.MaxBytes + 1]), Is.False);
            // Start of the UTF-8 junction key follows the 32-byte geometry and length.
            valid[33] = 0xff;
            Assert.That(codec.IsValid(Key, valid), Is.False);
        }

        [Test]
        public void RejectsInvalidTargetsEnumsBoundsAndMarkup()
        {
            void Reject(Action<MarkingDocument> mutate)
            {
                var doc = Sample();
                mutate(doc);
                Assert.Throws<InvalidDataException>(() => MarkingFormat.Encode(doc));
            }
            Reject(d => d.Targets.Add(17));
            Reject(d => d.Targets[0] = 0);
            Reject(d => d.NodeCount = 2);
            Reject(d => d.Layout.Curves[0].Rules[0].Style.Kind = 22);
            Reject(d => d.Layout.Curves[0].Rules[0].Style.SharkBase = 0);
            Reject(d => d.Layout.Curves[0].Rules[0].Style.Width = float.NaN);
            Reject(d => d.Layout.Curves[0].UseFixedGeometry = true);
            Reject(d => d.Layout.Symbols[0].HostT = float.PositiveInfinity);
            Reject(d => d.Layout.Symbols[0].Id = "dash");
            Reject(d => d.Layout.Symbols[0].Text = "<b>30</b>");
            Reject(d => d.Layout.CustomName = "name\n");
            Reject(d => d.Layout.Fillers[0].FallbackXY.Add(1));
            Reject(d => d.Layout.Fillers[0].ExtraSeedsXZ.AddRange(new float[66]));
        }

        [Test]
        public void LocalRoadMustContainEveryReferencedAnchorAndBoundary()
        {
            void Reject(Action<MarkingDocument> mutate)
            {
                var doc = Sample();
                mutate(doc);
                Assert.That(Fits(doc), Is.False);
            }
            Reject(d => d.Layout.Curves[0].StartAnchorId = "other");
            Reject(d => d.Layout.AnchorOffsets[0].Id = "tail");
            Reject(d => d.Layout.CustomAnchors[0].HostCurveId = "line");
            Reject(d => d.Layout.CustomAnchors[0].X = 600);
            Reject(d => d.Layout.Fillers[0].BoundaryArcs[0].CurveId = "other");
            Reject(d => d.Layout.Fillers[0].FallbackXY[1] = -600);
            Reject(d => d.Layout.Symbols[0].HostCurveId = "other");
            Reject(d => d.Layout.Symbols[0].Y = 500);
        }

        [Test]
        public void FingerprintChangesWithGeometryOrderedBindingsOrRoadContext()
        {
            var road = new RoadWitness { Context = new byte[32], Points = new[] { 1f, 0f, 6f } };
            byte[] KeyFor(int count, ulong first, ulong second) =>
                MarkingAdapter.Geometry(new[] { first, second }, count, new[] { road, road });
            var value = KeyFor(1, 7, 9);
            Assert.That(KeyFor(1, 7, 9), Is.EqualTo(value));
            Assert.That(KeyFor(1, 9, 7), Is.Not.EqualTo(value));
            Assert.That(KeyFor(2, 7, 9), Is.Not.EqualTo(value));
            Assert.Throws<InvalidDataException>(() => KeyFor(1, 7, 7));
            road.Points[0] += .1f;
            Assert.That(KeyFor(1, 7, 9), Is.Not.EqualTo(value));
            road.Points[0] = 1;
            road.Context[0] = 1;
            Assert.That(KeyFor(1, 7, 9), Is.Not.EqualTo(value));
            road.Points[0] = float.NaN;
            Assert.Throws<InvalidDataException>(() => KeyFor(1, 7, 9));
        }
    }
}
