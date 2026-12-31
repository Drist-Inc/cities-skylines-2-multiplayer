extern alias ModAssembly;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using CS2M.API.Commands;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Mods;
using CS2M.Util;
using NUnit.Framework;
using Pack = ModAssembly::MessagePack;

namespace CS2M.Test
{
    [NonParallelizable]
    public class CommandProtocolTests
    {
        public enum Paint : byte { Red = 3, Green = 27 }

        public sealed class PaintCommand : CommandBase
        {
            // German and Swedish sort these two keys in opposite order.
            public int Ändring { get; set; }
            public int Zone { get; set; }
            public Paint[] Colors { get; set; }
        }

        public sealed class PaintHandler : CommandHandler<PaintCommand>
        {
            public void DisableRelay() => RelayOnServer = false;
            protected override void Handle(PaintCommand command) { }
        }

        private static CommandModel Build(string culture, params Assembly[] extensions)
        {
            var original = CultureInfo.CurrentCulture;
            try
            {
                var selected = CultureInfo.GetCultureInfo(culture);
                CultureInfo.CurrentCulture = selected;
                var model = CommandModel.Build(extensions);
                Assert.That(CultureInfo.CurrentCulture, Is.EqualTo(selected));
                return model;
            }
            finally { CultureInfo.CurrentCulture = original; }
        }

        [Test]
        public void RepeatedAssembliesAndLocalCultureDoNotChangeModPackets()
        {
            var extension = typeof(PaintCommand).Assembly;
            var a = new CommandInternal(Build("de-DE", extension, typeof(CommandBase).Assembly, extension));
            var b = new CommandInternal(Build("sv-SE", typeof(CommandInternal).Assembly, extension));
            Assert.That(a.WireCapabilities.Single(), Does.StartWith(ModSupport.WirePrefix));
            Assert.That(b.WireCapabilities, Is.EqualTo(a.WireCapabilities));
            Assert.That(b.GetCommandHandler(typeof(PaintCommand)), Is.TypeOf<PaintHandler>());

            var paint = new PaintCommand { SenderId = 4, Ändring = 13, Zone = 42, Colors = new[] { Paint.Green, Paint.Red } };
            byte[] data = a.Serialize(paint);
            Assert.That(b.Serialize(paint), Is.EqualTo(data));
            Assert.That(b.Deserialize(data), Is.EqualTo(paint).UsingPropertiesComparer());
        }

        // Only Colossal.Version's native Unity allocator is unavailable in the test runner.
        private sealed class GameVersion : Pack.Formatters.IMessagePackFormatter<Colossal.Version>
        {
            public void Serialize(ref Pack.MessagePackWriter writer, Colossal.Version value,
                Pack.MessagePackSerializerOptions options) => writer.WriteNil();

            public Colossal.Version Deserialize(ref Pack.MessagePackReader reader, Pack.MessagePackSerializerOptions options)
            {
                reader.ReadNil();
                return default;
            }
        }

        [Test]
        public void CoreAndExtendedModelsCanExchangeHandshakeAndCursorBeforeAgreement()
        {
            var core = Build("de-DE");
            var extended = Build("sv-SE", typeof(PaintCommand).Assembly);
            Assert.That(core.Capabilities, Is.Empty);
            var a = new CommandInternal(core);
            var b = new CommandInternal(extended);
            var cursor = new PlayerCursorCommand { SenderId = 4, Username = "Anna", ToolName = "Net", PosX = -2, PosY = 3, PosZ = 7 };
            Assert.That(a.Serialize(cursor), Is.EqualTo(b.Serialize(cursor)));
            Assert.That(b.Deserialize(a.Serialize(cursor)), Is.EqualTo(cursor).UsingPropertiesComparer());
            var joined = new PreconditionsSuccessCommand { ServerUsername = "Host", AssignedPlayerId = 4, CitySession = "city" };
            Assert.That(a.Deserialize(b.Serialize(joined)), Is.EqualTo(joined).UsingPropertiesComparer());

            Pack.MessagePackSerializerOptions Options(CommandModel model) => model.Options.WithResolver(
                Pack.Resolvers.CompositeResolver.Create(new Pack.Formatters.IMessagePackFormatter[] { new GameVersion() },
                    new[] { model.Options.Resolver }));
            var plain = Options(core);
            var extra = Options(extended);
            var offer = new PreconditionsCheckCommand { Username = "Anna", Mods = extended.Capabilities.ToList() };
            var offered = Pack.MessagePackSerializer.Serialize<CommandBase>(offer, extra);
            var check = (PreconditionsCheckCommand)Pack.MessagePackSerializer.Deserialize<CommandBase>(offered, plain);
            Assert.That(check.Mods, Is.EqualTo(offer.Mods));
            var error = new PreconditionsErrorCommand
            {
                Errors = PreconditionsUtil.Errors.MODS_MISMATCH,
                MissingMods = new() { "Traffic 1.0", "City Pack" }, DifferentBuilds = new() { "Traffic 1.0" }
            };
            var rejected = Pack.MessagePackSerializer.Serialize<CommandBase>(error, plain);
            var response = (PreconditionsErrorCommand)Pack.MessagePackSerializer.Deserialize<CommandBase>(rejected, extra);
            Assert.That(response.Errors, Is.EqualTo(error.Errors));
            Assert.That(response.DifferentBuilds, Is.EqualTo(error.DifferentBuilds));
            Assert.That(response.MissingMods, Is.EqualTo(error.MissingMods));
        }

        [Test]
        public void FingerprintIncludesWireOrderAndDeliveryPolicy()
        {
            var handler = new PaintHandler();
            var handlers = new Dictionary<Type, CommandHandler> { [typeof(PaintCommand)] = handler };
            string Signature(params Type[] order)
            {
                var schema = new CommandSchema();
                schema.Record(typeof(CommandBase), order);
                return schema.Fingerprint(handlers);
            }

            var paint = typeof(PaintCommand);
            var cursor = typeof(PlayerCursorCommand);
            string expected = Signature(cursor, paint);
            Assert.That(Signature(paint, cursor), Is.Not.EqualTo(expected));
            handler.DisableRelay();
            Assert.That(Signature(cursor, paint), Is.Not.EqualTo(expected));
        }
    }
}
