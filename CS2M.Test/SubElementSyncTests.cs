extern alias MsgPack;
extern alias ModAssembly;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Systems;
using Game.Input;
using Game.Tools;
using ModAssembly::HarmonyLib;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;

namespace CS2M.Test
{
    public class SubElementSyncTests
    {
        private static readonly string Fence = Convert.ToBase64String(SubElementSync.State(new[] { "fence" }));

        private static EntityNetIdBinding Proof(ulong id) =>
            new() { NetId = id, CanonicalKey = "object" + id, Detail = "proof" + id };

        private static ToolActionCommand Request(bool reset = false, bool fence = false)
        {
            var edit = new SubElementEdit
            {
                Reset = reset, Suppress = reset ? SubElementGroup.None : SubElementGroup.Selected,
                State = SubElementSync.State(new[] { "owner", "oldRecord" }),
                Targets = reset || fence ? Array.Empty<ulong>() : new ulong[] { 22 },
                Fences = fence ? new[] { Fence } : Array.Empty<string>()
            };
            var cmd = new ToolActionCommand
            {
                ToolName = SubElementSync.Tool, AwaitHost = true, EditKind = DirectEditKind.SubElement,
                Definitions = { new SerializedToolDefinition { OriginalNetId = 11, SubElement = edit } },
                References = { Proof(11) }
            };
            if (!reset && !fence) cmd.References.Add(Proof(22));
            return cmd;
        }

