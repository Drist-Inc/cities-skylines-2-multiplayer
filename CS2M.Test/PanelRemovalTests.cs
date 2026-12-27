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
    public class PanelRemovalTests
    {
        private static ToolActionCommand Remove(AreaRemoval mode, string tool) => new()
        {
            SenderId = 1, ActionSeq = 9, AwaitHost = true, ToolName = tool, Removal = mode,
            Definitions = { new SerializedToolDefinition { OriginalNetId = 42, Flags = 4 } },
            References = { new EntityNetIdBinding { NetId = 42, CanonicalKey = "target", Detail = "proof" } }
        };

        [TestCase(AreaRemoval.District, "Area Tool")]
        [TestCase(AreaRemoval.Park, "Area Tool")]
        [TestCase(AreaRemoval.ParkAndBuildings, "Area Tool")]
        [TestCase(AreaRemoval.Upgrade, "Upgrade Tool")]
        [TestCase(AreaRemoval.TransportLine, "Route Tool")]
        public void BothPeersRequireOneMatchingDeletionAndProof(AreaRemoval mode, string tool)
        {
            var guard = new ToolReplayGuard();
            var cmd = Remove(mode, tool);
            Assert.That(guard.GetRejection(cmd, true), Is.Null);
            Assert.That(guard.GetRejection(cmd), Is.Null);
            void Reject(Action<ToolActionCommand> change)
            {
                var invalid = Remove(mode, tool);
                change(invalid);
                Assert.That(guard.GetRejection(invalid, true), Is.Not.Null);
                Assert.That(guard.GetRejection(invalid), Is.Not.Null);
            }
            Reject(c => c.Removal = (AreaRemoval)255);
            Reject(c => c.ToolName = "Net Tool");
            Reject(c => c.AwaitHost = false);
            Reject(c => c.Definitions[0].Flags = 0);
            Reject(c => c.Definitions[0].OriginalNetId++);
            Reject(c => c.Definitions[0].ObjectDef = new ObjectDefinitionDto());
            Reject(c => c.Definitions.Add(c.Definitions[0]));
            Reject(c => c.References[0].Detail = "");
            Reject(c => c.References[0].CanonicalKey = " ");
            Reject(c => c.References.Clear());
        }

        [TestCase(AreaRemoval.Upgrade, "Upgrade Tool")]
        [TestCase(AreaRemoval.TransportLine, "Route Tool")]
        public void AuthorReceivesConfirmedRemovalAndStaleProofCannotMatch(AreaRemoval mode, string tool)
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var journal = new ConstructionJournal();
            var cmd = Remove(mode, tool);
            Assert.That(ToolReplayGuard.VerifyDemolition(cmd, _ => true), Is.Not.Null);
            Assert.That(ToolReplayGuard.VerifyDemolition(cmd, _ => false), Is.Null);
            var entry = journal.Append(cmd, c => MessagePackSerializer.Serialize(c, model));
            var copy = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(entry.Receipt, model);
            Assert.That(copy.Removal, Is.EqualTo(mode));
            Assert.That(copy.References[0].Detail, Is.EqualTo("proof"));
            journal.ConfirmRemovals(cmd, _ => false);
            var retry = Remove(mode, tool);
            Assert.That(journal.CheckTargets(retry, _ => false, out _), Is.EqualTo(ConstructionResult.AlreadyRemoved));
            retry.References[0].Detail = "different parent or stops";
            Assert.That(journal.CheckTargets(retry, _ => false, out _), Is.EqualTo(ConstructionResult.Rejected));
        }
    }
}
