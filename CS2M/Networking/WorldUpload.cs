using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CS2M.API.Commands;
using CS2M.Commands.Data.Internal;
using LiteNetLib;

namespace CS2M.Networking
{
    // One instance per peer and snapshot. Wait for the client's bitmap before sending data.
    internal sealed class WorldUpload
    {
        private readonly TaskCompletionSource<byte[]> _have =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new();
        private int _bitmapLength;
        // Only the main thread records and delivers edits. The map sender runs separately.
        private readonly Queue<byte[]> _edits = new();
        private const int MaxEditBytes = 16 * 1024 * 1024;
        private int _queuedBytes;
        private bool _snapshotWritten;
        public long SnapshotRevision { get; private set; }

        public int Id { get; }
        public bool Ready => _have.Task.Status == TaskStatus.RanToCompletion;

        public WorldUpload(int id) => Id = id;

        public void MarkSnapshotWritten(long revision = 0)
        {
            if (_snapshotWritten) return;
            SnapshotRevision = revision;
            _snapshotWritten = true;
        }

        public bool QueueEdit(byte[] packet)
        {
            // Until the registry is serialized, committed edits are part of the save.
            if (!_snapshotWritten || _stop.IsCancellationRequested) return true;
            if (packet.Length > MaxEditBytes - _queuedBytes) return false;
            _edits.Enqueue(packet);
            _queuedBytes += packet.Length;
            return true;
        }

        public bool Finish(int transferId, Action<byte[]> send, out int sent)
        {
            sent = 0;
            if (transferId != Id || !Ready || !_snapshotWritten || _stop.IsCancellationRequested)
                return false;

            while (_edits.Count > 0)
            {
                send(_edits.Dequeue());
                sent++;
            }
            Cancel();
            return true;
        }

        public void Cancel()
        {
            _stop.Cancel();
            _have.TrySetCanceled();
            _edits.Clear();
            _queuedBytes = 0;
        }

        public void AcceptHave(WorldTransferCommand cmd)
        {
            if (cmd.TransferId != Id || _bitmapLength == 0 || cmd.Kind != WorldTransferKind.Have)
                return;

            if (cmd.Payload?.Length != _bitmapLength)
                _have.TrySetException(new InvalidDataException("Invalid world block bitmap."));
            else
                _have.TrySetResult(cmd.Payload);
        }

        public WorldTransferCommand Prepare(IReadOnlyList<byte[]> blocks, int length)
        {
            var hashes = WorldDownload.BuildManifest(blocks, length);
            _bitmapLength = (blocks.Count + 7) / 8;
            return new WorldTransferCommand
            {
                Kind = WorldTransferKind.Manifest,
                SnapshotRevision = SnapshotRevision,
                TransferId = Id,
                TotalBytes = length,
                Payload = hashes
            };
        }

        public static byte Channel(int lane) =>
            lane == 0 ? (byte)DeliveryChannel.WorldTransfer : (byte)(2 + lane);

        public async Task<string> SendAsync(NetPeer peer, IReadOnlyList<byte[]> blocks,
            Func<WorldTransferCommand, byte[]> serialize)
        {
            var token = _stop.Token;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                if (await Task.WhenAny(_have.Task, Task.Delay(60000, timeout.Token)).ConfigureAwait(false) != _have.Task)
                {
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("Client did not acknowledge the map manifest.");
                }
                timeout.Cancel();
            }

            var have = await _have.Task.ConfigureAwait(false);
            var timer = Stopwatch.StartNew();
            var pacer = new WorldTransferPacer();
            Func<int, int> queued = lane => peer.GetPacketsCountInReliableQueue(Channel(lane), true);
            long bytes = 0;
            int sent = 0, compressed = 0, maxLanes = 1;
            for (int i = 0; i < blocks.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if ((have[i >> 3] & (1 << (i & 7))) != 0) continue;

                var cmd = EncodeBlock(Id, i, blocks[i]);
                byte[] packet = serialize(cmd);
                int lane;
                while (true)
                {
                    if (peer.ConnectionState != ConnectionState.Connected)
                        throw new OperationCanceledException("Peer disconnected.");
                    lane = pacer.SelectLane(timer.ElapsedMilliseconds, peer.RoundTripTime, peer.Statistics.PacketLoss, queued);
                    if (lane >= 0) break;
                    await Task.Delay(1, token).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();
                peer.Send(packet, Channel(lane), DeliveryMethod.ReliableOrdered);
                maxLanes = Math.Max(maxLanes, pacer.LaneCount);
                bytes += packet.Length;
                sent++;
                if (cmd.Compressed) compressed++;
            }

            return $"[WorldTransfer] #{Id} queued {sent}/{blocks.Count} blocks ({bytes} bytes, {compressed} LZ4) " +
                     $"in {timer.ElapsedMilliseconds}ms, peak lanes={maxLanes}, RTT={peer.RoundTripTime}ms, MTU={peer.Mtu}";
        }

        internal static WorldTransferCommand EncodeBlock(int id, int index, byte[] block)
        {
            byte[] data = WorldBlockCodec.Encode(block, out bool compressed);
            return new WorldTransferCommand
            {
                Kind = WorldTransferKind.Block,
                TransferId = id,
                BlockIndex = index,
                Payload = data,
                Compressed = compressed
            };
        }
    }
}
