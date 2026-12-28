#if NET8_0_OR_GREATER
extern alias ModAssembly;
extern alias MsgPack;
using System;
using System.Diagnostics;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using MsgPack::MessagePack;
using MsgPack::MessagePack.Attributeless;
using NUnit.Framework;
using Reader = ModAssembly::LiteNetLib.Utils.NetDataReader;

namespace CS2M.Test
{
    [NonParallelizable]
    public class GameplayCostTests
    {
        [Test, Explicit("CPU and allocations for one receive or one host lookup. Run in Release.")]
        public void MeasureGameplayCosts()
        {
            var model = MessagePackSerializerOptions.Standard.Configure()
                .BetterGraphOf(typeof(CommandBase), typeof(CommandBase).Assembly, typeof(ToolActionCommand).Assembly)
                .Build();
            var cursor = new PlayerCursorCommand { SenderId = 1, PosX = 12, PosY = 3, PosZ = 87, Username = "Player", ToolName = "Net Tool" };
            byte[] Encode(CommandBase command) => MessagePackSerializer.Serialize(command, model);
            int withTool = Encode(cursor).Length;
            cursor.ToolName = null;
            TestContext.Progress.WriteLine($"CURSOR tool={withTool} noTool={Encode(cursor).Length}");
            cursor.ToolName = "Net Tool";

            void Receive(string name, CommandBase command, int iterations)
            {
                var payload = Encode(command);
                var data = new byte[payload.Length + 19];
                payload.CopyTo(data, 7);
                var reader = new Reader();
                Measure(name, iterations, () =>
                {
                    reader.SetSource(data, 7, 7 + payload.Length);
                    var segment = reader.GetRemainingBytesSegment();
                    return MessagePackSerializer.Deserialize<CommandBase>(segment, model) != null;
                });
            }

            Receive("cursor", cursor, 20000);
            var edit = new ToolActionCommand { SenderId = 1, AwaitHost = true, ToolName = "Net Tool" };
            for (uint i = 1; i <= 32; ++i)
                edit.AssignedBindings.Add(new EntityNetIdBinding { NetId = i, CanonicalKey = $"Edge|Alley|{i}|0|12" });
            Receive("bindings32", edit, 1500);
            Receive("block", new WorldTransferCommand { Kind = WorldTransferKind.Block, Payload = new byte[WorldDownload.BlockSize] }, 128);

            foreach (int count in new[] { 16, 512 })
            {
                var journal = new ConstructionJournal();
                var packet = new byte[64];
                for (uint i = 1; i <= count; ++i)
                {
                    edit.ActionSeq = i;
                    journal.Append(edit, _ => packet);
                }
                Measure("new" + count, 20000, () => !journal.TryGetReceipt(1, 2000, out _));
                Measure("repeat" + count, 20000, () => journal.TryGetReceipt(1, (uint)count, out var r) && r == packet);
            }
        }

        private static void Measure(string name, int iterations, Func<bool> step)
        {
            double[] times = new double[21];
            long total = 0;
            int successes = 0;
            for (int round = -5; round < times.Length; round++)
            {
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < iterations; ++i)
                    if (step()) ++successes;
                long ticks = Stopwatch.GetTimestamp() - start;
                if (round < 0) continue;
                total += GC.GetAllocatedBytesForCurrentThread() - bytes;
                times[round] = ticks * (1e9 / Stopwatch.Frequency) / iterations;
            }
            Assert.That(successes, Is.EqualTo(iterations * (times.Length + 5)));
            Array.Sort(times);
            TestContext.Progress.WriteLine(FormattableString.Invariant(
                $"COST {name} n={iterations} median={times[10]:F2} p95={times[19]:F2} bytes={total / (times.Length * iterations)}"));
        }
    }
}
#endif
