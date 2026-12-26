using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    // Scripted PostTool observations only. One observation per frame, a valid target,
    // no binding repair and an action that requires Temp. No ECS or network simulation.
    public class ToolPreviewTimingTests
    {
        // 3ce5b60, ToolSyncSystem.cs lines 787-835. Once ClearTool has run, the
        // next occupied frame fails. After Spawn, absence of Temp is checked first.
        private static PreviewStep Observe130(bool cleared, bool spawned, bool occupied, bool ready, bool error)
        {
            if (spawned)
            {
                if (!ready) return PreviewStep.Missing;
                return error ? PreviewStep.Error : PreviewStep.Apply;
            }
            if (!occupied) return PreviewStep.Spawn;
            return cleared ? PreviewStep.Blocked : PreviewStep.Clear;
        }

        // Null selects the legacy model. Both implementations see the same inputs.
        // Cleanup is relative to ClearTool at frame 0. A zero delay skips ClearTool.
        // The second delay starts when that implementation actually issues Spawn.
        private static (PreviewStep Decision, int Frame) Run(ToolPreviewGate gate, ToolActionCommand cmd,
            int cleanup, int preview, int errorAfterSpawn = -1, int start = 0)
        {
            bool cleared = false;
            int spawnedAt = -1;
            for (int frame = 0; frame <= 8; frame++)
            {
                bool occupied = frame < cleanup;
                bool spawned = spawnedAt >= 0;
                bool ready = spawned && frame - spawnedAt >= preview;
                bool error = spawned && frame - spawnedAt == errorAfterSpawn;
                PreviewStep step = gate == null
                    ? Observe130(cleared, spawned, occupied, ready, error)
                    : spawned
                        ? gate.Result(cmd, 1, start + frame, ready, error)
                        : gate.Prepare(cmd, 1, start + frame, occupied);
                switch (step)
                {
                    case PreviewStep.Clear:
                        Assert.That(cleared || spawned, Is.False, "Clear must be issued at most once before Spawn");
                        cleared = true;
                        break;
                    case PreviewStep.Spawn:
                        Assert.That(spawned || occupied, Is.False, "Spawn requires a free tool and no prior Spawn");
                        spawnedAt = frame;
                        break;
                    case PreviewStep.Wait:
                        break;
                    default:
                        if (step == PreviewStep.Apply)
                            Assert.That(ready && !error, Is.True, "Cannot apply an absent or rejected preview");
                        return (step, frame);
                }
            }
            throw new AssertionException("Preview did not terminate within the scripted frame range");
        }

        [Test]
        public void DelayedCleanupAndPreviewMatrix()
        {
            int oldApplied = 0, currentApplied = 0;
            TestContext.Out.WriteLine("Синтетика Temp. Кадр 0 запускает очистку. Кадры превью считаются от создания определений.");
            for (int cleanup = 1; cleanup <= 4; cleanup++)
            for (int preview = 1; preview <= 4; preview++)
            {
                var cmd = new ToolActionCommand();
                var old = Run(null, cmd, cleanup, preview);
                var current = Run(new ToolPreviewGate(), cmd, cleanup, preview);
                TestContext.Out.WriteLine($"Очистка={cleanup} превью={preview} | 1.3.0 {old.Decision} кадр {old.Frame} | main {current.Decision} кадр {current.Frame}");

                Assert.That(old.Decision, Is.EqualTo(cleanup > 1 ? PreviewStep.Blocked :
                    preview > 1 ? PreviewStep.Missing : PreviewStep.Apply));
                Assert.That(old.Frame, Is.EqualTo(cleanup > 1 ? 1 : 2));
                Assert.That(current.Decision, Is.EqualTo(cleanup > 3 ? PreviewStep.Blocked :
                    preview > 3 ? PreviewStep.Missing : PreviewStep.Apply));
                Assert.That(current.Frame, Is.EqualTo(cleanup > 3 ? 3 : cleanup + System.Math.Min(preview, 3)));
                if (old.Decision == PreviewStep.Apply) oldApplied++;
                if (current.Decision == PreviewStep.Apply) currentApplied++;
            }
            Assert.That(oldApplied, Is.EqualTo(1));
            Assert.That(currentApplied, Is.EqualTo(9));
            TestContext.Out.WriteLine($"Решение Apply в заданной матрице | 1.3.0 {oldApplied}/16 | main {currentApplied}/16");
        }

        [TestCase(0)]
        [TestCase(1)]
        public void SixtyReadyPreviewsHaveIdenticalApplyFrames(int cleanup)
        {
            var gate = new ToolPreviewGate();
            int start = 0;
            for (int i = 1; i <= 60; i++)
            {
                var cmd = new ToolActionCommand { ActionSeq = (uint)i };
                var old = Run(null, cmd, cleanup, 1, start: start);
                var current = Run(gate, cmd, cleanup, 1, start: start);
                Assert.That(current.Decision, Is.EqualTo(PreviewStep.Apply));
                Assert.That(current.Frame, Is.EqualTo(cleanup + 1));
                Assert.That(current, Is.EqualTo(old));
                start += current.Frame + 1;
                Assert.That(gate.Result(cmd, 1, start, true, false), Is.EqualTo(PreviewStep.Stale));
                gate.Reset();
            }
            TestContext.Out.WriteLine($"Очистка={cleanup} превью=1 | обе версии 60/60 Apply на кадре {cleanup + 1} от начала действия | повторных Apply в main нет");
        }

        [TestCase(1)]
        [TestCase(3)]
        public void ExplicitGameErrorAtFirstCheckNeverApplies(int preview)
        {
            var cmd = new ToolActionCommand();
            var old = Run(null, cmd, 0, preview, errorAfterSpawn: 1);
            var current = Run(new ToolPreviewGate(), cmd, 0, preview, errorAfterSpawn: 1);
            Assert.That(old.Decision, Is.EqualTo(preview == 1 ? PreviewStep.Error : PreviewStep.Missing));
            Assert.That(old.Frame, Is.EqualTo(1));
            Assert.That(current.Decision, Is.EqualTo(PreviewStep.Error));
            Assert.That(current.Frame, Is.EqualTo(1));
            TestContext.Out.WriteLine($"Сигнал ошибки на кадре 1, превью={preview} | 1.3.0 {old.Decision} | main {current.Decision} | обе версии остановились на кадре 1");
        }

        [Test]
        public void SessionChangeWhileWaitingCannotApplyThePreviousPreview()
        {
            var gate = new ToolPreviewGate();
            var previous = new ToolActionCommand { ActionSeq = 1 };
            var next = new ToolActionCommand { ActionSeq = 1 };
            Assert.That(gate.Prepare(previous, 1, 0, false), Is.EqualTo(PreviewStep.Spawn));
            Assert.That(gate.Result(previous, 1, 1, false, false), Is.EqualTo(PreviewStep.Wait));
            Assert.That(gate.Result(previous, 2, 2, true, false), Is.EqualTo(PreviewStep.Stale));
            gate.Reset();
            Assert.That(gate.Prepare(next, 2, 3, false), Is.EqualTo(PreviewStep.Spawn));
            Assert.That(gate.Result(previous, 2, 4, true, false), Is.EqualTo(PreviewStep.Stale));
            Assert.That(gate.Result(next, 2, 4, true, false), Is.EqualTo(PreviewStep.Apply));
            TestContext.Out.WriteLine("Смена сессии в main | запоздалое превью Stale | новое действие с тем же номером Apply");
        }
    }
}
