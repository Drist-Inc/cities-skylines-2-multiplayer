extern alias MsgPack;
using System;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class ConstructionSafetyTests
    {
        private static ToolActionCommand Removal(ulong id, uint seq = 1, long seen = 0) => new()
        {
            SenderId = 3,
            ActionSeq = seq,
            BaseRevision = seen,
            AwaitHost = true,
            ToolName = "Bulldoze Tool",
            Definitions = { new SerializedToolDefinition { OriginalNetId = id, Flags = 4 } },
            References = { new EntityNetIdBinding
            {
                NetId = id, CanonicalKey = "cm1|1200|45|-302|edge", Detail = "road topology"
            } }
        };

        private static byte[] Encode(CommandBase command) => BitConverter.GetBytes(
            command is ToolActionCommand edit ? edit.Revision : (int)((EntityNetIdBindCommand)command).Result);

        [Test]
        public void ReplayFailurePinsFirstUnappliedRevisionWithoutRetransmittingADemolition()
        {
            var client = new ConstructionReceiver();
            client.Reset(10);
            Assert.That(client.Accept(11), Is.True);
            Assert.That(client.Accept(12), Is.True);
            Assert.That(client.AppliedThrough, Is.EqualTo(10));
            client.Complete(11, "changed target");
            client.Complete(12);
            Assert.That(client.ReceivedThrough, Is.EqualTo(12));
            Assert.That(client.AppliedThrough, Is.EqualTo(10));
            Assert.That(client.FailedRevision, Is.EqualTo(11));
            Assert.That(client.FailureReason, Is.EqualTo("changed target"));
            Assert.That(client.Accept(11), Is.False);
            Assert.That(client.ShouldRequest(10000), Is.False);
            Assert.That(client.ConfirmRepair(11), Is.False);
            client.Observe(13);
            Assert.That(client.ConfirmRepair(12), Is.False);
            Assert.That(client.Accept(13), Is.True);
            Assert.That(client.ConfirmRepair(13), Is.False);
            client.Complete(13);
            Assert.That(client.ConfirmRepair(13), Is.True);
            Assert.That(client.AppliedThrough, Is.EqualTo(13));
            Assert.That(client.FailedRevision, Is.Zero);
        }

        [Test]
        public void RepairOfTemporaryBindingsCannotMaskLaterReplayFailure()
        {
            var client = new ConstructionReceiver();
            for (int i = 1; i <= 4; i++) client.Accept(i);
            client.Complete(1, ConstructionReceiver.IncompleteBindings);
            client.Complete(2);
            client.Complete(3, ConstructionReceiver.IncompleteBindings);
            client.Complete(4, "invalid target");
            Assert.That(client.ConfirmCompleteBindings(4), Is.False);
            client.ConfirmBindings(3);
            Assert.That(client.AppliedThrough, Is.Zero);
            client.ConfirmBindings(1);
            client.ConfirmBindings(4);
            Assert.That(client.AppliedThrough, Is.EqualTo(3));
            Assert.That(client.FailedRevision, Is.EqualTo(4));
            client.Reset(23);
            Assert.That(client.AppliedThrough, Is.EqualTo(23));
            Assert.That(client.FailedRevision, Is.Zero);
            Assert.That(client.FailureReason, Is.Null);
        }

        [Test]
        public void VerifiedBindingComparisonUpdatesAllCoveredHistoryRowsButNotActualRejections()
        {
            var history = new ConstructionHistory();
            var client = new ConstructionReceiver();
            for (uint seq = 1; seq <= 3; ++seq)
            {
                var action = Removal(31 + seq, seq);
                action.Revision = seq;
                client.Accept(seq);
                client.Complete(seq, ConstructionReceiver.IncompleteBindings);
                history.Record(action, "failed", ConstructionReceiver.IncompleteBindings);
            }
            history.Record(Removal(44, 4), "rejected", "unknown target");
            history.Recovered(2, through: false);
            Assert.That(history.Entries[0].Result, Is.EqualTo("failed"));
            Assert.That(history.Entries[1].Result, Is.EqualTo("applied"));
            Assert.That(client.ConfirmCompleteBindings(3), Is.True);
            history.Recovered(3);
            Assert.That(history.Entries[0].Result, Is.EqualTo("applied"));
            Assert.That(history.Entries[0].Revision, Is.EqualTo(1));
            Assert.That(history.Entries[2].Result, Is.EqualTo("applied"));
            Assert.That(history.Entries[3].Result, Is.EqualTo("rejected"));
            Assert.That(client.AppliedThrough, Is.EqualTo(3));
        }

        [Test]
        public void DeferredDemolitionReturnsAnActionToItsAuthorExactlyOnce()
        {
            var journal = new ConstructionJournal(maxBytes: 8);
            var entry = journal.Append(Removal(71), Encode);
            Assert.That(entry.ForPlayer(3, 0), Is.SameAs(entry.Action));
            Assert.That(entry.Size, Is.EqualTo(8));
            Assert.That(journal.TryGetReceipt(3, 1, out byte[] retry), Is.True);
            Assert.That(retry, Is.SameAs(entry.Action));
            var client = new ConstructionReceiver();
            Assert.That(client.Accept(BitConverter.ToInt64(entry.Action, 0)), Is.True);
            Assert.That(client.Accept(BitConverter.ToInt64(retry, 0)), Is.False);
            Assert.That(journal.Revision, Is.EqualTo(1));
        }

        [TestCase(ConstructionResult.Rejected)]
        [TestCase(ConstructionResult.AlreadyRemoved)]
        public void NonMutatingDecisionsAreRepeatableAndNeverEvictEdits(ConstructionResult result)
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            byte[] Serialize(CommandBase command) => MessagePackSerializer.Serialize(command, model);
            var journal = new ConstructionJournal(maxActions: 1);
            var accepted = journal.Append(Removal(77), Serialize);
            var decoded = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(accepted.Action, model);
            Assert.That(decoded.AwaitHost, Is.True);
            Assert.That(decoded.References[0].Detail, Is.EqualTo("road topology"));
            byte[] packet = journal.Decide(3, 2, result, "test outcome", Serialize);
            Assert.That(journal.TryGetReceipt(3, 2, out var retry), Is.True);
            Assert.That(journal.TryGetReceipt(4, 2, out _), Is.False);
            Assert.That(retry, Is.SameAs(packet));
            Assert.That(journal.Decide(3, 2, ConstructionResult.Rejected, "ignored", Serialize), Is.SameAs(packet));
            var receipt = (EntityNetIdBindCommand)MessagePackSerializer.Deserialize<CommandBase>(retry, model);
            Assert.That(receipt.Result, Is.EqualTo(result));
            Assert.That(receipt.Reason, Is.EqualTo("test outcome"));
            Assert.That(receipt.Revision, Is.Zero);
            journal.Decide(3, 3, ConstructionResult.Rejected, "another", Serialize);
            Assert.That(journal.TryGetReceipt(3, 2, out _), Is.False);
            Assert.That(journal.TryReplay(0, 3, 0, bytes => Assert.That(bytes, Is.SameAs(accepted.Action))), Is.True);
            Assert.That(journal.Revision, Is.EqualTo(1));
            journal.Clear();
            Assert.That(journal.TryGetReceipt(3, 3, out _), Is.False);
        }

        [Test]
        public void StaleJunctionBlocksOnlyConflictingEdits()
        {
            var journal = new ConstructionJournal();
            var road = Removal(31);
            road.AwaitHost = false;
            road.Definitions[0].Flags = 0;
            road.References.Add(new EntityNetIdBinding { NetId = 19, CanonicalKey = "node" });
            journal.Append(road, Encode);
            var connected = Removal(44, 2);
            connected.References.Add(new EntityNetIdBinding { NetId = 19, CanonicalKey = "node" });
            Assert.That(journal.CheckTargets(connected, _ => true, out string reason), Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(reason, Does.Contain("#19"));
            Assert.That(journal.CheckTargets(Removal(55), _ => true, out _), Is.EqualTo(ConstructionResult.Applied));
            connected.BaseRevision = 1;
            Assert.That(journal.CheckTargets(connected, _ => true, out _), Is.EqualTo(ConstructionResult.Applied));
            connected.BaseRevision = 2;
            Assert.That(journal.CheckTargets(connected, _ => true, out _), Is.EqualTo(ConstructionResult.Rejected));
        }

        [Test]
        public void DoubleDeleteRequiresPositiveProofForEveryTargetAndUnchangedIdentity()
        {
            var journal = new ConstructionJournal();
            var first = Removal(31);
            journal.Append(first, Encode);
            var again = Removal(31, 2);
            Assert.That(journal.CheckTargets(again, _ => false, out _), Is.EqualTo(ConstructionResult.Rejected));
            journal.ConfirmRemovals(first, _ => false);
            Assert.That(journal.CheckTargets(again, _ => false, out _), Is.EqualTo(ConstructionResult.AlreadyRemoved));
            Assert.That(journal.CheckTargets(again, _ => true, out _), Is.EqualTo(ConstructionResult.Rejected));
            again.References[0].Detail = "different road";
            Assert.That(journal.CheckTargets(again, _ => false, out _), Is.EqualTo(ConstructionResult.Rejected));
            again = Removal(31, 3);
            again.Definitions.Add(Removal(33).Definitions[0]);
            again.References.Add(Removal(33).References[0]);
            Assert.That(journal.CheckTargets(again, _ => false, out _), Is.EqualTo(ConstructionResult.Rejected));
        }

        [Test]
        public void ADeletedReplacementIsNotProofThatTheOriginalWasDemolished()
        {
            var journal = new ConstructionJournal(maxActions: 2);
            journal.Append(Removal(31), Encode);
            var removedAfterEdit = Removal(31, 2, 1);
            journal.Append(removedAfterEdit, Encode);
            journal.ConfirmRemovals(removedAfterEdit, _ => false);
            Assert.That(journal.CheckTargets(Removal(31, 3), _ => false, out _), Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(journal.CheckTargets(Removal(31, 3, 1), _ => false, out _), Is.EqualTo(ConstructionResult.AlreadyRemoved));
            journal.Append(Removal(78, 4), Encode);
            Assert.That(journal.CheckTargets(Removal(31, 5), _ => false, out _), Is.EqualTo(ConstructionResult.Rejected));
        }

        [Test]
        public void DeferredDemolitionIsNotApprovedIfAnythingIsStillPresent()
        {
            var removal = Removal(31);
            removal.Definitions.Add(Removal(32).Definitions[0]);
            Assert.That(ToolReplayGuard.VerifyDemolition(removal, id => id == 32), Does.Contain("#32"));
            Assert.That(ToolReplayGuard.VerifyDemolition(removal, _ => false), Is.Null);
            removal.Definitions[1].Flags = 0;
            Assert.That(ToolReplayGuard.VerifyDemolition(removal, _ => true), Is.Null);
            removal.Definitions[0].Flags = 0;
            Assert.That(new ToolReplayGuard().GetRejection(removal), Does.Contain("identity"));
            removal.References.Add(Removal(32).References[0]);
            Assert.That(new ToolReplayGuard().GetRejection(removal), Is.Null);
        }

        [Test]
        public void AttachmentPrefabAndUnresolvedDependencySurviveNetworkRoundTrip()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            CommandBase original = new ToolActionCommand
            {
                ToolName = "Object Tool", AwaitHost = true,
                Definitions =
                {
                    new SerializedToolDefinition
                    {
                        ObjectDef = new ObjectDefinitionDto(),
                        AttachedPrefab = new NetPrefabKey("BuildingPrefab", "Station"),
                        MissingDependency = true
                    }
                }
            };
            byte[] data = MessagePackSerializer.Serialize(original, model);
            var decoded = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(data, model);
            Assert.That(decoded.Definitions[0].AttachedPrefab.TypeName, Is.EqualTo("BuildingPrefab"));
            Assert.That(decoded.Definitions[0].AttachedPrefab.Name, Is.EqualTo("Station"));
            Assert.That(decoded.Definitions[0].AttachedNetId, Is.Zero);
            Assert.That(decoded.Definitions[0].MissingDependency, Is.True);
            Assert.That(new ToolReplayGuard().GetRejection(decoded), Does.Contain("dependency"));
        }

        [Test]
        public void DeferredRequestsDeduplicateTargetsAndReleaseOnDecision()
        {
            var box = new ConstructionOutbox();
            box.Track(Removal(91), 0);
            Assert.That(box.Count, Is.EqualTo(1));
            Assert.That(box.IsAwaitingRemoval(Removal(91, 2)), Is.True);
            Assert.That(box.IsAwaitingRemoval(Removal(99, 2)), Is.False);
            Assert.That(box.Acknowledge(1), Is.True);
            Assert.That(box.Acknowledge(1), Is.False);
            Assert.That(box.IsAwaitingRemoval(Removal(91, 2)), Is.False);
        }

        [Test]
        public void HistoryTracksTheCorrectSenderAndRetainsNoToolsAcrossSessions()
        {
            var history = new ConstructionHistory();
            var mine = Removal(9);
            var other = Removal(10);
            other.SenderId = 8;
            history.Record(mine, "pending");
            history.Record(other, "pending");
            history.Finish(3, 1, 0, "rejected", "missing");
            history.Expire(8, 1);
            Assert.That(history.Entries, Has.Count.EqualTo(2));
            Assert.That(history.Entries[0].Result, Is.EqualTo("rejected"));
            Assert.That(history.Entries[0].HasPosition, Is.True);
            Assert.That(history.Entries[0].X, Is.EqualTo(12f));
            Assert.That(history.Entries[1].Result, Is.EqualTo("expired"));
            for (uint seq = 2; seq <= 125; ++seq) history.Record(Removal(seq, seq), "applied");
            Assert.That(history.Entries, Has.Count.EqualTo(100));
            int version = history.Version;
            history.Clear();
            Assert.That(history.Entries, Is.Empty);
            Assert.That(history.Version, Is.GreaterThan(version));
        }
    }
}
