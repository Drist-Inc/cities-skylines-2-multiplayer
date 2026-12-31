extern alias MsgPack;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Systems;
using CS2M.Networking;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public sealed class SectorTests
    {
        private static SectorRecord Record(ulong id, string name, ulong hash = 1) =>
            new() { Id = id, Key = name, Detail = "neighbors", Fingerprint = hash };

        [Test]
        public void DifferentAssignmentsAcrossPagesAreRepairedAsOnePermutation()
        {
            var host = new[] { Record(12, "road"), Record(204681, "node"), Record(204690, "station") };
            var local = new[] { Record(12, "node"), Record(204681, "station"), Record(204690, "road") };
            Assert.That(SectorPlan.Match(local, host), Is.EqualTo(new[] { 2, 0, 1 }));
        }

        [Test]
        public void NoAutomaticChangeForAmbiguousOrUnverifiedTargets()
        {
            var host = new[] { Record(1, "a"), Record(2, "b") };
            var local = new[] { Record(1, "b"), Record(2, "a") };
            local[0].Detail = "changed";
            Assert.That(SectorPlan.Match(local, host), Is.Null);
            local[0].Detail = "";
            Assert.That(SectorPlan.Match(local, host), Is.Null);
            local[0] = Record(1, "b", 0);
            Assert.That(SectorPlan.Match(local, host), Is.Null);
            local[0] = Record(1, "a");
            Assert.That(SectorPlan.Match(local, host), Is.Null);
            local[0] = Record(2, "b");
            Assert.That(SectorPlan.Match(local, host), Is.Null);
            local[0] = Record(1, "b");
            host[1] = Record(2, "a");
            Assert.That(SectorPlan.Match(local, host), Is.Null);
        }

        [Test]
        public void RebuildFindsADeletionAndDoesNotRecyclePreviousWorldState()
        {
            var t = new SectorTable();
            t.Begin();
            t.Put(1, 25);
            t.Put(128, 45);
            t.Put(129, 100);
            t.Put(204681, 42);
            t.Finish(101, 111);
            var view = t.Values(1);
            Assert.That(t.Digest(0), Is.EqualTo(25 ^ 45));
            Assert.That(view[0], Is.EqualTo(100));
            Assert.That(t.Summaries(1024)[(204681 - 1) / 128 - 1024], Is.EqualTo(42));
            t.Begin();
            t.Put(128, 45);
            Assert.That(t.Revision, Is.EqualTo(-1));
            Assert.That(t.MaxPage, Is.Zero);
            Assert.That(t.Values(1)[0], Is.Zero);
            Assert.That(view[0], Is.EqualTo(100));
            Assert.That(t.Digest(0), Is.EqualTo(45));
        }

        [Test]
        public void RejectsWrongWorldAndIncompleteOrMalformedReplies()
        {
            var cmd = new SectorCommand { Survey = 1, WorldHash = 42, Revision = 8, Page = 1,
                Values = new ulong[SectorTable.Width] };
            Assert.That(SectorPlan.IsRequest(cmd, 8, 42), Is.True);
            Assert.That(SectorPlan.IsRequest(cmd, 9, 42), Is.False);
            Assert.That(SectorPlan.IsRequest(cmd, 8, 43), Is.False);
            cmd.Page = ulong.MaxValue;
            Assert.That(SectorPlan.IsRequest(cmd, 8, 42), Is.False);
            var values = cmd.Values;
            cmd = new SectorCommand { Page = 1, Reply = true, Rows = new() { Record(129, "road", 77) } };
            Assert.That(SectorPlan.ValidatePage(cmd, values, 0, 77), Is.True);
            Assert.That(SectorPlan.ValidatePage(cmd, values, 0, 76), Is.False);
            cmd.Rows[0].X = float.NaN;
            Assert.That(SectorPlan.ValidatePage(cmd, values, 0, 77), Is.False);
            cmd.Rows[0] = Record(128, "road", 77);
            Assert.That(SectorPlan.ValidatePage(cmd, values, 0, 77), Is.False);
            cmd.Rows[0] = Record(129, "road", 77);
            cmd.Rows.Add(Record(129, "road", 77));
            Assert.That(SectorPlan.ValidatePage(cmd, values, 0, 0), Is.False);
        }

        [Test]
        public void MatchingBindingsCannotCoverAnUnrelatedRejection()
        {
            var stream = new ConstructionReceiver();
            stream.Reset(7);
            stream.Accept(8);
            stream.Complete(8, ConstructionReceiver.IncompleteBindings);
            stream.Accept(9);
            stream.Complete(9, "unsafe");
            Assert.That(stream.ConfirmCompleteBindings(9), Is.False);
            stream.ConfirmBindings(8);
            Assert.That(stream.AppliedThrough, Is.EqualTo(8));
            Assert.That(stream.FailedRevision, Is.EqualTo(9));
        }

        [TestCase("Net Tool", false)]
        [TestCase("Net Tool", true)]
        [TestCase("NetTool", true)]
        [TestCase("Object Tool", true)]
        [TestCase("ObjectTool", true)]
        public void RetryRequiresTheCompleteOutputOfASkippedCreationAtTheCurrentRevision(string tool, bool deferred)
        {
            var stream = new ConstructionReceiver();
            stream.Reset(0);
            stream.Accept(1);
            stream.Complete(1, "missing reference");
            var definition = tool.StartsWith("Net", System.StringComparison.Ordinal)
                ? new SerializedToolDefinition { NetCourse = new NetCourseDto() }
                : new SerializedToolDefinition { ObjectDef = new ObjectDefinitionDto() };
            var cmd = new ToolActionCommand
            {
                Revision = 1, ToolName = tool, AwaitHost = deferred,
                Definitions = { definition },
                AssignedBindings = { new EntityNetIdBinding { NetId = 12, CanonicalKey = "road" } }
            };
            var rows = new[] { Record(12, "road") };
            Assert.That(MissingCreation.Verified(cmd, stream, rows), Is.True);
            Assert.That(MissingCreation.Verified(cmd, stream, new[] { Record(12, "other") }), Is.False);
            Assert.That(MissingCreation.Verified(cmd, stream, new[] { Record(13, "road") }), Is.False);
            Assert.That(MissingCreation.Verified(cmd, stream, new[] { rows[0], Record(13, "road") }), Is.False);
            cmd.Definitions[0].Flags = 4; // CreationFlags.Delete
            Assert.That(MissingCreation.Verified(cmd, stream, rows), Is.False);
            cmd.Definitions[0].Flags = 0;
            stream.Accept(2);
            Assert.That(MissingCreation.Verified(cmd, stream, rows), Is.False);
            Assert.That(stream.CanRetryCreation(1), Is.False);
            stream.CompleteCreationRetry(1, true);
            Assert.That(stream.AppliedThrough, Is.EqualTo(1));
            Assert.That(stream.ReceivedThrough, Is.EqualTo(2));
        }

        [Test]
        public void PartialSurveyCannotBeMistakenForCompleteCoverage()
        {
            const ulong pages = 128UL * SectorTable.Window;
            Assert.That(SectorPlan.CanSurvey(pages - 1, 0), Is.True);
            Assert.That(SectorPlan.CanSurvey(pages, 0), Is.False);
            Assert.That(SectorPlan.CanSurvey(0, pages), Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CreationRetryOnlyAcknowledgesTheRepairAfterBinding(bool bound)
        {
            var stream = new ConstructionReceiver();
            stream.Reset(0);
            stream.Accept(1);
            stream.Complete(1, "skipped creation");
            stream.CompleteCreationRetry(1, bound);
            if (!bound)
            {
                Assert.That(stream.AppliedThrough, Is.Zero);
                Assert.That(stream.FailureReason, Is.EqualTo(ConstructionReceiver.IncompleteBindings));
                stream.ConfirmBindings(1);
            }
            Assert.That(stream.AppliedThrough, Is.EqualTo(1));
        }

        [Test]
        public void SectorAndStatisticsCommandsRoundTrip()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(SectorCommand).Assembly)
                .Build();
            CommandBase RoundTrip(CommandBase value) =>
                MessagePackSerializer.Deserialize<CommandBase>(MessagePackSerializer.Serialize(value, model), model);
            var msg = new SectorCommand { Survey = 42, Page = 2, Reply = true, Rows = new() { Record(303, "edge") } };
            msg.Rows[0].ContentDigest = 0xfedcba9812345678;
            var decoded = (SectorCommand)RoundTrip(msg);
            Assert.That(decoded.Rows[0].ContentDigest, Is.EqualTo(msg.Rows[0].ContentDigest));
            Assert.That(decoded.Rows[0].Key, Is.EqualTo("edge"));
            Assert.That(decoded.Survey, Is.EqualTo(42));
            Assert.That(((CityStatsCommand)RoundTrip(new CityStatsCommand { Lines = 44 })).Lines, Is.EqualTo(44));
        }
    }
}
