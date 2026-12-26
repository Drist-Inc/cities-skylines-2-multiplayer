using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ToolPreviewGateTests
    {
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
