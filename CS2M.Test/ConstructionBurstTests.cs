using System;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ConstructionBurstTests
    {
        private static ToolActionCommand Remove(uint seq, long revision, params ulong[] targets)
        {
            var action = new ToolActionCommand
            {
                ActionSeq = seq, BaseRevision = revision, SenderId = 1, AwaitHost = true, ToolName = "Bulldoze Tool"
            };
            foreach (ulong target in targets)
            {
                action.Definitions.Add(new SerializedToolDefinition { OriginalNetId = target, Flags = 4 });
                action.References.Add(new EntityNetIdBinding { NetId = target, CanonicalKey = $"target-{target}" });
            }
            return action;
        }

        private static ToolActionCommand Build(int player, uint seq, long revision) => new()
        {
            ActionSeq = seq, BaseRevision = revision, SenderId = player, AwaitHost = player != 0, ToolName = "Object Tool",
            Definitions = { new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto { PosX = player * 100 } } }
        };

        // The journal decides which packet goes to the author. A positive payload
        // denotes a full replay and a nonpositive one denotes a binding or refusal.
        private static byte[] Encode(CommandBase command) => BitConverter.GetBytes(
            command is ToolActionCommand action ? action.Revision : -((EntityNetIdBindCommand)command).Revision);

        [TestCase(16 * 1024 * 1024)]
        [TestCase(8)]
        public void FullClientQueueSurvivesPacketEvictionButStillChecksEveryTarget(int replayBytes)
        {
            var journal = new ConstructionJournal(maxBytes: replayBytes);
            var box = new ConstructionOutbox();
            var transport = new Queue<ToolActionCommand>();
            for (uint seq = 1; seq <= ConstructionOutbox.Capacity; ++seq)
                if (!box.Enqueue(Remove(seq, 0, seq), 0)) Assert.Fail($"Queue refused #{seq}");

            // While the client is waiting, one host window also commits.
            for (uint seq = 1; seq <= ConstructionOutbox.WindowSize; ++seq)
                journal.Append(Build(0, seq, journal.Revision), Encode);
            while (box.Count > 0)
            {
                box.Pump(0, transport.Enqueue);
                if (transport.Count == 0) Assert.Fail("Waiting queue stalled");
                while (transport.Count != 0)
                {
                    var edit = transport.Dequeue();
                    if (journal.CheckTargets(edit, _ => true, out var reason) != ConstructionResult.Applied)
                        Assert.Fail($"Independent delete #{edit.ActionSeq} rejected: {reason}");
                    var result = journal.Append(edit, Encode);
                    journal.ConfirmRemovals(edit, _ => false);
                    if (BitConverter.ToInt64(result.ForPlayer(1, 0), 0) != edit.Revision ||
                        !box.MarkReceived(edit.ActionSeq) || !box.Acknowledge(edit.ActionSeq))
                        Assert.Fail($"Missing confirmation #{edit.ActionSeq}");
                }
            }

            Assert.That(journal.Revision, Is.EqualTo(ConstructionOutbox.Capacity + ConstructionOutbox.WindowSize));
            Assert.That(journal.TryGetReceipt(1, 1, out _), Is.False);
            Assert.That(journal.TryReplay(0, 1, 0, _ => Assert.Fail("Partial replay")), Is.False);
            Assert.That(journal.CheckTargets(Remove(5001, 0, 1), _ => false, out _),
                Is.EqualTo(ConstructionResult.AlreadyRemoved));
            Assert.That(box.Enqueue(Remove(5002, 0, 1), 1), Is.True);
            Assert.That(box.Enqueue(Remove(5003, 0, 90000), 1), Is.True);
            box.Pump(1, transport.Enqueue);
            var changed = transport.Dequeue();
            Assert.That(journal.CheckTargets(changed, _ => true, out string conflict),
                Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(conflict, Does.Contain("#1"));
            Assert.That(box.Reject(changed.ActionSeq, 1, conflict), Is.True);
            var independent = transport.Dequeue();
            Assert.That(journal.CheckTargets(independent, _ => true, out _),
                Is.EqualTo(ConstructionResult.Applied));
            journal.Append(Build(0, 5004, journal.Revision), Encode);
            Assert.That(journal.CheckTargets(independent, _ => true, out string expired),
                Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(expired, Is.EqualTo("Target history expired"));
            Assert.That(box.Reject(independent.ActionSeq, 2, expired), Is.True);
            Assert.That(box.Count, Is.Zero);
        }

        [Test]
        public void ExpiryRejectsOlderBasesAndKeepsTheNewestChangeToTheSameId()
        {
            var journal = new ConstructionJournal(maxActions: 1);
            journal.Append(Remove(1, 0, 77), Encode);
            var deletion = Remove(2, 1, 77);
            journal.Append(deletion, Encode);
            journal.ConfirmRemovals(deletion, _ => false);
            deletion.References[0].CanonicalKey = "mutated after commit";
            Assert.That(journal.CheckTargets(Remove(3, 0, 77), _ => false, out _),
                Is.EqualTo(ConstructionResult.Rejected));
            while (journal.Revision <= ConstructionJournal.TargetWindow)
                journal.Append(Build(0, (uint)journal.Revision + 1, journal.Revision), Encode);

            Assert.That(journal.CheckTargets(Remove(4, 0, 88), _ => true, out string reason),
                Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(reason, Is.EqualTo("Target history expired"));
            Assert.That(journal.CheckTargets(Remove(5, 1, 77), _ => false, out _),
                Is.EqualTo(ConstructionResult.AlreadyRemoved));
            Assert.That(journal.CheckTargets(Remove(6, 1, 88), _ => true, out _),
                Is.EqualTo(ConstructionResult.Applied));
            journal.Clear();
            journal.Append(Build(0, 1, 0), Encode);
            Assert.That(journal.CheckTargets(Remove(7, 0, 77), _ => true, out _),
                Is.EqualTo(ConstructionResult.Applied));
        }

        [Test]
        public void TargetBudgetNeverLeavesAPartialRevision()
        {
            var journal = new ConstructionJournal();
            journal.Append(Remove(1, 0, 100000, 100001), Encode);
            var large = Build(0, 2, 1);
            for (ulong id = 1; id < ConstructionJournal.MaxTargetChanges; ++id)
                large.References.Add(new EntityNetIdBinding { NetId = id });
            journal.Append(large, Encode);
            Assert.That(journal.CheckTargets(Remove(3, 0, 100001), _ => true, out string expired),
                Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(expired, Is.EqualTo("Target history expired"));
            Assert.That(journal.CheckTargets(Remove(4, 1, 1), _ => true, out string changed),
                Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(changed, Does.Contain("#1"));

            large.References.Add(new EntityNetIdBinding { NetId = 100000 });
            large.References.Add(new EntityNetIdBinding { NetId = 100001 });
            journal.Append(large, Encode);
            Assert.That(journal.CheckTargets(Remove(5, 2, 200000), _ => true, out _),
                Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(journal.CheckTargets(Remove(6, 3, 200000), _ => true, out _),
                Is.EqualTo(ConstructionResult.Applied));
        }

        [Test]
        public void DragOnlySuppressesTheSameCompleteVictimSet()
        {
            var box = new ConstructionOutbox();
            var first = Remove(1, 0, 10, 11);
            first.Definitions.Add(new SerializedToolDefinition { OriginalNetId = 99 });
            box.Track(first, 0);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 0, 11, 10, 10)), Is.True);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 0, 11)), Is.False);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 0, 10, 11, 12)), Is.False);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 0, 11, 12)), Is.False);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 0, 99)), Is.False);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 0, 10, 11, 0)), Is.False);
        }

        [Test]
        public void AcceptedEditStaysPendingButStopsRetriesUntilApplied()
        {
            var box = new ConstructionOutbox();
            box.Track(Remove(1, 0, 5), 0);
            box.Track(Build(1, 2, 0), 0);
            box.Track(Remove(3, 0, 7), 0);
            Assert.That(box.MarkReceived(1), Is.True);
            Assert.That(box.MarkReceived(2), Is.True);
            Assert.That(box.MarkReceived(2), Is.False);
            Assert.That(box.Reject(1, 50, "late duplicate"), Is.False);
            var retries = new List<ToolActionCommand>();
            var expired = new List<uint>();
            box.Poll(30000, retries.Add, expired.Add);
            Assert.That(retries, Has.Count.EqualTo(1));
            Assert.That(retries[0].ActionSeq, Is.EqualTo(3));
            Assert.That(expired, Is.Empty);
            Assert.That(box.Count, Is.EqualTo(3));
            Assert.That(box.IsAwaitingRemoval(Remove(4, 1, 5), 30001), Is.True);
            Assert.That(box.Acknowledge(1), Is.True);
            Assert.That(box.IsAwaitingRemoval(Remove(4, 1, 5), 30002), Is.False);
            box.Reset();
            Assert.That(box.Count, Is.Zero);
            Assert.That(box.MarkReceived(3), Is.False);
        }

        [Test]
        public void RejectionBackoffIsExactRevisionAndSessionScoped()
        {
            var box = new ConstructionOutbox();
            box.Track(Remove(1, 12, 4, 6), 0);
            Assert.That(box.Reject(1, 400, "preview failed"), Is.True);
            Assert.That(box.Count, Is.Zero);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 12, 6, 4), 2399), Is.True);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 13, 6, 4), 2399), Is.False);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 12, 6, 7), 2399), Is.False);
            Assert.That(box.Reject(1, 2399, "duplicate"), Is.False);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 12, 6, 4), 2400), Is.False);
            box.Track(Remove(2, 12, 4, 6), 2401);
            box.Reject(2, 2500, null);
            box.Reset();
            Assert.That(box.IsAwaitingRemoval(Remove(3, 12, 4, 6), 2501), Is.False);
        }

        [Test]
        public void DeferredAdditionsNeverSuppressAnotherBuildOrDemolition()
        {
            var box = new ConstructionOutbox();
            var build = Build(1, 1, 0);
            build.Definitions[0].OriginalNetId = 33;
            box.Track(build, 0);
            Assert.That(box.IsAwaitingRemoval(build), Is.False);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 0, 33)), Is.False);
            Assert.That(box.Reject(1, 10, "blocked"), Is.True);
            Assert.That(box.IsAwaitingRemoval(Remove(2, 0, 33), 11), Is.False);
        }

        [Test]
        public void SimultaneousDemolitionAndRebuildDoNotDeleteReplacementOrConsumeDuplicateRevision()
        {
            var journal = new ConstructionJournal();
            var first = Remove(1, 0, 10);
            var second = Remove(1, 0, 10);
            second.SenderId = 2;
            journal.Append(first, Encode);
            journal.ConfirmRemovals(first, _ => false);
            var replacement = Build(1, 2, 1);
            replacement.AssignedBindings.Add(new EntityNetIdBinding { NetId = 11, CanonicalKey = "target-10" });
            journal.Append(replacement, Encode);
            var decision = journal.CheckTargets(second, id => id == 11, out string reason);
            Assert.That(decision, Is.EqualTo(ConstructionResult.AlreadyRemoved));
            byte[] refusal = journal.Decide(2, 1, decision, reason, Encode);
            Assert.That(journal.Revision, Is.EqualTo(2));
            Assert.That(journal.TryGetReceipt(2, 1, out var duplicate), Is.True);
            Assert.That(duplicate, Is.SameAs(refusal));
            Assert.That(journal.TryGetReceipt(1, 1, out var original), Is.True);
            Assert.That(BitConverter.ToInt64(original, 0), Is.EqualTo(1));
            Assert.That(journal.CheckTargets(Remove(2, 0, 10, 11), id => id == 11, out _),
                Is.EqualTo(ConstructionResult.Rejected));
        }

        [Test]
        public void InterleavedHostAndTwoClientBurstsRecoverGapInOrderAndApplyOnce()
        {
            var journal = new ConstructionJournal();
            var receivers = new[] { new ConstructionReceiver(), new ConstructionReceiver() };
            var outboxes = new[] { new ConstructionOutbox(), new ConstructionOutbox() };
            var log = new List<ToolActionCommand>();
            var live = new HashSet<ulong> { 1, 2, 3 };
            for (uint round = 0; round < 20; ++round)
            {
                long seen = journal.Revision;
                for (int player = 0; player <= 2; player++)
                {
                    ulong id = round * 3 + (ulong)player + 1;
                    var remove = Remove(round * 2 + 1, seen, id);
                    remove.SenderId = player;
                    remove.AwaitHost = player != 0;
                    var build = Build(player, round * 2 + 2, seen);
                    build.AssignedBindings.Add(new EntityNetIdBinding { NetId = id + 3, CanonicalKey = $"target-{id + 3}" });
                    foreach (var cmd in new[] { remove, build })
                    {
                        if (player != 0) outboxes[player - 1].Track(cmd, 0);
                        Assert.That(journal.CheckTargets(cmd, live.Contains, out _), Is.EqualTo(ConstructionResult.Applied));
                        if (cmd == remove) live.Remove(id);
                        else live.Add(id + 3);
                        log.Add(cmd);
                        var entry = journal.Append(cmd, Encode);
                        journal.ConfirmRemovals(cmd, live.Contains);
                        for (int i = 0; i < receivers.Length; i++)
                        {
                            if (i == 1 && entry.Revision == 5) continue;
                            long revision = BitConverter.ToInt64(entry.ForPlayer(i + 1, 0), 0);
                            if (receivers[i].Accept(revision) && player == i + 1)
                                Assert.That(outboxes[i].MarkReceived(cmd.ActionSeq), Is.True);
                        }
                    }
                }
            }
            Assert.That(receivers[1].HasGap, Is.True);
            for (int i = 0; i < receivers.Length; i++)
            {
                var receiver = receivers[i];
                var box = outboxes[i];
                Assert.That(journal.TryReplay(receiver.ReceivedThrough, i + 1, 0, bytes =>
                {
                    long revision = BitConverter.ToInt64(bytes, 0);
                    var cmd = log[(int)revision - 1];
                    Assert.That(receiver.Accept(revision), Is.True);
                    if (cmd.SenderId == i + 1) Assert.That(box.MarkReceived(cmd.ActionSeq), Is.True);
                }), Is.True);
                Assert.That(receiver.HasGap, Is.False);
                Assert.That(receiver.AppliedThrough, Is.Zero);
                Assert.That(box.Count, Is.EqualTo(40));
                foreach (var cmd in log)
                {
                    Assert.That(receiver.Accept(cmd.Revision), Is.False);
                    receiver.Complete(cmd.Revision);
                    if (cmd.SenderId == i + 1) Assert.That(box.Acknowledge(cmd.ActionSeq), Is.True);
                }
                Assert.That(box.Count, Is.Zero);
                Assert.That(receiver.AppliedThrough, Is.EqualTo(journal.Revision));
                Assert.That(receiver.FailedRevision, Is.Zero);
            }
        }
    }
}
