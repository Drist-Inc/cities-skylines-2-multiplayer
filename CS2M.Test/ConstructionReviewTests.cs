using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public sealed class ConstructionReviewTests
    {
        private const int Author = 3;
        private const string Name = "TestClient";
        private uint _previousSequence;
        private ConstructionReview _review;
        private ConstructionHistory _history;
        private ConstructionJournal _journal;

        [SetUp]
        public void SetUp()
        {
            _previousSequence = ToolSyncState.NextActionSeq;
            ToolSyncState.NextActionSeq = 50;
            _journal = new ConstructionJournal(maxActions: 1);
            _review = new ConstructionReview();
            _review.Enter(_journal.SessionId, Name);
            _history = new ConstructionHistory();
        }

        [TearDown]
        public void RestoreSequence() => ToolSyncState.NextActionSeq = _previousSequence;

        private static ToolActionCommand Demolition(uint seq = 9, ulong target = 42) => new()
        {
            SenderId = Author, ActionSeq = seq, ToolName = "Bulldoze Tool", AwaitHost = true, BaseRevision = 32,
            References = { new() { NetId = target, CanonicalKey = "cm1|1200|300|800|net|e10,0", Detail = "edge" } },
            Definitions = { new() { OriginalNetId = target, Flags = (uint)Game.Tools.CreationFlags.Delete } }
        };

        private static ActionReviewCommand Answer(ReviewResult result, int author = Author, uint seq = 9, long revision = 0) =>
            new() { Author = author, Sequence = seq, Result = result, Revision = revision };

        private void AssertRetryBlocked()
        {
            Assert.That(_review.RetryAllowed, Is.False);
            Assert.That(_review.Retry(7, _history, _ => throw new AssertionException("unexpected validation"),
                _ => throw new AssertionException("unexpected enqueue")), Is.False);
        }

        [TestCase("Bulldoze Tool", false, AreaRemoval.None)]
        [TestCase("Net Tool", true, AreaRemoval.None)]
        [TestCase("Area Tool", false, AreaRemoval.ParkAndBuildings)]
        public void UncertainTransportFailureCannotAutomaticallyResendADestructiveAction(
            string tool, bool deleteFlag, AreaRemoval removal)
        {
            var edit = Demolition();
            edit.ToolName = tool;
            edit.Removal = removal;
            if (!deleteFlag) edit.Definitions[0].Flags = 0;
            var outbox = new ConstructionOutbox();
            Assert.That(outbox.Enqueue(edit, 0), Is.True);
            var sent = new List<uint>();
            var expired = new List<uint>();
            void Send(ToolActionCommand cmd) => sent.Add(cmd.ActionSeq);
            Assert.Throws<InvalidOperationException>(() => outbox.Pump(0, cmd =>
            {
                Send(cmd);
                throw new InvalidOperationException("socket closed after dispatch");
            }));
            foreach (long time in new long[] { 2000, 10000, 29999, 30000, 60000 })
            {
                outbox.Pump(time, Send);
                outbox.Poll(time, Send, expired.Add, _review.Remember);
            }
            Assert.That(sent, Is.EqualTo(new uint[] { 9 }));
            Assert.That(expired, Is.EqualTo(new uint[] { 9 }));
            Assert.That(outbox.Count, Is.Zero);
            Assert.That(_review.Count, Is.EqualTo(1));
            Assert.That(_review.State, Is.EqualTo("query"));
            AssertRetryBlocked();
        }

        [Test]
        public void LostAnswerOnlyRetriesTheQueryAndIgnoresUnrelatedOrDuplicateReplies()
        {
            var edit = Demolition();
            _history.Record(edit, "pending");
            _review.Remember(edit, true);
            var queries = new List<ActionReviewCommand>();
            _review.Poll(100, queries.Add);
            _review.Receive(Answer(ReviewResult.Missing, author: 7), _history);
            _review.Receive(Answer(ReviewResult.Rejected, seq: 10), _history);
            _review.Skip(_history);
            _review.Poll(8099, queries.Add);
            Assert.That(_review.State, Is.EqualTo("waiting"));
            AssertRetryBlocked();
            _review.Poll(8100, queries.Add);
            _review.Poll(90000, queries.Add);
            Assert.That(_review.State, Is.EqualTo("unknown"));
            Assert.That(queries, Has.Count.EqualTo(1));
            AssertRetryBlocked();
            _review.CheckAgain();
            _review.Poll(90001, queries.Add);
            Assert.That(queries, Has.Count.EqualTo(2));
            foreach (var query in queries)
                Assert.That((query.Author, query.Sequence, query.Result), Is.EqualTo((Author, 9u, ReviewResult.Query)));
            _review.Receive(Answer(ReviewResult.Applied, revision: 61), _history);
            _review.Receive(Answer(ReviewResult.Missing), _history);
            Assert.That(_review.Count, Is.Zero);
            Assert.That(_history.Entries[0].Result, Is.EqualTo("applied"));
            Assert.That(_history.Entries[0].Revision, Is.EqualTo(61));
            AssertRetryBlocked();
        }

        [Test]
        public void RejoinChecksDispatchedEditsBeforeUnsentEditsAndExcludesUncommittedPreviews()
        {
            var outbox = new ConstructionOutbox();
            outbox.Track(Demolition(8, 41), 0);
            outbox.Acknowledge(8);
            outbox.Track(Demolition(), 0);
            Assert.That(outbox.Enqueue(Demolition(10, 43), 0), Is.True);
            Assert.That(outbox.ReserveLocal(new ToolActionCommand { SenderId = Author, ActionSeq = 11 }), Is.True);
            _review.Interrupt(outbox);
            outbox.Reset();
            Assert.That(_review.Enter(_journal.SessionId, Name), Is.True);
            Assert.That(_review.Count, Is.EqualTo(2));
            Assert.That(_review.First.Demolition && _review.First.HasPosition, Is.True);
            AssertRetryBlocked();
            _journal.Append(Demolition(), _ => new byte[] { 1 });
            _journal.Depart(Author, Name, 9);
            _review.Poll(100, query =>
            {
                var result = _journal.Review(7, Name, 0, query.Author, query.Sequence, out long revision);
                _review.Receive(Answer(result, query.Author, query.Sequence, revision), _history);
            });
            Assert.That(_review.Count, Is.EqualTo(1));
            Assert.That(_review.First.ActionSeq, Is.EqualTo(10u));
            Assert.That(_review.State, Is.EqualTo("missing"));
            _review.Skip(_history);
            Assert.That(_review.Count, Is.Zero);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ChangedSessionOrPlayerClearsReviewAndCamera(bool changeSession)
        {
            _review.Remember(Demolition(), true);
            _review.View = new CameraBookmark(default, default, 25);
            _review.Poll(0, _ => { });
            if (changeSession) _journal.Clear();
            Assert.That(_review.Enter(_journal.SessionId, changeSession ? Name : "Another player"), Is.False);
            _review.Receive(Answer(ReviewResult.Missing), _history);
            Assert.That(_review.Count, Is.Zero);
            Assert.That(_review.First, Is.Null);
            Assert.That(_review.View.HasValue, Is.False);
            AssertRetryBlocked();
        }

        [Test]
        public void EvictionAndIdentityMismatchNeverCountAsProofThatTheHostMissedADemolition()
        {
            _journal.Append(Demolition(), _ => new byte[] { 1 });
            _journal.Append(Demolition(10), _ => new byte[] { 2 });
            _journal.Depart(Author, Name, 10);
            Assert.That(_journal.Review(7, Name, 0, Author, 9, out _), Is.EqualTo(ReviewResult.Unknown));
            Assert.That(_journal.Review(7, "Other", 0, Author, 10, out _), Is.EqualTo(ReviewResult.Unknown));
            Assert.That(_journal.Review(7, Name, 0, Author, 10, out var revision), Is.EqualTo(ReviewResult.Applied));
            Assert.That(revision, Is.EqualTo(2));
            Assert.That(_journal.Review(7, Name, 99, Author, 11, out _), Is.EqualTo(ReviewResult.Missing));
            _journal.Clear();
            Assert.That(_journal.Review(7, Name, 0, Author, 11, out _), Is.EqualTo(ReviewResult.Unknown));
        }

        [Test]
        public void AlreadyRemovedIsTerminalEvenIfTheAnswerArrivesAfterTimeout()
        {
            _journal.Decide(Author, 9, ConstructionResult.AlreadyRemoved, "gone", _ => new byte[] { 1 });
            _review.Remember(Demolition(), true);
            _review.Poll(0, _ => { });
            _review.Poll(8000, _ => { });
            var result = _journal.Review(Author, Name, 9, Author, 9, out var revision);
            Assert.That(result, Is.EqualTo(ReviewResult.Applied));
            Assert.That(revision, Is.Zero);
            _review.Receive(Answer(result, revision: revision), _history);
            Assert.That(_review.Count, Is.Zero);
            AssertRetryBlocked();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ManualRetryValidatesTheOriginalSelectionAndOnlyQueuesOnce(bool rejected)
        {
            var old = Demolition();
            _history.Record(old, "pending");
            _review.Remember(old, true);
            if (rejected) _journal.Decide(Author, 9, ConstructionResult.Rejected, "busy", _ => new byte[] { 1 });
            _review.Poll(0, _ => { });
            var result = _journal.Review(Author, Name, rejected ? 9u : 8u, Author, 9, out _);
            Assert.That(result, Is.EqualTo(rejected ? ReviewResult.Rejected : ReviewResult.Missing));
            _review.Receive(Answer(result), _history);
            var outbox = new ConstructionOutbox();
            bool Valid(ToolActionCommand cmd) => new ToolReplayGuard().GetRejection(cmd, true) == null &&
                cmd.References[0].CanonicalKey == old.References[0].CanonicalKey && cmd.Definitions[0].OriginalNetId == 42;
            bool Queue(ToolActionCommand cmd) => outbox.Enqueue(cmd, 0);
            Assert.That(_review.Retry(7, _history, Valid, _ => false), Is.False);
            Assert.That(_review.Count, Is.EqualTo(1));
            Assert.That(_review.Retry(7, _history, Valid, Queue), Is.True);
            Assert.That(_review.Retry(7, _history, Valid, Queue), Is.False);
            var sent = new List<ToolActionCommand>();
            outbox.Pump(0, sent.Add);
            Assert.That(sent, Has.Count.EqualTo(1));
            var retry = sent[0];
            Assert.That(retry.AwaitHost, Is.True);
            Assert.That(retry.SenderId, Is.EqualTo(7));
            Assert.That(retry.ActionSeq, Is.Not.EqualTo(old.ActionSeq));
            Assert.That(retry.BaseRevision, Is.EqualTo(32));
            Assert.That(retry.Revision, Is.Zero);
            Assert.That(_history.Entries[0].Result, Is.EqualTo("retried"));
            Assert.That(old.SenderId, Is.EqualTo(Author));
        }

        [Test]
        public void NegativeHostDecisionDoesNotOverrideAFailedLiveTargetCheck()
        {
            _review.Remember(Demolition(), true);
            _review.Poll(0, _ => { });
            _review.Receive(Answer(ReviewResult.Missing), _history);
            Assert.That(_review.Retry(7, _history, _ => false,
                _ => throw new AssertionException("target changed")), Is.False);
            Assert.That(_review.State, Is.EqualTo("changed"));
            Assert.That(_review.Count, Is.EqualTo(1));
            AssertRetryBlocked();
        }
    }
}
