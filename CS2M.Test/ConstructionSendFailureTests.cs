using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class ConstructionSendFailureTests
    {
        private static ToolActionCommand Edit(uint seq, bool awaitHost = true) =>
            new() { ActionSeq = seq, AwaitHost = awaitHost };

        [Test]
        public void PermanentFailureExpiresOnceWithoutStarvingOlderSendsOrReorderingNewOnes()
        {
            var warnings = new List<string>();
            var box = new ConstructionOutbox(warnings.Add);
            var sent = new List<uint>();
            var expired = new List<uint>();
            box.Track(Edit(1), 0);
            var blocked = Edit(2);
            blocked.Definitions.Add(new SerializedToolDefinition { OriginalNetId = 41 });
            box.Enqueue(blocked, 0);
            box.Enqueue(Edit(3), 0);
            void Send(ToolActionCommand cmd)
            {
                sent.Add(cmd.ActionSeq);
                if (cmd == blocked) throw new InvalidOperationException("serialization failed");
            }

            foreach (long time in new long[] { 2000, 2001, 3999, 4000, 6000, 8000, 14000, 16000, 30000, 31999 })
                box.Poll(time, Send, expired.Add);

            Assert.That(sent, Is.EqualTo(new uint[] { 2, 1, 2, 1, 2, 1, 2 }));
            Assert.That(expired, Is.EqualTo(new uint[] { 1 }));
            Assert.That(warnings, Has.Count.EqualTo(4));
            Assert.That(warnings[0], Does.Contain("#2").And.Contain("serialization failed"));
            Assert.That(warnings[3], Does.Contain("4/4"));
            Assert.That(box.Count, Is.EqualTo(2));
            box.Poll(32000, Send, expired.Add);
            Assert.That(box.Count, Is.EqualTo(1));
            box.Poll(32001, Send, expired.Add);
            Assert.That(expired, Is.EqualTo(new uint[] { 1, 2 }));
            Assert.That(sent[sent.Count - 1], Is.EqualTo(3));
            Assert.That(box.Count, Is.EqualTo(1));
            Assert.That(box.InFlight, Is.EqualTo(1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReceiptAfterTransportExceptionStopsRetriesAndRetainsItsWindowSlot(bool awaitHost)
        {
            var warnings = new List<string>();
            var box = new ConstructionOutbox(warnings.Add);
            var sent = new List<uint>();
            var expired = new List<uint>();
            box.Enqueue(Edit(1, awaitHost), 0);
            for (uint seq = 2; seq <= ConstructionOutbox.WindowSize + 1; ++seq)
                box.Enqueue(Edit(seq), 0);
            box.Poll(0, _ => throw new InvalidOperationException("after dispatch"), expired.Add);
            Assert.That(box.InFlight, Is.Zero);
            var stream = new ConstructionReceiver();
            bool Receive() => awaitHost ? box.MarkReceived(1) : box.AcceptReceipt(
                new EntityNetIdBindCommand { ActionSeq = 1, Revision = 1, Result = ConstructionResult.Applied },
                stream, 1);
            Assert.That(Receive(), Is.True);
            Assert.That(Receive(), Is.False);
            box.Poll(30000, command => sent.Add(command.ActionSeq), expired.Add);
            Assert.That(sent, Has.Count.EqualTo(ConstructionOutbox.WindowSize - 1));
            Assert.That(sent[0], Is.EqualTo(2));
            Assert.That(box.InFlight, Is.EqualTo(ConstructionOutbox.WindowSize));
            Assert.That(box.Acknowledge(1), Is.True);
            box.Poll(30001, command => sent.Add(command.ActionSeq), expired.Add);
            Assert.That(sent[sent.Count - 1], Is.EqualTo(ConstructionOutbox.WindowSize + 1));
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(expired, Is.Empty);
        }

        [Test]
        public void DirectFailureFallsBackToTimedRetriesWithoutBypassingTheHead()
        {
            var warnings = new List<string>();
            var box = new ConstructionOutbox(warnings.Add);
            var sent = new List<uint>();
            var expired = new List<uint>();
            box.Enqueue(Edit(4), 0);
            box.Enqueue(Edit(5), 0);
            Assert.Throws<InvalidOperationException>(() =>
                box.Pump(10, _ => throw new InvalidOperationException("first send")));
            box.Poll(2009, cmd => sent.Add(cmd.ActionSeq), expired.Add);
            Assert.That(sent, Is.Empty);
            box.Poll(2010, cmd => sent.Add(cmd.ActionSeq), expired.Add);
            box.Poll(2011, cmd => sent.Add(cmd.ActionSeq), expired.Add);
            Assert.That(sent, Is.EqualTo(new uint[] { 4, 5 }));
            Assert.That(warnings, Is.Empty);
            Assert.That(expired, Is.Empty);
        }

        [Test]
        public void ResetDuringARetryCannotBlockANewSessionUsingTheSameSequence()
        {
            var warnings = new List<string>();
            var box = new ConstructionOutbox(warnings.Add);
            var expired = new List<uint>();
            var replacement = Edit(7);
            box.Enqueue(Edit(7), 0);
            box.Poll(0, _ => throw new InvalidOperationException("old send"), expired.Add);
            box.Poll(2000, _ =>
            {
                box.Reset();
                box.Enqueue(replacement, 2000);
                throw new InvalidOperationException("old retry");
            }, expired.Add);
            var sent = new List<ToolActionCommand>();
            box.Poll(2001, sent.Add, expired.Add);
            Assert.That(sent, Is.EqualTo(new[] { replacement }));
            Assert.That(box.InFlight, Is.EqualTo(1));
            Assert.That(expired, Is.Empty);
        }
    }
}
