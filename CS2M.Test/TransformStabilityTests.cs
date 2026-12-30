using Colossal.Mathematics;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;
using Unity.Mathematics;

namespace CS2M.Test
{
    public sealed class TransformStabilityTests
    {
        [Test]
        public void StageOnlyNetworkSelectionsWithAtLeastOneSegment()
        {
            SerializedToolDefinition Item(MovedKind kind) => new() { Move = new MoveProperties { Kind = kind } };
            var edge = Item(MovedKind.Edge);
            var node = Item(MovedKind.Node);
            Assert.That(TransformSync.NetworkPreview.Eligible(new[] { edge }), Is.True);
            Assert.That(TransformSync.NetworkPreview.Eligible(new[] { node, edge }), Is.True);
            Assert.That(TransformSync.NetworkPreview.Eligible(new[] { node }), Is.False);
            Assert.That(TransformSync.NetworkPreview.Eligible(new[] { edge, Item(MovedKind.Object) }), Is.False);
            Assert.That(TransformSync.NetworkPreview.Eligible(new[] { edge, Item(MovedKind.Surface) }), Is.False);
            Assert.That(TransformSync.NetworkPreview.Eligible(new[] { edge, null }), Is.False);
        }

        private static Bezier4x3 Reverse(Bezier4x3 curve) => new(curve.d, curve.c, curve.b, curve.a);

        [TestCase(false)]
        [TestCase(true)]
        public void MoveItRoadPreservesItsBendInEitherDirection(bool reverse)
        {
            // Road 201661 at revision 78. The original handle X values are
            // reconstructed from the projected handles and the old chord.
            var original = new Bezier4x3(
                new float3(-284.2312f, 442.444244f, -1308.90564f),
                new float3(-202.921967f, 442.231873f, -957.196533f),
                new float3(-203.122345f, 442.849518f, -906.5303f),
                new float3(-284.832336f, 446.168549f, -1156.90686f));
            var projected = new Bezier4x3(
                new float3(-149.508545f, 442.444244f, -1382.15393f),
                new float3(44553.8438f, 442.231873f, -1341.03149f),
                new float3(44443.6758f, 442.849518f, -1244.13354f),
                new float3(-480.009277f, 446.168549f, -1091.46021f));
            var before = reverse ? Reverse(original) : original;
            var moved = reverse ? Reverse(projected) : projected;

            Assert.That(TransformSync.StabilizeHandles(before, ref moved), Is.True);
            Assert.That(TransformSync.StabilizeHandles(before, ref moved), Is.False);
            if (reverse) moved = Reverse(moved);
            Assert.That(moved.a, Is.EqualTo(projected.a));
            Assert.That(moved.d, Is.EqualTo(projected.d));
            Assert.That(moved.b.x, Is.EqualTo(-178.16584f).Within(.001f));
            Assert.That(moved.c.x, Is.EqualTo(-288.33275f).Within(.001f));
            Assert.That(moved.b.yz, Is.EqualTo(projected.b.yz));
            Assert.That(moved.c.yz, Is.EqualTo(projected.c.yz));
        }

        [Test]
        public void ZeroHeightSpanAndShortDepthSpanAreCorrectedIndependently()
        {
            var original = new Bezier4x3(new float3(0, 10, 0), new float3(2, 12, -10),
                new float3(8, 7, -9), new float3(9, 10, 1));
            // Move It projects a zero span with factors .333 and .667.
            var moved = new Bezier4x3(original.a, new float3(4, 19.99f, -40),
                new float3(16, 30.01f, -36), new float3(18, 40, 4));

            Assert.That(TransformSync.StabilizeHandles(original, ref moved), Is.True);
            Assert.That(moved.b, Is.EqualTo(new float3(4, 22, -9)));
            Assert.That(moved.c, Is.EqualTo(new float3(16, 27, -7)));
        }

        [Test]
        public void ReturningToACollapsedChordRestoresTheBend()
        {
            var original = new Bezier4x3(default, new float3(12, 0, 4),
                new float3(17, 0, 8), new float3(30, 0, 12));
            var moved = new Bezier4x3(default, new float3(0, 0, 4),
                new float3(0, 0, 8), new float3(0, 0, 12));

            Assert.That(TransformSync.StabilizeHandles(original, ref moved), Is.True);
            Assert.That(moved.b.x, Is.EqualTo(2));
            Assert.That(moved.c.x, Is.EqualTo(-3));
        }

