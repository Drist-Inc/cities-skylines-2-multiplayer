using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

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
