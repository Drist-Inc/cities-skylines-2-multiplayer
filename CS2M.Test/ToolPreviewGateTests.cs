using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using Game.Tools;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ToolPreviewGateTests
    {
        [Test]
        public void ModPreviewRequiresTheSameLocalToolFrameAndSession()
        {
            var tool = new object();
            var sample = new LocalToolSample(tool, 12, 4);
            Assert.That(sample.Owns(tool, 12, 4), Is.True);
            Assert.That(sample.Owns(tool, 13, 4), Is.False);
            Assert.That(sample.Owns(tool, 12, 5), Is.False);
            Assert.That(sample.Owns(new object(), 12, 4), Is.False);
            Assert.That(default(LocalToolSample).Owns(tool, 12, 4), Is.False);
        }

        [Test]
        public void ModPreviewDistinguishesEditsFromIncidentalSelections()
        {
            Assert.That(LocalToolSample.Visible(TempFlags.Create, false, false, false), Is.True);
            Assert.That(LocalToolSample.Visible(TempFlags.Upgrade, true, false, false), Is.True);
            Assert.That(LocalToolSample.Visible(TempFlags.Modify, true, false, false), Is.True);
            Assert.That(LocalToolSample.Visible(TempFlags.Select, true, false, true), Is.True);
            Assert.That(LocalToolSample.Visible(TempFlags.Select, true, false, false), Is.False);
            Assert.That(LocalToolSample.Visible(TempFlags.Regenerate, true, false, true), Is.False);
            Assert.That(LocalToolSample.Visible(TempFlags.Cancel, true, true, false), Is.True);
            Assert.That(LocalToolSample.Visible(TempFlags.Cancel, true, false, true), Is.False);
        }

        [Test]
        public void ModDeletionIsExplicitAndNeverAlsoAPlacement()
        {
            Assert.That(DemolitionPreviewFilter.Visible(TempFlags.Select, true), Is.False);
            Assert.That(DemolitionPreviewFilter.Visible(TempFlags.Delete, true), Is.True);
            Assert.That(LocalToolSample.Visible(TempFlags.Delete | TempFlags.Modify, true, false, false), Is.False);
            foreach (var excluded in new[] { TempFlags.SubDetail, TempFlags.Hidden, TempFlags.Duplicate, TempFlags.Cancel })
            {
                Assert.That(DemolitionPreviewFilter.Visible(TempFlags.Delete | excluded, true), Is.False);
                Assert.That(LocalToolSample.Visible(TempFlags.Create | excluded, false, false, false), Is.False);
            }
            Assert.That(DemolitionPreviewFilter.Visible(TempFlags.Delete | TempFlags.SubDetail, false), Is.True);
        }

        [Test]
        public void FastPathKeepsNextFrameApplyAndNeverIssuesASecondSpawnOrApply()
        {
            var gate = new ToolPreviewGate();
            var cmd = new ToolActionCommand();
            Assert.That(gate.Prepare(cmd, 1, 10, false), Is.EqualTo(PreviewStep.Spawn));
            Assert.That(gate.Prepare(cmd, 1, 10, false), Is.EqualTo(PreviewStep.Stale));
            Assert.That(gate.Result(cmd, 1, 10, true, false), Is.EqualTo(PreviewStep.Wait));
            Assert.That(gate.Result(cmd, 1, 11, true, false), Is.EqualTo(PreviewStep.Apply));
            Assert.That(gate.Result(cmd, 1, 12, true, false), Is.EqualTo(PreviewStep.Stale));
            Assert.That(gate.Prepare(cmd, 1, 12, false), Is.EqualTo(PreviewStep.Stale));
        }

        [Test]
        public void SlowCleanupAndLateTempEachGetTheirOwnFrameWindow()
        {
            var gate = new ToolPreviewGate();
            int now = 0;
            for (int i = 0; i < 60; i++)
            {
                var cmd = new ToolActionCommand
                {
                    ToolName = i % 2 == 0 ? "Bulldoze Tool" : "Net Tool",
                    ActionSeq = (uint)(i + 1)
                };
                Assert.That(gate.Prepare(cmd, 4, now, true), Is.EqualTo(PreviewStep.Clear));
                for (int age = 1; age < ToolPreviewGate.MaxFrames; age++)
                    Assert.That(gate.Prepare(cmd, 4, ++now, true), Is.EqualTo(PreviewStep.Wait));
                Assert.That(gate.Prepare(cmd, 4, ++now, false), Is.EqualTo(PreviewStep.Spawn));
                for (int age = 1; age < ToolPreviewGate.MaxFrames; age++)
                    Assert.That(gate.Result(cmd, 4, ++now, false, false), Is.EqualTo(PreviewStep.Wait));
                Assert.That(gate.Result(cmd, 4, ++now, true, false), Is.EqualTo(PreviewStep.Apply));
                now++;
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExplicitGameErrorEndsTheWaitImmediately(bool ready)
        {
            var gate = new ToolPreviewGate();
            var cmd = new ToolActionCommand();
            gate.Prepare(cmd, 1, 30, false);
            Assert.That(gate.Result(cmd, 1, 31, ready, true), Is.EqualTo(PreviewStep.Error));
            Assert.That(gate.Result(cmd, 1, 32, true, false), Is.EqualTo(PreviewStep.Stale));
        }

        [Test]
        public void StuckPreviewExpiresByFrameDespiteRepeatedPollsAndFrameCounterWrap()
        {
            var gate = new ToolPreviewGate();
            var cmd = new ToolActionCommand();
            const int start = int.MaxValue - 1;
            int deadline = unchecked(start + ToolPreviewGate.MaxFrames);
            gate.Prepare(cmd, 1, start, true);
            for (int i = 0; i < 20; i++)
                Assert.That(gate.Prepare(cmd, 1, start + 1, true), Is.EqualTo(PreviewStep.Wait));
            Assert.That(gate.Prepare(cmd, 1, deadline, true), Is.EqualTo(PreviewStep.Blocked));
            Assert.That(gate.Prepare(cmd, 1, deadline + 1, false), Is.EqualTo(PreviewStep.Stale));
            gate.Reset();
            gate.Prepare(cmd, 1, start, false);
            for (int i = 0; i < 20; i++)
                Assert.That(gate.Result(cmd, 1, start + 1, false, false), Is.EqualTo(PreviewStep.Wait));
            Assert.That(gate.Result(cmd, 1, deadline, false, false), Is.EqualTo(PreviewStep.Missing));
            Assert.That(gate.Result(cmd, 1, deadline + 1, true, false), Is.EqualTo(PreviewStep.Stale));
        }

        [Test]
        public void ActionReferenceAndSessionOwnThePreviewEvenIfSequenceNumbersMatch()
        {
            var gate = new ToolPreviewGate();
            var first = new ToolActionCommand { ActionSeq = 1 };
            var second = new ToolActionCommand { ActionSeq = 1 };
            gate.Prepare(first, 1, 10, true);
            Assert.That(gate.Prepare(second, 1, 13, true), Is.EqualTo(PreviewStep.Clear));
            Assert.That(gate.Prepare(second, 1, 14, false), Is.EqualTo(PreviewStep.Spawn));
            Assert.That(gate.Result(first, 1, 15, true, false), Is.EqualTo(PreviewStep.Stale));
            Assert.That(gate.Result(second, 2, 15, true, false), Is.EqualTo(PreviewStep.Stale));
            gate.Reset();
            Assert.That(gate.Result(second, 1, 15, true, false), Is.EqualTo(PreviewStep.Stale));
            Assert.That(gate.Prepare(second, 2, 15, false), Is.EqualTo(PreviewStep.Spawn));
        }
    }
}
