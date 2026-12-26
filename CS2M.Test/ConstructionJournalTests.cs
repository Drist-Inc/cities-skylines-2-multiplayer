extern alias MsgPack;
using System;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ConstructionJournalTests
    {
        private static ToolActionCommand Edit(int author, uint seq) => new()
        {
            SenderId = author,
            ActionSeq = seq,
            ToolName = "Net Tool",
            AssignedBindings = { new EntityNetIdBinding { NetId = 123, CanonicalKey = "Node|Alley" } }
        };

        // Fixed-size packets make the journal's byte budget deterministic.
        private static byte[] EncodeRevision(CommandBase command) => BitConverter.GetBytes(
            command is ToolActionCommand edit ? edit.Revision : ((EntityNetIdBindCommand)command).Revision);

        [Test]
        public void AssignsGlobalRevisionsAndSerializesTheAuthorsBindingReceipt()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            byte[] Encode(CommandBase command) => MessagePackSerializer.Serialize(command, model);
            var journal = new ConstructionJournal();
            var host = journal.Append(Edit(0, 7), Encode);
            var guest = Edit(2, 7);
            guest.Revision = 700;
            var entry = journal.Append(guest, Encode);

            Assert.That(host.Revision, Is.EqualTo(1));
            Assert.That(host.Receipt, Is.Null);
            Assert.That(journal.Revision, Is.EqualTo(2));
            Assert.That(entry.Revision, Is.EqualTo(journal.Revision));
            Assert.That(entry.ActionSeq, Is.EqualTo(guest.ActionSeq));
            Assert.That(entry.Author, Is.EqualTo(2));
            var edit = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(entry.Action, model);
            var receipt = (EntityNetIdBindCommand)MessagePackSerializer.Deserialize<CommandBase>(entry.Receipt, model);
            Assert.That(edit.Revision, Is.EqualTo(2));
            Assert.That(edit.SenderId, Is.EqualTo(2));
            Assert.That(receipt.Revision, Is.EqualTo(edit.Revision));
            Assert.That(receipt.ActionSeq, Is.EqualTo(guest.ActionSeq));
            Assert.That(receipt.Bindings, Has.Count.EqualTo(1));
            Assert.That(receipt.Bindings[0].NetId, Is.EqualTo(123UL));
            Assert.That(receipt.Bindings[0].CanonicalKey, Is.EqualTo("Node|Alley"));
        }

        [Test]
        public void ReplaysFullActionsThroughReloadBoundaryAndReceiptsOnlyForNewOwnEdits()
        {
            var journal = new ConstructionJournal();
            var before = journal.Append(Edit(1, 10), EncodeRevision);
            var other = journal.Append(Edit(2, 10), EncodeRevision);
            var after = journal.Append(Edit(1, 11), EncodeRevision);
            var sent = new List<byte[]>();

            Assert.That(journal.TryReplay(0, 1, before.Revision, sent.Add), Is.True);
            Assert.That(sent, Has.Count.EqualTo(3));
            Assert.That(sent[0], Is.SameAs(before.Action));
            Assert.That(sent[1], Is.SameAs(other.Action));
            Assert.That(sent[2], Is.SameAs(after.Receipt));
        }

        [Test]
        public void DuplicateRequestsFindOnlyTheOriginalAuthorsReceiptWithoutAdvancingRevision()
        {
            var journal = new ConstructionJournal();
            var first = journal.Append(Edit(1, 9), EncodeRevision);
            var second = journal.Append(Edit(2, 9), EncodeRevision);
            journal.Append(Edit(0, 9), EncodeRevision);

            Assert.That(journal.TryGetReceipt(1, 9, out byte[] a), Is.True);
            Assert.That(a, Is.SameAs(first.Receipt));
            Assert.That(journal.TryGetReceipt(2, 9, out byte[] b), Is.True);
            Assert.That(b, Is.SameAs(second.Receipt));
            Assert.That(journal.TryGetReceipt(1, 10, out _), Is.False);
            Assert.That(journal.TryGetReceipt(0, 9, out _), Is.False);
            Assert.That(journal.Revision, Is.EqualTo(3));
        }

        [Test]
        public void ReplayingAMiddleGapDeliversEveryRevisionExactlyOnce()
        {
            var journal = new ConstructionJournal();
            var receiver = new ConstructionReceiver();
            var applied = new List<long>();
            void Receive(byte[] packet)
            {
                long revision = BitConverter.ToInt64(packet, 0);
                if (receiver.Accept(revision)) applied.Add(revision);
            }

            var first = journal.Append(Edit(0, 1), EncodeRevision);
            var lost = journal.Append(Edit(1, 1), EncodeRevision);
            var third = journal.Append(Edit(2, 1), EncodeRevision);
            Receive(first.Action);
            Receive(first.Action);
            Receive(third.Action);
            Assert.That(receiver.ReceivedThrough, Is.EqualTo(1));
            Assert.That(receiver.HasGap, Is.True);
            Assert.That(receiver.ShouldRequest(100), Is.True);
            Assert.That(journal.TryReplay(receiver.ReceivedThrough, 1, 0, Receive), Is.True);
            Receive(lost.Receipt);
            Receive(third.Action);
            Assert.That(applied, Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(receiver.HasGap, Is.False);
            Assert.That(receiver.ShouldRequest(10000), Is.False);
        }

        [Test]
        public void HostWatermarkRevealsLostTailWithoutFurtherConstruction()
        {
            var journal = new ConstructionJournal();
            var receiver = new ConstructionReceiver();
            journal.Append(Edit(0, 1), EncodeRevision);
            receiver.Reset(journal.Revision);
            journal.Append(Edit(0, 2), EncodeRevision);
            Assert.That(receiver.HasGap, Is.False);
            receiver.Observe(journal.Revision);
            receiver.Observe(1);
            Assert.That(receiver.ShouldRequest(0), Is.True);
            Assert.That(journal.TryReplay(receiver.ReceivedThrough, 1, 1,
                packet => Assert.That(receiver.Accept(BitConverter.ToInt64(packet, 0)), Is.True)), Is.True);
            Assert.That(receiver.ReceivedThrough, Is.EqualTo(2));
            Assert.That(receiver.HasGap, Is.False);
        }

        [TestCase(2, 1024)]
        [TestCase(10, 24)]
        public void CountAndByteLimitsEvictWholeEntriesAndNeverSendPartialHistory(int maxActions, int maxBytes)
        {
            var journal = new ConstructionJournal(maxActions, maxBytes);
            journal.Append(Edit(1, 1), EncodeRevision);
            var second = journal.Append(Edit(0, 2), EncodeRevision);
            var third = journal.Append(Edit(1, 3), EncodeRevision);
            var sent = new List<byte[]>();

            Assert.That(journal.TryGetReceipt(1, 1, out _), Is.False);
            Assert.That(journal.TryReplay(0, 1, 0, sent.Add), Is.False);
            Assert.That(journal.TryReplay(-1, 1, 0, sent.Add), Is.False);
            Assert.That(journal.TryReplay(4, 1, 0, sent.Add), Is.False);
            Assert.That(journal.TryReplay(3, 1, 0, sent.Add), Is.True);
            Assert.That(sent, Is.Empty);
            Assert.That(journal.TryReplay(1, 1, 0, sent.Add), Is.True);
            Assert.That(sent, Has.Count.EqualTo(2));
            Assert.That(sent[0], Is.SameAs(second.Action));
            Assert.That(sent[1], Is.SameAs(third.Receipt));
        }

        [Test]
        public void OversizeEntryRequiresNewSnapshotButLaterEntriesAreReplayable()
        {
            var journal = new ConstructionJournal(maxBytes: 8);
            var oversized = journal.Append(Edit(1, 1), EncodeRevision);
            var sent = new List<byte[]>();
            Assert.That(oversized.Size, Is.EqualTo(16));
            Assert.That(journal.TryReplay(0, 2, 0, sent.Add), Is.False);
            Assert.That(journal.TryGetReceipt(1, 1, out _), Is.False);
            var next = journal.Append(Edit(0, 2), EncodeRevision);
            Assert.That(journal.TryReplay(oversized.Revision, 2, 0, sent.Add), Is.True);
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent[0], Is.SameAs(next.Action));
        }

        [Test]
        public void RetriesBackOffAndStopUntilTheGapCloses()
        {
            var receiver = new ConstructionReceiver();
            receiver.Observe(2);
            Assert.That(receiver.ShouldRequest(0), Is.True);
            Assert.That(receiver.ShouldRequest(1499), Is.False);
            Assert.That(receiver.ShouldRequest(1500), Is.True);
            Assert.That(receiver.ShouldRequest(4499), Is.False);
            Assert.That(receiver.ShouldRequest(4500), Is.True);
            Assert.That(receiver.Accept(1), Is.True);
            receiver.Observe(2);
            Assert.That(receiver.ShouldRequest(60000), Is.False);
            Assert.That(receiver.Accept(2), Is.True);
            receiver.Observe(3);
            Assert.That(receiver.ShouldRequest(60001), Is.True);
        }

        [Test]
        public void SnapshotChangeDiscardsTheOldWatermarkAndRetrySchedule()
        {
            var receiver = new ConstructionReceiver();
            receiver.Reset(80);
            receiver.Observe(90);
            Assert.That(receiver.ShouldRequest(100), Is.True);
            receiver.Reset(4);
            Assert.That(receiver.HasGap, Is.False);
            Assert.That(receiver.Accept(4), Is.False);
            Assert.That(receiver.Accept(6), Is.False);
            Assert.That(receiver.ShouldRequest(101), Is.True);
            Assert.That(receiver.Accept(5), Is.True);
            Assert.That(receiver.Accept(6), Is.True);
            Assert.That(receiver.HasGap, Is.False);
        }

        [Test]
        public void ClearReleasesReceiptsByteBudgetAndRevisionHistory()
        {
            var journal = new ConstructionJournal(maxBytes: 16);
            journal.Append(Edit(7, 9), EncodeRevision);
            journal.Clear();
            Assert.That(journal.Revision, Is.Zero);
            Assert.That(journal.TryGetReceipt(7, 9, out _), Is.False);
            var next = journal.Append(Edit(3, 10), EncodeRevision);
            Assert.That(next.Revision, Is.EqualTo(1));
            var sent = new List<byte[]>();
            Assert.That(journal.TryReplay(0, 3, 0, sent.Add), Is.True);
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent[0], Is.SameAs(next.Receipt));
        }
    }
}
