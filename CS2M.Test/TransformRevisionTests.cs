extern alias MsgPack;
using System;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    public class TransformRevisionTests
    {
        private const string Failure = "Changed road geometry or junction #210842";

        private static SerializedToolDefinition Item(ulong parent) => new()
        {
            OriginalNetId = 1, AttachedNetId = parent, Move = new() { Kind = MovedKind.Object },
            ObjectDef = new() { RotW = 1 }
        };

        [Test]
        public void DetachRequiresTheOriginalParentBeforeAndAfterSerialization()
        {
            var before = new Dictionary<Entity, SerializedToolDefinition> { [new Entity { Index = 42 }] = Item(7) };
            Assert.That(TransformSync.TryCollect(before, _ => Item(8), out _, out _), Is.False);
            Assert.That(TransformSync.TryCollect(before, _ => Item(0), out var changes, out var ids), Is.True);
            Assert.That(ids, Is.EquivalentTo(new ulong[] { 1, 7 }));
            var cmd = new ToolActionCommand
            {
                ToolName = "Transform", EditKind = DirectEditKind.Transform, AwaitHost = true,
                Definitions = changes, References =
                {
                    new() { NetId = 1, CanonicalKey = "object", Detail = "item" },
                    new() { NetId = 7, CanonicalKey = "parent", Detail = "link" }
                }
            };
            var guard = new ToolReplayGuard();
            Assert.That(guard.GetRejection(cmd, true), Is.Null);
            var options = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var bytes = MessagePackSerializer.Serialize<CommandBase>(cmd, options);
            var replay = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, options);
            Assert.That(guard.GetRejection(replay), Is.Null);
            var d = replay.Definitions[0];
            Assert.That(d.Move.PreviousAttachedNetId, Is.EqualTo(7));
            Assert.That(d.AttachedNetId, Is.Zero);
            Assert.That(TransformSync.MatchesAttachment(d, 7), Is.True);
            Assert.That(TransformSync.MatchesAttachment(d, 0), Is.False);
            Assert.That(TransformSync.MatchesAttachment(d, 8), Is.False);
            d.AttachedNetId = 7;
            Assert.That(guard.GetRejection(replay), Is.Not.Null);
            d.AttachedNetId = 0;
            d.Move.Kind = MovedKind.Node;
            Assert.That(guard.GetRejection(replay), Is.Not.Null);
            d.Move.Kind = MovedKind.Object;
            replay.References.RemoveAt(1);
            Assert.That(guard.GetRejection(replay), Is.Not.Null);
            d.Move.PreviousAttachedNetId = 1;
            Assert.That(guard.GetRejection(replay), Is.Not.Null);
        }

        [Test]
        public void AnotherObjectsParentProofCannotAuthorizeAnImplicitDetach()
        {
            var d = Item(0);
            Assert.That(TransformSync.MatchesAttachment(d, 7), Is.False);
            Assert.That(TransformSync.MatchesAttachment(d, 0), Is.True);
            d.AttachedNetId = 7;
            Assert.That(TransformSync.MatchesAttachment(d, 7), Is.True);
            Assert.That(TransformSync.MatchesAttachment(d, 0), Is.False);
            Assert.That(TransformSync.MatchesAttachment(d, 8), Is.False);
        }

        [TestCase(1L, 1L)]
        [TestCase(1L, 3L)]
        [TestCase(3L, 3L)]
        public void NewGestureUsesProcessedRevisionWithoutAcknowledgingFailedReplay(long failed, long processed)
        {
            var client = new ConstructionReceiver();
            for (long revision = 1; revision <= processed; revision++)
            {
                Assert.That(client.Accept(revision), Is.True);
                client.Complete(revision, revision == failed ? Failure : null);
            }

            Assert.That(TransformSync.CaptureRevision(client), Is.EqualTo(processed));
            Assert.That(client.AppliedThrough, Is.EqualTo(failed - 1));
            Assert.That(client.FailedRevision, Is.EqualTo(failed));
            Assert.That(client.FailureReason, Is.EqualTo(Failure));
        }

        [Test]
        public void MissingOrPendingReplayKeepsTheLastAcknowledgedRevision()
        {
            var client = new ConstructionReceiver();
            client.Reset(2);
            Assert.That(client.Accept(3), Is.True);
            client.Complete(3, Failure);

            Assert.That(client.Accept(5), Is.False);
            Assert.That(TransformSync.CaptureRevision(client), Is.EqualTo(2));
            Assert.That(client.Accept(4), Is.True);
            client.Complete(4);
            Assert.That(TransformSync.CaptureRevision(client), Is.EqualTo(2));
            Assert.That(client.Accept(5), Is.True);
            Assert.That(client.HasGap, Is.False);
            Assert.That(TransformSync.CaptureRevision(client), Is.EqualTo(2));

            client.Complete(5);
            Assert.That(TransformSync.CaptureRevision(client), Is.EqualTo(5));
            Assert.That(client.AppliedThrough, Is.EqualTo(2));
        }

        [Test]
        public void HostStillRejectsChangesToTheTargetAfterTheGestureStarted()
        {
            var client = new ConstructionReceiver();
            var host = new ConstructionJournal();
            void Touch(ulong id)
            {
                host.Append(new ToolActionCommand { References = { new() { NetId = id } } }, _ => Array.Empty<byte>());
                Assert.That(client.Accept(host.Revision), Is.True);
                client.Complete(host.Revision, host.Revision == 1 ? Failure : null);
            }

            Touch(210842);
            var gesture = new ToolActionCommand
            {
                ToolName = "Move It", SenderId = 1, ActionSeq = 2, AwaitHost = true,
                EditKind = DirectEditKind.Transform, BaseRevision = TransformSync.CaptureRevision(client),
                References = { new() { NetId = 210842, CanonicalKey = "Node|Alley", Detail = "junction" } },
                Definitions =
                {
                    new()
                    {
                        OriginalNetId = 210842, Move = new() { Kind = MovedKind.Node },
                        ObjectDef = new() { PosX = 7, RotW = 1 }
                    }
                }
            };
            Assert.That(new ToolReplayGuard().GetRejection(gesture, true), Is.Null);
            Touch(210843);
            Assert.That(host.CheckTargets(gesture, _ => true, out _), Is.EqualTo(ConstructionResult.Applied));

            Touch(210842);
            Assert.That(TransformSync.CaptureRevision(client), Is.EqualTo(3));
            Assert.That(host.CheckTargets(gesture, _ => true, out var reason), Is.EqualTo(ConstructionResult.Rejected));
            Assert.That(reason, Does.Contain("#210842 changed since revision 1"));
            Assert.That(client.AppliedThrough, Is.Zero);
        }
    }
}
