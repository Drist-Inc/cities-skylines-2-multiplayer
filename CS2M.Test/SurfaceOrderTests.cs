using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using NUnit.Framework;
using Unity.Mathematics;

namespace CS2M.Test
{
    [NonParallelizable]
    public class SurfaceOrderTests
    {
        [SetUp, TearDown]
        public void Clear()
        {
            ToolSyncState.RemotePreview = null;
            ToolSyncState.Reset();
        }

        private static ToolActionCommand Stroke(int author, bool zone)
        {
            var p = new float3(12, 8, 24);
            return new ToolActionCommand
            {
                ActionSeq = 1, SenderId = author, BaseRevision = 0, AwaitHost = true,
                Definitions =
                {
                    zone ? ZoneCapture.Row(new NetPrefabKey("ZonePrefab", "Residential"), p, p, author == 1) :
                        new SerializedToolDefinition
                        {
                            Prefab = new NetPrefabKey("BrushPrefab", "Default"),
                            BrushDef = new BrushDefinitionDto
                            {
                                ToolPrefab = new NetPrefabKey("TerraformingPrefab", author == 1 ? "Level" : "Shift"),
                                LineAx = p.x, LineAz = p.z, LineBx = p.x, LineBz = p.z, Size = 80, Strength = 0.5f, Time = 0.1f
                            }
                        }
                }
            };
        }

        [TestCase(true)]
        [TestCase(false)]
        public void HostRefusesSpeculativeSurfaceEdits(bool zone)
        {
            var cmd = Stroke(1, zone);
            cmd.AwaitHost = false;
            Assert.That(ToolSyncState.Guard.GetRejection(cmd, true), Does.Contain("host confirmation"));
        }

        [TestCase(true, 0, 1)]
        [TestCase(true, 1, 0)]
        [TestCase(false, 0, 1)]
        [TestCase(false, 1, 0)]
        public void SameStartingRevisionAndPositionReplayInHostOrderIncludingTheAuthor(bool zone, int first, int second)
        {
            var journal = new ConstructionJournal();
            var receiver = new ConstructionReceiver();
            Assert.That(ToolSyncState.TryQueueHost(Stroke(first, zone)), Is.True);
            Assert.That(ToolSyncState.TryQueueHost(Stroke(second, zone)), Is.True);
            foreach (int author in new[] { first, second })
            {
                var cmd = (ToolActionCommand)ToolSyncState.Incoming.Dequeue();
                Assert.That(cmd.SenderId, Is.EqualTo(author));
                Assert.That(ToolSyncState.Guard.GetRejection(cmd, true), Is.Null);
                Assert.That(journal.CheckTargets(cmd, _ => false, out _), Is.EqualTo(ConstructionResult.Applied));
                var entry = journal.Append(cmd, packet => new[] { (byte)((ToolActionCommand)packet).Revision });
                Assert.That(entry.ForPlayer(1, 0), Is.SameAs(entry.Action));
                Assert.That(receiver.Accept(entry.Revision), Is.True);
                receiver.Complete(entry.Revision);
                if (author == 1)
                {
                    Assert.That(journal.TryGetReceipt(1, cmd.ActionSeq, out var duplicate), Is.True);
                    Assert.That(duplicate, Is.SameAs(entry.Action));
                    Assert.That(receiver.Accept(entry.Revision), Is.False);
                }
            }
            Assert.That(receiver.AppliedThrough, Is.EqualTo(2));
            Assert.That(receiver.FailedRevision, Is.Zero);
        }

        [Test]
        public void ContinuousBrushGetsItsReleaseFrameAndCannotInterruptARemotePreview()
        {
            var cmd = Stroke(1, false);
            ToolSyncState.TryQueueHost(cmd);
            for (int i = 0; i < 10; ++i)
                Assert.That(ToolSyncState.ReserveRemoteFrame(true, true, drawing: true), Is.False);
            Assert.That(ToolSyncState.ReserveRemoteFrame(true, true, drawing: false), Is.True);
            ToolSyncState.RemotePreview = cmd;
            Assert.That(ToolSyncState.ReserveRemoteFrame(true, true, drawing: true), Is.True);
        }
    }
}
