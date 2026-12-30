extern alias MsgPack;
using System;
using CS2M.API.Commands;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Unity.Mathematics;

namespace CS2M.Test
{
    public sealed class ConstructionRecoveryTests
    {
        [TestCase(0)]
        [TestCase(78)]
        [TestCase(81)]
        public void PendingEcsCheckIsExclusiveToAnUnchangedWorld(int newer)
        {
            var stream = new ConstructionReceiver();
            stream.Reset(76);
            Assert.That(stream.Accept(77), Is.True);
            stream.PendingOutcome = 77;
            stream.Complete(77, ConstructionReceiver.OutcomeMismatch);
            Assert.That(stream.CheckingOutcome, Is.True);
            Assert.That(stream.ConfirmCompleteBindings(77), Is.False);
            Assert.That(stream.AppliedThrough, Is.EqualTo(76));
            if (newer == 0) stream.PendingOutcome = 0;
            else stream.Accept(newer);
            Assert.That(stream.CheckingOutcome, Is.False);
            Assert.That(stream.FailedRevision, Is.EqualTo(77));
            if (newer > 0) Assert.That(stream.ConfirmRepair(77), Is.False);
            stream.Reset(76);
            Assert.That(stream.PendingOutcome, Is.Zero);
        }

        [Test]
        public void ScopedVerificationCannotClearAnEarlierFailureOrOtherHistory()
        {
            var stream = new ConstructionReceiver();
            var history = new ConstructionHistory();
            foreach (uint revision in new uint[] { 1, 2, 3 })
            {
                var reason = revision == 1 ? ConstructionReceiver.IncompleteBindings : ConstructionReceiver.OutcomeMismatch;
                var cmd = new CS2M.Commands.Data.Tools.ToolActionCommand { SenderId = 1, ActionSeq = revision, Revision = revision };
                stream.Accept(revision);
                stream.Complete(revision, reason);
                history.Record(cmd, "failed", reason);
            }
            stream.PendingOutcome = 3;
            Assert.That(stream.CheckingOutcome, Is.False);
            history.ConfirmOutcome(2);
            Assert.That(history.Entries[0].Result, Is.EqualTo("failed"));
            Assert.That(history.Entries[1].Result, Is.EqualTo("applied"));
            Assert.That(history.Entries[1].Reason, Is.Null);
            Assert.That(history.Entries[2].Result, Is.EqualTo("failed"));
        }

        [Test]
        public void SamePositionUpgradeOrChangedRoadEndpointStillTriggersRecovery()
        {
            SectorRecord Road(string prefab, ulong end, float x)
            {
                var row = new SectorRecord
                {
                    Id = 14, X = x, Detail = "road", Curve = new float[12],
                    Key = ToolBindingMatcher.PositionKey("2|e8,0|" + prefab, (int)Math.Round(x * 100f), 0, 0),
                    Links = new ulong[] { 70, end }
                };
                row.Fingerprint = SectorPrecision.Fingerprint(row, prefab);
                return row;
            }

            var local = Road("RoadPrefab:Small", 72, 0.049f);
            var moved = Road("RoadPrefab:Small", 72, 0.051f);
            var upgrade = Road("RoadPrefab:Wide", 72, local.X);
            var reconnected = Road("RoadPrefab:Small", 75, local.X);
            Assert.That(SectorPrecision.Classify(local, moved), Is.EqualTo(SectorPrecision.Rounding));
            Assert.That(SectorRepair.IsMaterialChange(local, moved), Is.False);
            Assert.That(SectorRepair.IsMaterialChange(local, upgrade), Is.True);
            Assert.That(SectorRepair.IsMaterialChange(local, reconnected), Is.True);
        }

        [Test]
        public void LateOrDuplicateSectorResponsesCannotAdvanceAnotherRequest()
        {
            var request = new SectorCommand { Survey = 4, Revision = 8, Page = 2, WorldHash = 9 };
            var reply = new SectorCommand { Reply = true, Survey = 4, Revision = 8, Page = 2, WorldHash = 9 };
            Assert.That(SectorRepair.AcceptsReply(request, reply, 10, 0), Is.False);
            Assert.That(SectorRepair.AcceptsReply(request, reply, 100, 100), Is.True);
            Assert.That(SectorRepair.AcceptsReply(request, reply, 101, 100), Is.False);
            request.Page++;
            Assert.That(SectorRepair.AcceptsReply(request, reply, 102, 200), Is.False);
            request.Page--;
            request.Survey++;
            Assert.That(SectorRepair.AcceptsReply(request, reply, 102, 200), Is.False);
            request.Survey--;
            request.Revision++;
            Assert.That(SectorRepair.AcceptsReply(request, reply, 102, 200), Is.False);
        }

        [Test]
        public void HistoryKeepsTheLastHundredAcrossResyncWithoutDuplicatingConfirmations()
        {
            var history = new ConstructionHistory();
            for (uint i = 1; i <= 350; ++i)
            {
                var cmd = new CS2M.Commands.Data.Tools.ToolActionCommand { SenderId = 1, ActionSeq = i };
                history.Record(cmd, "pending");
                if (i < 350) history.Record(cmd, "applied");
            }
            history.OnResync();
            Assert.That(history.Entries.Count, Is.EqualTo(100));
            Assert.That(history.Entries[0].ActionSeq, Is.EqualTo(251));
            Assert.That(history.Entries[99].Result, Is.EqualTo("expired"));
            Assert.That(history.Entries[98].Result, Is.EqualTo("applied"));
            history.Clear();
            Assert.That(history.Entries, Is.Empty);
        }

