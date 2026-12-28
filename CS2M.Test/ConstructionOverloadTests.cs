using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class ConstructionOverloadTests
    {
        private static ToolActionCommand Edit(uint seq, ulong remove = 0, bool awaitHost = true) => new()
        {
            ActionSeq = seq,
            ToolName = remove == 0 ? "Object Tool" : "Bulldoze Tool",
            AwaitHost = awaitHost,
            Definitions =
            {
                new SerializedToolDefinition
                {
                    Flags = remove == 0 ? 0u : 4u,
                    OriginalNetId = remove,
                    ObjectDef = new ObjectDefinitionDto { PosX = seq }
                }
            }
        };

        private static EntityNetIdBindCommand Receipt(uint seq, ConstructionResult result, long revision = 0)
            => new() { ActionSeq = seq, Result = result, Revision = revision };

        [SetUp, TearDown]
        public void Clear()
        {
            ToolSyncState.RemotePreview = null;
            ToolSyncState.Reset();
        }

        [Test]
        public void FullHostQueueIncludesTheEditInCommitAndKeepsTheNextSlotInOrder()
        {
            const uint limit = ConstructionOutbox.Capacity;
            for (uint seq = 1; seq <= limit; seq++)
                if (!ToolSyncState.TryQueueHost(Edit(seq, seq % 2 == 0 ? seq / 2 : 0)))
                    Assert.Fail($"Early refusal at #{seq}");
            var next = Edit(limit + 1);
            Assert.That(ToolSyncState.TryQueueHost(next), Is.False);
            ToolSyncState.PendingRemoteAction = (ToolActionCommand)ToolSyncState.Incoming.Dequeue();
            Assert.That(ToolSyncState.PendingRemoteAction.ActionSeq, Is.EqualTo(1));
            Assert.That(ToolSyncState.TryQueueHost(next), Is.False);
            ToolSyncState.PendingRemoteAction = null;
            Assert.That(ToolSyncState.TryQueueHost(next), Is.True);
            for (uint seq = 2; seq <= limit + 1; seq++)
                if (((ToolActionCommand)ToolSyncState.Incoming.Dequeue()).ActionSeq != seq)
                    Assert.Fail($"Gap or duplicate at #{seq}");
            Assert.That(ToolSyncState.Incoming, Is.Empty);
        }

        [Test]
        public void MixedReplaysBindingsAndRefusalsHoldTheFullWindowUntilLocalCompletion()
        {
            var box = new ConstructionOutbox();
            var stream = new ConstructionReceiver();
            var delivered = new Queue<ToolActionCommand>();
            const uint limit = ConstructionOutbox.Capacity;
            for (uint seq = 1; seq <= limit; seq++)
                if (!box.Enqueue(Edit(seq, seq % 2 == 0 ? seq : 0, seq % 4 != 3), 0))
                    Assert.Fail($"Early refusal at #{seq}");
            Assert.That(box.Enqueue(Edit(limit + 1, limit + 1), 0), Is.False);
            uint applied = 0;
            long now = 0, revision = 0;
            while (applied < limit)
            {
                box.Pump(now, delivered.Enqueue);
                Assert.That(delivered.Count, Is.EqualTo(ConstructionOutbox.WindowSize));
                foreach (var cmd in delivered)
                {
                    uint seq = cmd.ActionSeq;
                    if (seq % 4 == 1 || seq % 8 == 2)
                    {
                        if (!stream.Accept(++revision) || !box.MarkReceived(seq))
                            Assert.Fail($"Missing replay #{seq}");
                    }
                    else
                    {
                        var receipt = !cmd.AwaitHost ? Receipt(seq, ConstructionResult.Applied, ++revision)
                            : Receipt(seq, seq % 8 == 6 ? ConstructionResult.Rejected : ConstructionResult.AlreadyRemoved);
                        if (!box.AcceptReceipt(receipt, stream, now) || box.AcceptReceipt(receipt, stream, now))
                            Assert.Fail($"Missing or repeated receipt #{seq}");
                    }
                    if (box.AcceptReceipt(Receipt(seq, ConstructionResult.Rejected), stream, now))
                        Assert.Fail($"Stale rejection replaced the decision for #{seq}");
                }
                now += 60000;
                box.Poll(now, _ => Assert.Fail("Sent during a blocked preview"), _ => Assert.Fail("Expired a decision"));
                while (delivered.Count > 0)
                {
                    uint seq = delivered.Dequeue().ActionSeq;
                    if (seq != ++applied || !box.Acknowledge(seq) || box.Acknowledge(seq))
                        Assert.Fail($"Missing or repeated commit at #{seq}");
                }
                for (long rev = stream.AppliedThrough + 1; rev <= revision; rev++) stream.Complete(rev);
                Assert.That(stream.AppliedThrough, Is.EqualTo(revision));
            }
            Assert.That(box.Count, Is.Zero);
            Assert.That(stream.AppliedThrough, Is.EqualTo(limit * 5 / 8));
            Assert.That(box.Enqueue(Edit(limit + 1, limit + 1), now), Is.True);
        }

        [Test]
        public void CapturedBrushReservesTheLastSlotUntilCommitAndCannotBeOvertaken()
        {
            var box = new ConstructionOutbox();
            var brush = Edit(2, awaitHost: false);
            var sent = new List<uint>();
            box.Enqueue(Edit(1), 0);
            Assert.That(box.ReserveLocal(brush), Is.True);
            Assert.That(box.ReserveLocal(Edit(3, awaitHost: false)), Is.False);
            Assert.That(box.Enqueue(Edit(3, 45), 0), Is.True);
            box.Pump(0, cmd => sent.Add(cmd.ActionSeq));
            Assert.That(sent, Is.EqualTo(new uint[] { 1 }));
            Assert.That(box.CommitLocal(Edit(2, awaitHost: false)), Is.False);
            Assert.That(box.CommitLocal(brush), Is.True);
            box.Pump(1, cmd => sent.Add(cmd.ActionSeq));
            Assert.That(sent, Is.EqualTo(new uint[] { 1, 2, 3 }));

            const uint limit = ConstructionOutbox.Capacity;
            for (uint seq = 4; seq < limit; seq++) box.Enqueue(Edit(seq), 0);
            var last = Edit(limit, awaitHost: false);
            Assert.That(box.ReserveLocal(last), Is.True);
            Assert.That(box.Enqueue(Edit(limit + 1, 77), 0), Is.False);
            Assert.That(box.IsAwaitingRemoval(Edit(limit + 1, 77)), Is.False);
            box.Reset();
            Assert.That(box.CommitLocal(last), Is.False);
            Assert.That(box.ReserveLocal(brush), Is.True);
        }

        [Test]
        public void WrongReceiptCannotAdvanceStreamOrCancelAWaitingOrConfirmedEdit()
        {
            var box = new ConstructionOutbox();
            var stream = new ConstructionReceiver();
            box.Enqueue(Edit(1, 41), 0);
            box.Enqueue(Edit(2), 0);
            box.Enqueue(Edit(3, awaitHost: false), 0);
            Assert.That(box.AcceptReceipt(Receipt(3, ConstructionResult.Applied, 1), stream, 0), Is.False);
            box.Pump(0, _ => { });
            Assert.That(box.AcceptReceipt(Receipt(1, ConstructionResult.Applied, 1), stream, 0), Is.False);
            Assert.That(box.AcceptReceipt(Receipt(2, ConstructionResult.AlreadyRemoved), stream, 0), Is.False);
            Assert.That(box.AcceptReceipt(Receipt(2, ConstructionResult.Rejected, 1), stream, 0), Is.False);
            Assert.That(box.MarkReceived(1), Is.True);
            Assert.That(box.AcceptReceipt(Receipt(1, ConstructionResult.AlreadyRemoved), stream, 0), Is.False);
            Assert.That(stream.ReceivedThrough, Is.Zero);
            Assert.That(box.InFlight, Is.EqualTo(3));
            Assert.That(box.AcceptReceipt(Receipt(3, ConstructionResult.Applied, 1), stream, 0), Is.True);
        }

        [Test]
        public void LateReplySurvivesCacheChurnAndPreviewAfterAllRetries()
        {
            var box = new ConstructionOutbox();
            var stream = new ConstructionReceiver();
            var batches = new LocalConstructionBatches<uint>();
            var sent = new List<uint>();
            box.Enqueue(Edit(1, awaitHost: false), 0);
            batches.Add(1, new List<uint> { 42 });
            foreach (long now in new long[] { 0, 2000, 6000, 14000, 30000 })
                box.Poll(now, cmd => sent.Add(cmd.ActionSeq), batches.Expire);
            Assert.That(sent, Is.EqualTo(new uint[] { 1, 1, 1, 1 }));
            Assert.That(box.Count, Is.Zero);
            Assert.That(batches.Count, Is.Zero);
            for (uint seq = 2; seq <= 2 * LocalConstructionBatches<uint>.LateLimit; seq++)
            {
                batches.Add(seq, new List<uint> { seq });
                batches.Expire(seq);
                batches.Take(seq);
            }
            var late = Receipt(1, ConstructionResult.Applied, 1);
            Assert.That(box.AcceptReceipt(late, stream, 30001), Is.True);
            batches.Received(1);
            Assert.That(box.AcceptReceipt(late, stream, 30002), Is.False);
            Assert.That(batches.Count, Is.EqualTo(1));
            for (uint seq = 2; seq <= LocalConstructionBatches<uint>.LateLimit + 2; seq++)
            {
                batches.Add(seq, new List<uint> { seq });
                batches.Expire(seq);
            }
            Assert.That(batches.Take(2), Is.Null);
            Assert.That(batches.Take(3), Is.EqualTo(new uint[] { 3 }));
            Assert.That(batches.Take(1), Is.EqualTo(new uint[] { 42 }));
            Assert.That(batches.Take(1), Is.Null);
            Assert.That(batches.Count, Is.Zero);
        }

        [Test]
        public void MixedReplacementsDoNotCollapseIntoTheSameDemolition()
        {
            var box = new ConstructionOutbox();
            Assert.That(box.Enqueue(Edit(1, 41), 0), Is.True);
            for (uint seq = 2; seq <= 3; seq++)
            {
                var replacement = Edit(seq);
                replacement.Definitions.Add(Edit(seq, 41).Definitions[0]);
                Assert.That(box.Enqueue(replacement, 0), Is.True);
                Assert.That(box.Enqueue(replacement, 0), Is.False);
            }
            Assert.That(box.Enqueue(Edit(4, 41), 0), Is.False);
            Assert.That(box.Count, Is.EqualTo(3));
        }
    }
}