        [Test]
        public void OnlyTheHostJournalCanAssignRegeneratedChildren()
        {
            var guard = new ToolReplayGuard();
            var cmd = Request(reset: true);
            cmd.AssignedBindings.Add(Proof(42));
            Assert.That(guard.GetRejection(cmd, true), Is.Not.Null);
            cmd.Revision = 8;
            Assert.That(guard.GetRejection(cmd), Is.Null);
            cmd.AssignedBindings.Add(Proof(42));
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd.AssignedBindings[1] = Proof(11);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd.AssignedBindings[1] = Proof(0);
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
            cmd.AssignedBindings[1] = new EntityNetIdBinding { NetId = 43 };
            Assert.That(guard.GetRejection(cmd), Is.Not.Null);
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void RoundTripRequiresHostAndPreservesOwnerRelativePath(bool reset, bool fence)
        {
            var options = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var request = Request(reset, fence);
            var bytes = MessagePackSerializer.Serialize<CommandBase>(request, options);
            var replay = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(bytes, options);
            Assert.That(new ToolReplayGuard().GetRejection(replay, true), Is.Null);
            var edit = replay.Definitions[0].SubElement;
            Assert.That(edit.Reset, Is.EqualTo(reset));
            Assert.That(edit.Targets, Is.EqualTo(request.Definitions[0].SubElement.Targets));
            Assert.That(edit.Fences, Is.EqualTo(request.Definitions[0].SubElement.Fences));
            Assert.That(edit.State, Is.EqualTo(request.Definitions[0].SubElement.State));
            Assert.That(edit.Suppress, Is.EqualTo(request.Definitions[0].SubElement.Suppress));
            replay.AwaitHost = false;
            Assert.That(new ToolReplayGuard().GetRejection(replay, true), Is.Not.Null);
        }

        [TestCase("owner as child")]
        [TestCase("missing target")]
        [TestCase("repeated child")]
        [TestCase("repeated lane")]
        [TestCase("invalid lane")]
        [TestCase("missing owner")]
        [TestCase("stale record")]
        [TestCase("missing path")]
        [TestCase("unknown selection")]
        [TestCase("mixed lane")]
        [TestCase("reset targets")]
        [TestCase("reset suppression")]
        [TestCase("without proof")]
        [TestCase("delete flag")]
        [TestCase("move payload")]
        [TestCase("vanilla replay")]
        [TestCase("invalid junction")]
        [TestCase("invalid detail")]
        [TestCase("too many targets")]
        public void RejectsUnprovenOrMixedActions(string mode)
        {
            var cmd = Request(reset: mode == "reset suppression", fence: mode is "repeated lane" or "invalid lane");
            var d = cmd.Definitions[0];
            var edit = d.SubElement;
            switch (mode)
            {
                case "owner as child": edit.Targets = new ulong[] { 11 }; break;
                case "missing target": cmd.References.RemoveAt(1); break;
                case "repeated child": edit.Targets = new ulong[] { 22, 22 }; break;
                case "repeated lane": edit.Fences = new[] { Fence, Fence }; break;
                case "invalid lane": edit.Fences = new[] { new string('*', 43) + "=" }; break;
                case "missing owner": cmd.References.RemoveAt(0); break;
                case "stale record": edit.State = new byte[31]; break;
                case "missing path": edit.Targets = Array.Empty<ulong>(); break;
                case "unknown selection": edit.Suppress = (SubElementGroup)255; break;
                case "mixed lane": edit.Fences = new[] { Fence }; break;
                case "reset targets": edit.Reset = true; break;
                case "reset suppression": edit.Suppress = SubElementGroup.Trees; break;
                case "without proof": edit.State = null; break;
                case "delete flag": d.Flags = (uint)CreationFlags.Delete; break;
                case "move payload": d.Move = new MoveProperties(); break;
                case "vanilla replay": cmd.EditKind = DirectEditKind.None; break;
                case "invalid junction": cmd.References[1].Witness = new RoadWitness(); break;
                case "invalid detail": cmd.References[1].Detail = null; break;
                case "too many targets": edit.Targets = new ulong[DirectEdits.Limit + 1]; break;
                default: Assert.Fail(mode); break;
            }
            Assert.That(new ToolReplayGuard().GetRejection(cmd, true), Is.Not.Null);
        }

        [Test]
        public void RebuildMustConfirmTheWholeSetIncludingTheAdjacentPath()
        {
            var cmd = Request();
            EntityNetIdBinding Junction(float p) => new()
            {
                NetId = 33, CanonicalKey = "junction",
                Witness = new RoadWitness { Context = new byte[32], Points = new[] { p, 0f, 0f } }
            };
            var actual = new Dictionary<ulong, EntityNetIdBinding> { [22] = Proof(22), [11] = Proof(11) };
            cmd.References.Add(Junction(0));
            Assert.That(SubElementSync.Matches(cmd.References, actual), Is.False);
            actual.Add(33, Junction(0.01f));
            Assert.That(SubElementSync.Matches(cmd.References, actual), Is.True);
            actual[33] = Junction(1f);
            Assert.That(SubElementSync.Matches(cmd.References, actual), Is.False);
            actual[33] = Junction(0f);
            actual[22].Detail = "different owner";
            Assert.That(SubElementSync.Matches(cmd.References, actual), Is.False);
            actual[22] = Proof(22);
            actual.Add(44, Proof(44));
            Assert.That(SubElementSync.Matches(cmd.References, actual), Is.False);
        }

        [Test]
        public void EvidenceIncludesEveryRecordAndLinkWithoutDependingOnBufferOrder()
        {
            var parts = new[] { "owner/1", "before/tree", "before/tree", "join/1/2/3/4" };
            var expected = SubElementSync.State(parts);
            Assert.That(SubElementSync.State(parts.Reverse()), Is.EqualTo(expected));
            Assert.That(SubElementSync.State(parts.Distinct()), Is.Not.EqualTo(expected));
            parts[3] = "join/1/2/4/3";
            Assert.That(SubElementSync.State(parts), Is.Not.EqualTo(expected));
            Assert.That(SubElementSync.State(new[] { "a", "bc" }), Is.Not.EqualTo(SubElementSync.State(new[] { "ab", "c" })));
        }

#if NET472
        [Test]
        public void BothWriteBranchesMustBeInterceptedExactlyOnce()
        {
            var getter = AccessTools.PropertyGetter(typeof(ToolBaseSystem), "applyAction");
            var check = typeof(IProxyAction).GetMethod("WasPressedThisFrame");
            var code = new List<CodeInstruction>();
            for (int i = 0; i < 2; i++)
            {
                code.Add(new CodeInstruction(OpCodes.Call, getter));
                code.Add(new CodeInstruction(OpCodes.Callvirt, check));
            }
            var hooks = SubElementPatches.RouteInput(code).Select(op => op.operand).OfType<MethodInfo>()
                .Where(m => m.DeclaringType == typeof(SubElementPatches)).Select(m => m.Name).ToArray();
            Assert.That(hooks, Is.EqualTo(new[] { "Reset", "Remove" }));
            Assert.Throws<NotSupportedException>(() => SubElementPatches.RouteInput(code.Take(2)).ToArray());
            Assert.Throws<NotSupportedException>(() => SubElementPatches.RouteInput(code.Concat(code)).ToArray());
            code[0] = new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(ToolBaseSystem), "secondaryApplyAction"));
            Assert.Throws<NotSupportedException>(() => SubElementPatches.RouteInput(code).ToArray());
        }
#endif
    }
}