        [Test]
        public void ReusedCabinetsMatchByUniquePlacementAcrossDifferentSurvivingIds()
        {
            var host = new[]
            {
                new ChildPose { OwnerId = 204509, Id = 204543, Prefab = "box", Qw = 1, X = 874, Z = 212 },
                new ChildPose { OwnerId = 204509, Id = 204544, Prefab = "box", Qw = 1, X = 879, Z = 196 }
            };
            var positions = new[] { new float3(879, .03f, 196), new float3(874, -.15f, 212) };
            Assert.That(ChildPose.MatchDecorations(host, positions), Is.EqualTo(new[] { 1, 0 }));
            host[1].OwnerId++;
            Assert.That(ChildPose.MatchDecorations(host, positions), Is.Null);
            host[1].OwnerId--;
            host[1].Id--;
            Assert.That(ChildPose.MatchDecorations(host, positions), Is.Null);
            host[1].Id++;
            positions[0] = positions[1];
            Assert.That(ChildPose.MatchDecorations(host, positions), Is.Null);
        }

        [Test]
        public void RoadObjectPoseRequiresSameOwnerPrefabAndFiniteLocalChange()
        {
            var row = new ChildPose { OwnerId = 3, Id = 14, Prefab = "lamp", Qw = 1, Y = 0.3f };
            Assert.That(row.CanAlign(3, "lamp", default), Is.True);
            Assert.That(row.CanAlign(4, "lamp", default), Is.False);
            Assert.That(row.CanAlign(3, "sign", default), Is.False);
            Assert.That(row.CanAlign(3, "lamp", new float3(10, 0, 0)), Is.False);
            row.Qw = float.PositiveInfinity;
            Assert.That(row.CanAlign(3, "lamp", default), Is.False);
            row.Qw = 1;
            row.X = float.NaN;
            Assert.That(row.CanAlign(3, "lamp", default), Is.False);
        }

        [Test]
        public void NewWorkOrNewEvidenceRestartsQuietSurvey()
        {
            var gate = new ConstructionRecovery();
            Assert.That(gate.Observe(1000, 3, 10, 11, true, true), Is.False);
            Assert.That(gate.Observe(6000, 4, 10, 11, true, true), Is.False);
            Assert.That(gate.Observe(11000, 4, 10, 12, true, true), Is.False);
            Assert.That(gate.Observe(16000, 4, 10, 12, false, true), Is.False);
            Assert.That(gate.Observe(21000, 4, 10, 12, true, true), Is.False);
            Assert.That(gate.Observe(22000, 4, 10, 12, true, true), Is.False);
            Assert.That(gate.Observe(26000, 4, 10, 12, true, true), Is.True);
            Assert.That(gate.Observe(900000, 4, 10, 12, true, true), Is.False);
        }

        [Test]
        public void NoReloadLoopAfterSnapshotOrRounding()
        {
            var gate = new ConstructionRecovery();
            for (int i = 1; i < 10; i++)
                Assert.That(gate.Observe(i * 5000, 2, 1, 2, true, false), Is.False);
            Assert.That(gate.Observe(50000, 2, 1, 2, true, true), Is.False);
            Assert.That(gate.Observe(55000, 2, 1, 2, true, true), Is.True);
            gate.Snapshot(3);
            Assert.That(gate.Observe(60000, 3, 1, 2, true, true), Is.False);
            Assert.That(gate.Observe(65000, 3, 1, 2, true, true), Is.False);
            Assert.That(gate.Observe(70000, 4, 1, 2, true, true), Is.False);
            Assert.That(gate.Observe(75000, 4, 1, 2, true, true), Is.False);
            gate.Disconnect();
            Assert.That(gate.Observe(80000, 1, 1, 2, true, true), Is.False);
            Assert.That(gate.Observe(85000, 1, 1, 2, true, true), Is.True);
        }

        [Test]
        public void PreviewRotatesBoundedPacketsAndClearsAfterDemolition()
        {
            var batch = new ToolPreviewBatch();
            for (int i = 0; i < 150; i++) batch.Point(new float3(i, 2, 3), 2, true);
            Assert.That(batch.Count, Is.EqualTo(144));
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(PlayerToolPreviewCommand).Assembly)
                .Build();
            for (int i = 0; i < 12; i++)
            {
                var message = batch.Update(i * .05);
                Assert.That(message.Page, Is.EqualTo(i));
                Assert.That(message.IsValid(), Is.True);
                Assert.That(message.Data[0], Is.Negative);
                var bytes = MessagePackSerializer.Serialize<CommandBase>(message, model);
                Assert.That(bytes.Length, Is.LessThan(1000));
                var copy = (PlayerToolPreviewCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, model);
                Assert.That(copy.Data, Is.EqualTo(message.Data));
            }
            batch.Begin();
            Assert.That(batch.Update(1).IsValid(), Is.True);
            Assert.That(batch.Update(2), Is.Null);
        }

        [Test]
        public void MalformedPreviewIsRejectedBeforeDrawing()
        {
            var packet = new PlayerToolPreviewCommand();
            Assert.That(packet.IsValid(), Is.False);
            packet.Data = Array.Empty<float>();
            Assert.That(packet.IsValid(), Is.True);
            var batch = new ToolPreviewBatch();
            batch.Lot(default, 0, 4, 8, false);
            packet = batch.Update(1);
            Assert.That(packet.IsValid(), Is.True);
            packet.Page = 1;
            Assert.That(packet.IsValid(), Is.False);
            packet.Page = 0;
            packet.Data[2] = float.NaN;
            Assert.That(packet.IsValid(), Is.False);
        }
    }
}
