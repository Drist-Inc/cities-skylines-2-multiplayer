using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using CS2M.Networking;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class WorldDeltaFallbackTests
    {
        private const int Block = WorldDownload.BlockSize;
        private const int Raw = 4 * Block;
        private const int FrameSize = Raw + 12;
        private const int Total = 12 + FrameSize;
        private const byte Edges = 0b10001;

        // A Zstd frame with one uncompressed final block. Only blocks 1..3 lie
        // entirely inside the frame. No test needs the game's native codec.
        private static byte[] World(bool changed)
        {
            var data = new byte[Total];
            new Random(1905).NextBytes(data);
            using var writer = new BinaryWriter(new MemoryStream(data));
            writer.Write(0);
            writer.Write(Raw);
            writer.Write(FrameSize);
            writer.Write(0xfd2fb528u);
            writer.Write((byte)0xa0);
            writer.Write(Raw);
            writer.Write((byte)1);
            writer.Write((ushort)(Raw >> 5));
            if (changed)
                for (int i = 1; i <= 3; i++) data[i * Block + 11] ^= 1;
            return data;
        }

        private static byte[][] Split(byte[] world)
        {
            var blocks = new byte[5][];
            for (int i = 0; i < blocks.Length; i++)
            {
                blocks[i] = new byte[Math.Min(Block, Total - i * Block)];
                Buffer.BlockCopy(world, i * Block, blocks[i], 0, blocks[i].Length);
            }
            return blocks;
        }

        private byte[][] _source, _target;
        private byte[] _manifest;
        private WorldDelta _plan;

        [Test]
        public void ModRecordsPreserveFrameDeltaAndStayOutOfNativeCodec()
        {
            byte[] documents = new byte[Block + 13];
            using (var writer = new BinaryWriter(new MemoryStream(documents)))
            {
                writer.Write(Mods.ModDocumentSnapshot.Marker);
                writer.Write(documents.Length - 8);
            }
            WorldSnapshot Capture(byte[][] world)
            {
                var blocks = WorldDownload.WithDocuments(world, documents);
                int length = Total + documents.Length;
                return WorldSnapshot.Capture(blocks, length, WorldDownload.BuildManifest(blocks, length));
            }
            var before = Capture(_source);
            documents[Block] = 3;
            var after = Capture(_target);
            Assert.That(after.Frames, Has.Length.EqualTo(1));
            Assert.That(WorldDelta.Plan(before, after), Is.Not.Null);
            documents[4] ^= 1;
            Assert.That(Capture(_target), Is.Null);
        }

        [SetUp]
        public void SetUp()
        {
            _source = Split(World(false));
            _target = Split(World(true));
            _manifest = WorldDownload.BuildManifest(_target, Total);
            var source = WorldSnapshot.Capture(_source, Total, WorldDownload.BuildManifest(_source, Total));
            var target = WorldSnapshot.Capture(_target, Total, _manifest);
            Assert.That(WorldDelta.Plan(source, source), Is.Null);
            _plan = WorldDelta.Plan(source, target);
            Assert.That(_plan, Is.Not.Null);
        }

        [TestCase(0, int.MaxValue)]  // header past EOF
        [TestCase(4, -1)]            // negative raw size
        [TestCase(8, int.MaxValue)]  // frame past EOF
        [TestCase(12, 0)]            // bad magic
        [TestCase(16, 0xff)]         // unsupported descriptor
        [TestCase(17, Raw - 1)]      // inconsistent content size
        [TestCase(21, 7)]            // reserved block type
        [TestCase(21, Raw << 3)]     // missing final block flag
        [TestCase(21, (Raw + 1) << 3 | 1)]
        public void InvalidSnapshotLayoutDoesNotProduceABase(int offset, int value)
        {
            var world = World(false);
            BitConverter.GetBytes(value).CopyTo(world, offset);
            var blocks = Split(world);
            Assert.That(WorldSnapshot.Capture(blocks, Total, WorldDownload.BuildManifest(blocks, Total)), Is.Null);
        }

        [TestCase("intact")]
        [TestCase("wrong base")]
        [TestCase("truncated offer")]
        [TestCase("partial slot")]
        [TestCase("damaged payload")]
        [TestCase("damaged digest")]
        [TestCase("missing slot")]
        public async Task OnlyAnIntactMatchingDiskBaseEnablesDelta(string mode)
        {
            string directory = Path.Combine(Path.GetTempPath(), "cs2m-delta-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, WorldDownloadCache.FileName);
            var cache = new WorldDownloadCache(directory);
            try
            {
                var previous = await cache.OpenAsync(Total, WorldDownload.BuildManifest(_source, Total));
                for (int i = 0; i < _source.Length; i++) previous.Add(i, _source[i]);
                await cache.FlushAsync();
                var offer = (byte[])_plan.Offer.Clone();
                var bytes = File.ReadAllBytes(path);
                int slot = WorldDownloadCache.SlotSize;
                switch (mode)
                {
                    case "wrong base": offer[0] ^= 1; break;
                    case "truncated offer": Array.Resize(ref offer, offer.Length - 1); break;
                    case "partial slot": Array.Resize(ref bytes, bytes.Length - 1); break;
                    case "damaged payload": bytes[slot + sizeof(int) + WorldDownload.HashSize] ^= 1; break;
                    case "damaged digest": bytes[slot + sizeof(int)] ^= 1; break;
                    case "missing slot": Array.Clear(bytes, slot, sizeof(int)); break;
                }
                File.WriteAllBytes(path, bytes);
                var next = await cache.OpenAsync(Total, _manifest, deltaOffer: offer);
                Assert.That(next.Delta != null, Is.EqualTo(mode == "intact"));
                Assert.That(next.GetHaveBitmap()[0], Is.EqualTo(mode == "partial slot" ? 1 : Edges));
                for (int i = 0; i < _target.Length; i++)
                    if (next.GetBlock(i) == null) next.Add(i, _target[i]);
                var complete = await cache.OpenAsync(Total, _manifest, deltaOffer: _plan.Offer);
                Assert.That(complete.Complete, Is.True);
                Assert.That(complete.Delta, Is.Null);
            }
            finally
            {
                await cache.FlushAsync();
                if (File.Exists(path)) File.Delete(path);
                if (Directory.Exists(directory)) Directory.Delete(directory);
            }
        }

        private static byte[] Response(int index = 0, int offset = 12, int size = FrameSize,
            int raw = Raw, int payload = 2)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(index);
            writer.Write(offset);
            writer.Write(size);
            writer.Write(raw);
            writer.Write(payload);
            writer.Write((byte)42); // Only one byte of a declared two-byte patch.
            return stream.ToArray();
        }

        private void Receive(byte[] data)
        {
            using var stream = new MemoryStream(data);
            _plan.Receive(stream, _plan.Request(new[] { Edges }), Total,
                (_, _) => Assert.Fail("Unexpected block from a failed patch."), _ => { });
        }

        [Test]
        public void InvalidFrameHeadersAreRejectedBeforeReadingOrAllocatingThePayload()
        {
            foreach (var invalid in new[]
            {
                Response(index: -2), Response(index: 1), Response(offset: -1), Response(offset: int.MaxValue),
                Response(size: 3 * Block - 1), Response(size: FrameSize + 1), Response(size: int.MaxValue),
                Response(raw: 0), Response(raw: WorldFrameCodec.MaxRawSize + 1),
                Response(payload: 0), Response(payload: int.MinValue), Response(payload: 2 * 1024 * 1024 + 1),
                Response(raw: Raw + 1, payload: -2)
            }) Assert.Throws<InvalidDataException>(() => Receive(invalid));
        }

        [Test]
        public void TruncatedResponseCannotCommitAnyBlock()
        {
            var response = Response();
            for (int n = 0; n <= response.Length; n++)
            {
                var partial = new byte[n];
                Buffer.BlockCopy(response, 0, partial, 0, n);
                Assert.Throws<EndOfStreamException>(() => Receive(partial));
            }
        }

        [Test]
        public void OfferCoversOnlyWholeBlocksAndCancellationStopsBeforeEncoding()
        {
            for (int i = 0; i < _target.Length; i++)
                Assert.That(_plan.Covers(i), Is.EqualTo(i >= 1 && i <= 3));
            var request = _plan.Request(new[] { Edges });
            _plan.Send(request, _ => Assert.Fail("Cancelled transfer sent data."), () => true);
        }

        private static async Task WaitFor(Func<bool> ready)
        {
            var clock = Stopwatch.StartNew();
            while (!ready() && clock.ElapsedMilliseconds < 5000) await Task.Delay(10);
            Assert.That(ready(), Is.True, "Timed out waiting for the local TCP transfer.");
        }

        [Test]
        public void DeltaOfferIsSingleUseAndIndependentOfRawAccess()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            listener.Stop();
            using var offer = WorldTcp.TryOffer(endpoint.Address, endpoint.Port, _target, _plan);
            Assert.That(offer, Is.Not.Null);
            byte[] request = _plan.Request(new byte[] { 0xff });
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var socket = new TcpClient { ReceiveTimeout = 3000, SendTimeout = 3000 };
                socket.Connect(endpoint);
                using var stream = socket.GetStream();
                stream.Write(request, 0, request.Length);
                using var reader = new BinaryReader(stream);
                if (attempt == 0) Assert.That(reader.ReadInt32(), Is.EqualTo(-1));
                else Assert.That(stream.ReadByte(), Is.EqualTo(-1));
            }
            Assert.That(offer.Opened, Is.Zero);
            using var raw = new TcpClient { ReceiveTimeout = 3000, SendTimeout = 3000 };
            raw.Connect(endpoint);
            using var data = raw.GetStream();
            data.Write(offer.Token, 0, WorldTcp.TokenSize);
            data.WriteByte(0xef); // Request the last block only.
            using var tail = new BinaryReader(data);
            Assert.That(tail.ReadBytes(_target[4].Length), Is.EqualTo(_target[4]));
            Assert.That(offer.Opened, Is.EqualTo(1));
        }

        [TestCase("truncated")]
        [TestCase("invalid")]
        [TestCase("skipped")]
        [TestCase("cancel")]
        public async Task FailedPatchFallsBackToRawTcpForOnlyUnverifiedBlocksUnlessCancelled(string mode)
        {
            var download = new WorldDownload(Total, _manifest) { Delta = _plan };
            download.Add(0, _target[0]);
            download.Add(4, _target[4]);
            var token = new byte[WorldTcp.TokenSize];
            new Random(1234).NextBytes(token);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var receiver = new TcpWorldReceiver((IPEndPoint)listener.LocalEndpoint, token, download);
            try
            {
                await WaitFor(listener.Pending);
                using (var socket = listener.AcceptTcpClient())
                {
                    socket.ReceiveTimeout = socket.SendTimeout = 3000;
                    using var stream = socket.GetStream();
                    using var reader = new BinaryReader(stream);
                    var request = _plan.Request(new[] { Edges });
                    Assert.That(reader.ReadBytes(request.Length), Is.EqualTo(request));
                    if (mode == "cancel")
                    {
                        receiver.Stop();
                        await WaitFor(() => receiver.Done);
                        Assert.That(receiver.Error, Is.Null);
                        Assert.That(receiver.Connections, Is.EqualTo(1));
                        Assert.That(download.GetHaveBitmap(), Is.EqualTo(new[] { Edges }));
                        Assert.That(listener.Pending(), Is.False);
                        return;
                    }
                    var response = mode == "skipped" ? BitConverter.GetBytes(-1) :
                        mode == "invalid" ? Response(payload: int.MinValue) : Response();
                    stream.Write(response, 0, response.Length);
                }
                await WaitFor(listener.Pending);
                using (var socket = listener.AcceptTcpClient())
                {
                    socket.ReceiveTimeout = socket.SendTimeout = 3000;
                    using var stream = socket.GetStream();
                    using var reader = new BinaryReader(stream);
                    Assert.That(reader.ReadBytes(token.Length), Is.EqualTo(token));
                    Assert.That(reader.ReadByte() & 31, Is.EqualTo(Edges));
                    for (int i = 1; i <= 3; i++) stream.Write(_target[i], 0, Block);
                }
                await WaitFor(() => receiver.Done);
                Assert.That(receiver.Error, Is.Null);
                Assert.That(receiver.PatchError == null, Is.EqualTo(mode == "skipped"));
                Assert.That(receiver.Connections, Is.EqualTo(2));
                Assert.That(receiver.PatchedBytes, Is.Zero);
                Assert.That(download.Complete, Is.True);
                for (int i = 0; i < _target.Length; i++) Assert.That(download.GetBlock(i), Is.EqualTo(_target[i]));
            }
            finally
            {
                receiver.Stop();
                listener.Stop();
            }
        }
    }
}
