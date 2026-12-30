extern alias MsgPack;
using System;
using System.Diagnostics;
using System.IO;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Systems;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using MsgPack::MessagePack.Resolvers;
using NUnit.Framework;
using ProtoBuf.Meta;
using Unity.Mathematics;

namespace CS2M.Test
{
    [NonParallelizable]
    public class ProtocolComparisonTests
    {
        private const int Rounds = 11;

        [Test, Explicit("Local serializer comparison. Run in Release outside the game.")]
        public void CompareCommandCodecs()
        {
            var resolver = CompositeResolver.Create(
                ColossalResolver.Instance,
                MsgPack::MessagePack.Unity.Extension.UnityBlitResolver.Instance,
                MsgPack::MessagePack.Unity.UnityResolver.Instance,
                StandardResolver.Instance);
            // Use the test assembly's copy of the CS2M graph builder. The game DLL
            // embeds another copy of MessagePack and System.Memory on net472.
            var options = MessagePackSerializerOptions.Standard.WithResolver(resolver).Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly,
                    typeof(PlayerCursorCommand).Assembly, new BaseGameConnection().CommandAssemblies[0])
                .Build();
            var proto = CreateProtobufModel();

            TestContext.Progress.WriteLine($"CLR {Environment.Version}, {Rounds} batches after warmup. " +
                "Both codecs include CommandBase, SenderId and subtype. Reusable MemoryStream per codec. " +
                "Excludes transport framing, final buffer copy, compression and simulation.");

            void Compare(string name, CommandBase command, int iterations)
            {
                using var packed = new MemoryStream(WorldDownload.BlockSize * 2);
                using var protobuf = new MemoryStream(WorldDownload.BlockSize * 2);
                void WriteMessagePack()
                {
                    packed.SetLength(0);
                    MessagePackSerializer.Serialize<CommandBase>(packed, command, options);
                }
                void WriteProtobuf()
                {
                    protobuf.SetLength(0);
                    proto.Serialize<CommandBase>(protobuf, command);
                }
                CommandBase ReadMessagePack()
                {
                    packed.Position = 0;
                    return MessagePackSerializer.Deserialize<CommandBase>(packed, options);
                }
                CommandBase ReadProtobuf()
                {
                    protobuf.Position = 0;
                    return proto.Deserialize<CommandBase>(protobuf);
                }

                WriteMessagePack();
                WriteProtobuf();
                CheckValues(command, ReadMessagePack());
                CheckValues(command, ReadProtobuf());

                var encode = CompareBatches(WriteMessagePack, WriteProtobuf, iterations);
                var decode = CompareBatches(() => ReadMessagePack(), () => ReadProtobuf(), iterations);
                void Report(string codec, long bytes, double write, double read) =>
                    TestContext.Progress.WriteLine(FormattableString.Invariant(
                        $"{name} {codec} bytes={bytes} median_encode_ns={write:F1} median_decode_ns={read:F1} iterations={iterations}"));
                Report("MessagePack", packed.Length, encode.Pack, decode.Pack);
                Report("protobuf-net", protobuf.Length, encode.Proto, decode.Proto);
            }

            Compare("cursor", new PlayerCursorCommand
            {
                SenderId = 2, Username = "Player", ToolName = null,
                PosX = -584.21594f, PosY = 473.476f, PosZ = -870.2379f
            }, 10000);

            var batch = new ToolPreviewBatch();
            for (int i = 0; i < 12; i++)
                batch.Point(new float3(-813.25f + i * 4, 518.8384f, 90.75f), 2.85f, false);
            var preview = batch.Update(0);
            preview.SenderId = 2;
            preview.Sequence = 3104;
            Assert.That(preview.IsValid(), Is.True);
            Assert.That(preview.Data, Has.Length.EqualTo(ToolPreviewBatch.PageSize));
            Compare("preview_12_points", preview, 2000);

            // This is the command used for a block over LiteNetLib, not the separate TCP frame.
            var block = new byte[WorldDownload.BlockSize];
            new System.Random(42).NextBytes(block);
            Compare("world_block_raw", new WorldTransferCommand
            {
                SenderId = 0, Kind = WorldTransferKind.Block, TransferId = 17381,
                BlockIndex = 127, Compressed = false, Payload = block
            }, 256);
        }

        // A candidate protobuf schema on the same production DTOs. No projection or
        // DTO conversions are timed. Small tags and packed floats favor compact packets.
        private static RuntimeTypeModel CreateProtobufModel()
        {
            var model = RuntimeTypeModel.Create();
            var root = model.Add(typeof(CommandBase), false);
            root.Add(1, nameof(CommandBase.SenderId));
            model.Add(typeof(PlayerCursorCommand), false)
                .Add(1, nameof(PlayerCursorCommand.Username))
                .Add(2, nameof(PlayerCursorCommand.ToolName))
                .Add(3, nameof(PlayerCursorCommand.PosX))
                .Add(4, nameof(PlayerCursorCommand.PosY))
                .Add(5, nameof(PlayerCursorCommand.PosZ));
            model.Add(typeof(PlayerToolPreviewCommand), false)
                .Add(1, nameof(PlayerToolPreviewCommand.Sequence))
                .Add(2, nameof(PlayerToolPreviewCommand.Page))
                .Add(3, nameof(PlayerToolPreviewCommand.Pages))
                .AddField(4, nameof(PlayerToolPreviewCommand.Data)).IsPacked = true;
            model.Add(typeof(WorldManifest), false)
                .Add(1, nameof(WorldManifest.SnapshotRevision))
                .Add(2, nameof(WorldManifest.TotalBytes))
                .Add(3, nameof(WorldManifest.Prefixes));
            model.Add(typeof(WorldTransferCommand), false)
                .Add(1, nameof(WorldTransferCommand.Kind))
                .Add(2, nameof(WorldTransferCommand.TransferId))
                .Add(3, nameof(WorldTransferCommand.Manifest))
                .Add(4, nameof(WorldTransferCommand.BlockIndex))
                .Add(5, nameof(WorldTransferCommand.Compressed))
                .Add(6, nameof(WorldTransferCommand.TcpToken))
                .Add(7, nameof(WorldTransferCommand.Payload));
            root.AddSubType(2, typeof(PlayerCursorCommand))
                .AddSubType(3, typeof(PlayerToolPreviewCommand))
                .AddSubType(4, typeof(WorldTransferCommand));
            return model;
        }

        private static void CheckValues(CommandBase original, CommandBase decoded)
        {
            Assert.That(decoded, Is.TypeOf(original.GetType()));
            foreach (var property in original.GetType().GetProperties())
                Assert.That(property.GetValue(decoded), Is.EqualTo(property.GetValue(original)), property.Name);
        }

        private static (double Pack, double Proto) CompareBatches(Action pack, Action proto, int iterations)
        {
            double Measure(Action action)
            {
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < iterations; i++) action();
                return (Stopwatch.GetTimestamp() - start) * 1e9 / Stopwatch.Frequency / iterations;
            }

            Measure(pack);
            Measure(proto);
            var a = new double[Rounds];
            var b = new double[Rounds];
            for (int i = 0; i < Rounds; i++)
            {
                if (i % 2 == 0) a[i] = Measure(pack);
                b[i] = Measure(proto);
                if (i % 2 != 0) a[i] = Measure(pack);
            }
            Array.Sort(a);
            Array.Sort(b);
            return (a[Rounds / 2], b[Rounds / 2]);
        }
    }
}
