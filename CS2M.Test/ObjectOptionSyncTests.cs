extern alias MsgPack;
using CS2M.API.Commands;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Systems;
using Game.Objects;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Unity.Entities;

namespace CS2M.Test
{
    public class ObjectOptionSyncTests
    {
        private static ToolActionCommand Request(ObjectOption option = ObjectOption.TransformLock, bool previous = false)
            => new()
            {
                EditKind = DirectEditKind.ObjectOption, ToolName = "Anarchy", AwaitHost = true,
                References = { new EntityNetIdBinding { NetId = 7, CanonicalKey = "object", Detail = "proof" } },
                Definitions =
                {
                    new SerializedToolDefinition
                    {
                        OriginalNetId = 7,
                        OptionChange = new ObjectOptionEdit { Option = option, Previous = previous, Desired = !previous }
                    }
                }
            };

        [TestCase(ObjectOption.TransformLock, true)]
        [TestCase(ObjectOption.PreventOverride, false)]
        public void WirePreservesBothStatesAndUsesTheOperationKind(ObjectOption option, bool previous)
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            CommandBase action = Request(option, previous);
            var copy = (ToolActionCommand)MessagePackSerializer.Deserialize<CommandBase>(
                MessagePackSerializer.Serialize(action, model), model);
            copy.ToolName = "Object";
            Assert.That(new ToolReplayGuard().GetRejection(copy), Is.Null);
            var edit = copy.Definitions[0].OptionChange;
            Assert.That(edit.Option, Is.EqualTo(option));
            Assert.That(edit.Previous, Is.EqualTo(previous));
            Assert.That(edit.Desired, Is.EqualTo(!previous));
        }

        [TestCase("missing option")]
        [TestCase("missing previous")]
        [TestCase("missing desired")]
        [TestCase("unknown option")]
        [TestCase("no change")]
        [TestCase("mixed edit")]
        [TestCase("wrong kind")]
        [TestCase("no identity")]
        [TestCase("wrong identity")]
        [TestCase("second target")]
        [TestCase("client applied")]
        public void InvalidPanelEditCannotReachAnarchy(string mode)
        {
            var request = Request();
            var def = request.Definitions[0];
            switch (mode)
            {
                case "missing option": def.OptionChange = null; break;
                case "missing previous": def.OptionChange.Previous = null; break;
                case "missing desired": def.OptionChange.Desired = null; break;
                case "unknown option": def.OptionChange.Option = (ObjectOption)255; break;
                case "no change": def.OptionChange.Desired = def.OptionChange.Previous; break;
                case "mixed edit": def.ObjectDef = new ObjectDefinitionDto(); break;
                case "wrong kind": request.EditKind = DirectEditKind.None; break;
                case "no identity": request.References[0].Detail = null; break;
                case "wrong identity": request.References[0].NetId++; break;
                case "second target": request.Definitions.Add(Request().Definitions[0]); break;
                case "client applied": request.AwaitHost = false; break;
            }
            Assert.That(ObjectOptionSync.Validate(request), Is.Not.Null);
            Assert.That(new ToolReplayGuard().GetRejection(request), Is.Not.Null);
        }

        // Simulate the bridge's overloads without installing a mod or touching an ECS world.
        private sealed class Panel
        {
            public Entity m_PreviouslySelectedEntity = Entity.Null;
        }

        private static class Api
        {
            public static ComponentType GetAnarchyComponentType() => default;
            public static ComponentType GetTransformLockComponentType() => default;
            public static bool TryAddAnarchyComponent(Entity entity) => true;
            public static bool TryAddTransformLockComponent(Entity entity, Transform transform) => true;
            public static bool TryUpdateTransformLockComponent(Entity entity, Transform transform) =>
                entity.Index == 15 && transform.m_Position.y == 42f;
            public static void RemoveAnarchyComponent(Entity entity) { }
            public static void RemoveAnarchyComponent(EntityQuery query) { }
            public static void RemoveTransformLockComponent(Entity entity) { }
            public static void RemoveTransformLockComponent(EntityQuery query) { }
        }

        [Test]
        public void BindsExactBridgeSignaturesAndTheGamesSelectionGetter()
        {
            var bridge = new AnarchyBridge(typeof(Api), typeof(Panel));
            var transform = new Transform();
            transform.m_Position.y = 42f;
            Assert.That(bridge.UpdateLock(new Entity { Index = 15 }, transform), Is.True);
            Assert.That(bridge.UpdateLock(Entity.Null, transform), Is.False);
        }
    }
}
