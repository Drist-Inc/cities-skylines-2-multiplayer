using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ConstructionWindowTests
    {
        private static ToolActionCommand Request(uint seq, ulong remove = 0) => new()
        {
            ActionSeq = seq,
            AwaitHost = true,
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

        [Test]
        public void TenThousandEditsDrainInOrderWithAWindowAndBackpressure()
        {
            var box = new ConstructionOutbox();
            var delivered = new Queue<uint>();
            uint next = 1, sent = 0, applied = 0;
            const uint total = 10000;
            long now = 0;
            bool hitLimit = false;
            void Send(ToolActionCommand action)
            {
                if (action.ActionSeq != ++sent) Assert.Fail($"Unexpected sequence #{action.ActionSeq}, expected {sent}");
                delivered.Enqueue(action.ActionSeq);
            }
            while (applied < total)
            {
                while (next <= total && box.CanQueue)
                {
                    if (!box.Enqueue(Request(next, next % 2 == 0 ? next : 0u), now))
                        Assert.Fail($"Dropped #{next} below capacity");
                    next++;
                }
                if (!box.CanQueue && !hitLimit)
                {
                    Assert.That(box.Count, Is.EqualTo(4096));
                    Assert.That(box.Enqueue(Request(next), now), Is.False);
                    hitLimit = true;
                }
                box.Poll(now, Send, id => Assert.Fail($"Unsent or acknowledged request #{id} expired"));
                Assert.That(box.InFlight, Is.InRange(1, 16));
                Assert.That(box.InFlight, Is.EqualTo(delivered.Count));
                Assert.That(box.Count, Is.EqualTo(next - 1 - applied));
                // Receiving authoritative edits alone must not open another window.
                foreach (uint seq in delivered)
                    if (!box.MarkReceived(seq)) Assert.Fail($"Missing pending edit #{seq}");
                now += 60000;
                box.Poll(now, _ => Assert.Fail("Sent before local apply"), _ => Assert.Fail("Unexpected expiration"));
                while (delivered.Count > 0)
                {
                    uint seq = delivered.Dequeue();
                    if (seq != ++applied || !box.Acknowledge(seq)) Assert.Fail($"Gap at #{seq}");
                }
            }
            Assert.That(hitLimit, Is.True);
            Assert.That(sent, Is.EqualTo(total));
            Assert.That(applied, Is.EqualTo(total));
            Assert.That(box.Count, Is.Zero);
            Assert.That(box.InFlight, Is.Zero);
        }

        [Test]
        public void QueuedEditCannotExpireOrReceiveAnEarlyDecisionAndGetsItsOwnRetryTimer()
        {
            var box = new ConstructionOutbox();
            for (uint seq = 1; seq <= 17; seq++) box.Enqueue(Request(seq), 0);
            var sent = new List<uint>();
            var expired = new List<uint>();
            void Send(ToolActionCommand action) => sent.Add(action.ActionSeq);
            box.Pump(0, Send);
            Assert.That(sent, Has.Count.EqualTo(16));
            Assert.That(box.MarkReceived(17), Is.False);
            Assert.That(box.Acknowledge(17), Is.False);
            Assert.That(box.Reject(17, 100, "stale"), Is.False);
            for (uint seq = 1; seq <= 16; seq++) box.MarkReceived(seq);
            box.Poll(60000, Send, expired.Add);
            Assert.That(sent, Has.Count.EqualTo(16));
            box.Acknowledge(8);
            box.Poll(60001, Send, expired.Add);
            Assert.That(sent[16], Is.EqualTo(17));
            box.Poll(62000, Send, expired.Add);
            Assert.That(sent, Has.Count.EqualTo(17));
            box.Poll(62001, Send, expired.Add);
            Assert.That(sent, Has.Count.EqualTo(18));
            Assert.That(sent[17], Is.EqualTo(17));
            Assert.That(expired, Is.Empty);
            Assert.That(box.InFlight, Is.EqualTo(16));
        }

        [Test]
        public void DuplicateSuppressionCoversWaitingAndReceivedRequestsUntilReset()
        {
            var box = new ConstructionOutbox();
            for (uint seq = 1; seq <= 17; seq++) box.Enqueue(Request(seq, seq), 0);
            box.Pump(0, _ => { });
            box.MarkReceived(1);
            Assert.That(box.Enqueue(Request(18, 1), 0), Is.False);
            Assert.That(box.Enqueue(Request(18, 17), 0), Is.False);
            Assert.That(box.Enqueue(Request(17, 18), 0), Is.False);
            Assert.That(box.Reject(2, 0, "busy"), Is.True);
            Assert.That(box.Enqueue(Request(18, 2), 1), Is.False);
            box.Reset();
            Assert.That(box.CanQueue, Is.True);
            Assert.That(box.Count, Is.Zero);
            Assert.That(box.InFlight, Is.Zero);
            box.Poll(60000, _ => Assert.Fail("Sent old edit"), _ => Assert.Fail("Expired old edit"));
            Assert.That(box.Enqueue(Request(1, 1), 1), Is.True);
            Assert.That(box.Enqueue(Request(2, 2), 1), Is.True);
            Assert.That(box.Enqueue(Request(17, 17), 1), Is.True);
        }

        [Test]
        public void LateBindingReceiptAfterLastRetryStillResolvesExactlyOnce()
        {
            var batches = new LocalConstructionBatches<int>();
            var box = new ConstructionOutbox();
            var action = Request(1);
            action.AwaitHost = false;
            var created = new List<int> { 125, 126 };
            batches.Add(1, created);
            Assert.That(box.Enqueue(action, 0), Is.True);
            foreach (long ms in new long[] { 0, 2000, 6000, 14000, 30000 })
                box.Poll(ms, _ => { }, batches.Expire);
            Assert.That(box.Count, Is.Zero);
            Assert.That(batches.Count, Is.Zero, "A timeout must not block world comparison");
            Assert.That(batches.Take(1), Is.SameAs(created));
            Assert.That(batches.Take(1), Is.Null);
        }

        [Test]
        public void LateBindingCacheIsBoundedAndNeverCrossesSnapshots()
        {
            var batches = new LocalConstructionBatches<int>();
            for (uint seq = 1; seq <= 300; seq++)
            {
                batches.Add(seq, new List<int>());
                batches.Expire(seq);
            }
            Assert.That(batches.Take(1), Is.Null);
            Assert.That(batches.Take(300), Is.Empty);
            batches.Add(301, new List<int>(new int[12000]));
            batches.Expire(301);
            batches.Add(302, new List<int>(new int[12000]));
            batches.Expire(302);
            Assert.That(batches.Take(301), Is.Null);
            batches.Add(303, new List<int>());
            batches.Clear();
            Assert.That(batches.Take(302), Is.Null);
            Assert.That(batches.Take(303), Is.Null);
            Assert.That(batches.Count, Is.Zero);
        }

        [Test]
        public void ThrowingTransportDoesNotLoseOrReorderTheHead()
        {
            var box = new ConstructionOutbox();
            box.Enqueue(Request(3), 0);
            box.Enqueue(Request(7), 0);
            Assert.Throws<InvalidOperationException>(() =>
                box.Pump(0, _ => throw new InvalidOperationException("test failure")));
            Assert.That(box.InFlight, Is.Zero);
            Assert.That(box.Count, Is.EqualTo(2));
            var sent = new List<uint>();
            box.Pump(1, action => sent.Add(action.ActionSeq));
            Assert.That(sent, Is.EqualTo(new uint[] { 3, 7 }));
        }
    }
}