        [Test]
        public void ParallelDragWithZeroSpanRestoresFlattenedHandles()
        {
            var original = new Bezier4x3(default, new float3(12, 0, 4),
                new float3(-3, 0, 8), new float3(0, 0, 12));
            var moved = new Bezier4x3(new float3(5, 0, 0), new float3(5, 0, 4),
                new float3(5, 0, 8), new float3(5, 0, 12));

            Assert.That(TransformSync.StabilizeHandles(original, ref moved), Is.True);
            Assert.That(moved.b.x, Is.EqualTo(17));
            Assert.That(moved.c.x, Is.EqualTo(2));
            Assert.That(TransformSync.StabilizeHandles(original, ref moved), Is.False);
        }

        [TestCase(0)]
        [TestCase(25)]
        public void UnchangedAndTranslatedCurvesKeepBothHandles(int offset)
        {
            var original = new Bezier4x3(default, new float3(20, 1, 4),
                new float3(21, 2, 8), new float3(1, 3, 12));
            var shift = new float3(offset, -offset, offset);
            var moved = new Bezier4x3(original.a + shift, original.b + shift, original.c + shift, original.d + shift);
            var requested = moved;

            Assert.That(TransformSync.StabilizeHandles(original, ref moved), Is.False);
            Assert.That(moved, Is.EqualTo(requested));
        }

        [TestCase(201, 210)]
        [TestCase(200, 211)]
        public void ExplicitEditOfEitherHandlePreservesBoth(int b, int c)
        {
            var original = new Bezier4x3(default, new float3(20, 1, 4),
                new float3(21, 2, 8), new float3(1, 3, 12));
            var moved = new Bezier4x3(default, new float3(b, 1, 4),
                new float3(c, 2, 8), new float3(10, 3, 12));
            var requested = moved;

            Assert.That(TransformSync.StabilizeHandles(original, ref moved), Is.False);
            Assert.That(moved, Is.EqualTo(requested));
        }

        private static ToolActionCommand Move() => new()
        {
            Revision = 78, AwaitHost = true, EditKind = DirectEditKind.Transform,
            Definitions =
            {
                new() { OriginalNetId = 1, Move = new() { Kind = MovedKind.Node }, ObjectDef = new() { RotW = 1 } }
            },
            References = { new() { NetId = 1, CanonicalKey = "node", Detail = "selection" } },
            AssignedBindings =
            {
                new() { NetId = 2, CanonicalKey = "road" },
                new() { NetId = 3, CanonicalKey = "lamp" },
                new() { NetId = 4, CanonicalKey = "unrelated" }
            },
            Outcome = new EcsOutcome
            {
                Roots = new ulong[] { 1, 2, 3, 4 }, Count = 5,
                Children = new()
                {
                    new() { Id = 3, OwnerId = 2, Prefab = "lamp", Qw = 1 },
                    new() { Id = 5, OwnerId = 2, Prefab = "reused", Qw = 1 }
                }
            }
        };

        [Test]
        public void TransformOmitsOnlyCreatedBindingsCoveredByFinalChildren()
        {
            var cmd = Move();
            cmd.Outcome.CompactTransform(cmd);

            Assert.That(cmd.AssignedBindings.ConvertAll(b => b.NetId), Is.EqualTo(new ulong[] { 2, 4 }));
            Assert.That(cmd.Outcome.Children.ConvertAll(row => row.Id), Is.EqualTo(new ulong[] { 3, 5 }));
            Assert.That(cmd.Outcome.Roots, Is.EqualTo(new ulong[] { 1, 2, 3, 4 }));
            Assert.That(DirectEdits.Validate(cmd), Is.Null);
        }

        [TestCase(DirectEditKind.None)]
        [TestCase(DirectEditKind.Property)]
        public void OtherActionsRetainCreationBindingsForRepair(DirectEditKind kind)
        {
            var cmd = Move();
            cmd.EditKind = kind;
            cmd.Outcome.CompactTransform(cmd);

            Assert.That(cmd.AssignedBindings.ConvertAll(b => b.NetId), Is.EqualTo(new ulong[] { 2, 3, 4 }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TransformWithoutCapturedChildrenCanReplayEveryCreation(bool missingOutcome)
        {
            var cmd = Move();
            if (missingOutcome) cmd.Outcome = null;
            else cmd.Outcome.Children.Clear();
            cmd.Outcome?.CompactTransform(cmd);

            Assert.That(cmd.AssignedBindings.ConvertAll(b => b.NetId), Is.EqualTo(new ulong[] { 2, 3, 4 }));
            Assert.That(DirectEdits.Validate(cmd), Is.Null);
        }
    }
}
