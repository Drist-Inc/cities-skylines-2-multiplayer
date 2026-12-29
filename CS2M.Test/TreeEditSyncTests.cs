extern alias UnityCore;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Brush = CS2M.Injections.TreeControllerPatches.Brush;
using NativeArrayUnsafeUtility = UnityCore::Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility;
using Allocator = UnityCore::Unity.Collections.Allocator;

namespace CS2M.Test
{
    public class TreeEditSyncTests
    {
        private static ToolActionCommand Request(int count = 1)
        {
            var cmd = new ToolActionCommand
            {
                ToolName = "Test tool", EditKind = DirectEditKind.Tree, AwaitHost = true
            };
            for (ulong id = 1; id <= (ulong)count; id++)
            {
                cmd.References.Add(new EntityNetIdBinding { NetId = id, CanonicalKey = "tree", Detail = "proof" });
                cmd.Definitions.Add(new SerializedToolDefinition
                {
                    OriginalNetId = id,
                    Prefab = new NetPrefabKey("TreePrefab", "Alder"),
                    ObjectDef = new ObjectDefinitionDto { Age = 2, ColorVariationNumber = 43, IsDecoration = true }
                });
            }
            return cmd;
        }

        private static string Rejection(ToolActionCommand cmd) => new ToolReplayGuard().GetRejection(cmd, true);

        [Test]
        public unsafe void RadiusBrushAcceptsAnExactFitAndRejectsTheNextHit()
        {
            // The test runner has no Unity allocator. Borrow a pinned buffer with a guard slot.
            var buffer = new Entity[Brush.Limit + 1];
            fixed (Entity* ptr = buffer)
            {
                var brush = new Brush
                {
                    Radius = 1,
                    Candidates = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<Entity>(
                        ptr, Brush.Limit, Allocator.None)
                };
                for (int i = 1; i <= Brush.Limit; i++)
                    brush.Iterate(default, new Entity { Index = i });

                Assert.That(brush.Count, Is.EqualTo(Brush.Limit));
                Assert.That(brush.Overflowed, Is.False);
                Assert.That(buffer[0].Index, Is.EqualTo(1));
                Assert.That(buffer[Brush.Limit - 1].Index, Is.EqualTo(Brush.Limit));

                brush.Center = new float2(3, 0);
                brush.Iterate(default, new Entity { Index = 42 });
                Assert.That(brush.Overflowed, Is.False);

                brush.Center = default;
                brush.Iterate(default, new Entity { Index = 42 });
                Assert.That(brush.Overflowed, Is.True);
                Assert.That(brush.Intersect(default), Is.False);
                Assert.That(brush.Count, Is.EqualTo(Brush.Limit));
                Assert.That(buffer[Brush.Limit].Index, Is.Zero);
            }
        }

        [TestCase(0f, true)]
        [TestCase(1f, true)]
        [TestCase(2f, true)]
        [TestCase(4f, true)]
        [TestCase(8f, true)]
        [TestCase(16f, true)]
        [TestCase(32f, false)]
        [TestCase(3f, false)]
        [TestCase(1.5f, false)]
        [TestCase(float.NaN, false)]
        public void OnlySelectableTreeStatesCanBeSubmitted(float age, bool allowed)
        {
            var cmd = Request();
            cmd.Definitions[0].ObjectDef.Age = age;
            Assert.That(Rejection(cmd) == null, Is.EqualTo(allowed));
        }

        [Test]
        public void RejectsOversizedSelectionsAndDuplicateTrees()
        {
            Assert.That(Rejection(Request(TreeEditSync.Limit)), Is.Null);
            Assert.That(Rejection(Request(TreeEditSync.Limit + 1)), Is.Not.Null);
            var cmd = Request(2);
            cmd.Definitions[1].OriginalNetId = 1;
            Assert.That(Rejection(cmd), Is.Not.Null);
        }

        [Test]
        public void RequiresProofAndApprovalForEveryTarget()
        {
            var cmd = Request(2);
            cmd.References[1].Detail = null;
            Assert.That(Rejection(cmd), Is.Not.Null);
            cmd = Request(2);
            cmd.Definitions[1].Prefab = null;
            Assert.That(Rejection(cmd), Is.Not.Null);
            cmd = Request(2);
            cmd.AwaitHost = false;
            Assert.That(Rejection(cmd), Is.Not.Null);
        }

        [Test]
        public void CannotMixTreeEditsAndConstruction()
        {
            var cmd = Request(2);
            cmd.Definitions[1].Zoning = new ZoningDto();
            Assert.That(Rejection(cmd), Is.Not.Null);
            cmd = Request(2);
            cmd.Definitions[1].Flags = (uint)Game.Tools.CreationFlags.Delete;
            Assert.That(Rejection(cmd), Is.Not.Null);
            cmd = Request(2);
            cmd.Definitions[1].ObjectDef.PosX = 1e30f;
            Assert.That(Rejection(cmd), Is.Not.Null);
        }
    }
}
