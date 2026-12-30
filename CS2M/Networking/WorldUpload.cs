using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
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
        private readonly WorldTransferDeadline _deadline = new();
        private volatile int _bitmapLength;
        private volatile WorldTcp _tcp;
        private volatile int _sentBlocks;
        private volatile int _usedLanes;
        private int _closed;
        // Only the main thread records and delivers edits. The map sender runs separately.
        private readonly WorldEditQueue _edits;
        internal const int BatchBytes = 256 * 1024;
        internal const int BatchPackets = 64;
        private bool _finishing;
        private int _sentEdits;
        private int _lastEditCount = -1;
        private int _lastQueued;
        private long _lastDrainProgress;
        internal bool Draining { get; private set; }
        internal bool AwaitingAck { get; private set; }
        internal string RefreshReason => _edits.Failure;
        private bool _snapshotWritten;
        public long SnapshotRevision { get; private set; }
        internal WorldSnapshot Snapshot { get; private set; }
        private WorldDelta _delta;
        internal WorldTransferCommand DeltaOffer { get; private set; }

        public int Id { get; }
        public bool Ready => _have.Task.Status == TaskStatus.RanToCompletion;
        internal CancellationToken Stopped => _stop.Token;

        public WorldUpload(int id, Func<Stream> openSpill = null)
        {
            Id = id;
            _edits = new WorldEditQueue(openSpill);
        }

        internal string ExpireIfIdle(long elapsedMs, NetPeer peer, bool allBlocksSent)
        {
            if (_stop.IsCancellationRequested) return null;
            string reason;
            if (Draining)
            {
                int queued = peer.GetPacketsCountInReliableQueue((byte)DeliveryChannel.Gameplay, true);
                if (_lastEditCount != _sentEdits || queued < _lastQueued) _lastDrainProgress = elapsedMs;
                _lastEditCount = _sentEdits;
                _lastQueued = queued;
                reason = elapsedMs - _lastDrainProgress >= WorldTransferDeadline.DownloadIdleMs ?
                    "sending pending edits" : null;
            }
            else
            {
                int queued = 0;
                for (int lane = 0; lane < _usedLanes; lane++)
                    queued += peer.GetPacketsCountInReliableQueue(Channel(lane), true);
                reason = _deadline.Expired(elapsedMs, _bitmapLength != 0, Ready,
                    _tcp?.Written ?? 0, _sentBlocks, queued, allBlocksSent);
            }
            if (reason == null || Interlocked.CompareExchange(ref _closed, 1, 0) != 0)
                return null;
            Cancel();
            return reason;
        }

        // A document snapshot is taken before the game starts serializing its
        // registry. If a change slipped in, retry before buffering later edits.
        internal bool MarkSnapshotWritten(long revision = 0, long? documentRevision = null)
        {
            if (_snapshotWritten || _stop.IsCancellationRequested ||
                (documentRevision.HasValue && documentRevision.Value != revision)) return false;
            SnapshotRevision = revision;
            _snapshotWritten = true;
            return true;
        }

        public bool QueueEdit(byte[] packet)
        {
            // Until the registry is serialized, committed edits are part of the save.
            if (!_snapshotWritten || _stop.IsCancellationRequested) return true;
            return _edits.Enqueue(packet);
        }

        public bool Finish(int transferId, Action<byte[]> send, out int sent, Func<bool> canSend = null)
        {
            sent = 0;
            if (transferId != Id || !Ready || !_snapshotWritten || _closed != 0 || _finishing || AwaitingAck) return false;
            // Only a matching ClientLevelLoaded can start the flush. The client
            // can now accept a replacement manifest if storage failed.
            Draining = _finishing = true;
            try
            {
                int packets = 0, bytes = 0;
                while (_edits.HasPackets)
                {
                    if (canSend != null && (packets >= BatchPackets || bytes >= BatchBytes || !canSend()))
                    {
                        AwaitingAck = packets != 0;
                        return false;
                    }
                    if (!_edits.TryTake(out var packet)) return false;
                    send(packet);
                    sent = ++_sentEdits;
                    if (_stop.IsCancellationRequested) return false;
                    ++packets;
                    bytes += packet.Length;
                }
                if (RefreshReason != null || _stop.IsCancellationRequested) return false;
                sent = _sentEdits;
                Cancel();
                return true;
            }
            catch
            {
                Cancel();
                throw;
            }
            finally { _finishing = false; }
        }

        internal void Acknowledge(int transferId, int sent, bool panelLimit = false)
        {
            if (!AwaitingAck || transferId != Id || sent != _sentEdits) return;
            if (panelLimit) _edits.Fail("pending client panels blocked by a missing revision");
            AwaitingAck = false;
        }

        public void Cancel()
        {
            Interlocked.Exchange(ref _closed, 1);
            _stop.Cancel();
            _tcp?.Dispose();
            _have.TrySetCanceled();
            Draining = AwaitingAck = false;
            _edits.Dispose();
        }

        public void AcceptHave(WorldTransferCommand cmd)
        {
            if (cmd.TransferId != Id || _bitmapLength == 0 || cmd.Kind != WorldTransferKind.Have)
                return;

            // This bitmap supersedes the earlier TCP request, including partial downloads.
            _tcp?.Dispose();
            if (cmd.Payload?.Length != _bitmapLength)
                _have.TrySetException(new InvalidDataException("Invalid world block bitmap."));
            else
                _have.TrySetResult(cmd.Payload);
        }

        public bool OfferTcp(WorldTransferCommand manifest, IPAddress peer, int serverPort,
            IReadOnlyList<byte[]> blocks)
        {
            if (manifest == null || manifest.Kind != WorldTransferKind.Manifest || manifest.TransferId != Id ||
                _tcp != null || _bitmapLength == 0 || _stop.IsCancellationRequested || _have.Task.IsCompleted)
                return false;
            _tcp = WorldTcp.TryOffer(peer, serverPort, blocks, _delta);
            manifest.TcpToken = _tcp?.Token;
            if (_tcp != null && _delta != null)
                DeltaOffer = new WorldTransferCommand
                {
                    Kind = WorldTransferKind.DeltaOffer, TransferId = Id, Payload = _delta.Offer
                };
            _delta = null;
            return _tcp != null;
        }

        // A loopback copy is faster than decompressing, diffing and rebuilding frames.
        // Private IP ranges may be slow VPNs, so do not exclude them.
        internal static bool UseFramePatches(IPAddress peer)
        {
            if (peer == null) return false;
            return !IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer);
        }

        public WorldTransferCommand Prepare(IReadOnlyList<byte[]> blocks, int length, WorldSnapshot previous = null,
            bool enablePatches = true, int documentBytes = 0)
        {
            WorldDownload.ValidateDocumentLength(length, documentBytes);
            var hashes = WorldDownload.BuildManifest(blocks, length);
            Snapshot = enablePatches ? WorldSnapshot.Capture(blocks, length, hashes) : null;
            _delta = WorldDelta.Plan(previous, Snapshot);
            _bitmapLength = (blocks.Count + 7) / 8;
            return new WorldTransferCommand
            {
                Kind = WorldTransferKind.Manifest,
                TransferId = Id,
                BlockIndex = documentBytes,
                Manifest = new WorldManifest
                {
                    SnapshotRevision = SnapshotRevision,
                    TotalBytes = length,
                    Prefixes = WorldDownload.BuildPrefixes(blocks)
                },
                Payload = hashes
            };
        }

        public static byte Channel(int lane) => WorldTransferPacer.Channel(lane);

        public async Task<string> SendAsync(NetPeer peer, IReadOnlyList<byte[]> blocks,
            Func<WorldTransferCommand, byte[]> serialize)
        {
            var waiting = Stopwatch.StartNew();
            var token = _stop.Token;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                // Expiry of the optional TCP listener still leaves time to verify
                // cached blocks and fall back to a normal UDP Have.
                int remaining = WorldTransferDeadline.DownloadIdleMs;
                while (await Task.WhenAny(_have.Task, Task.Delay(remaining, timeout.Token)).ConfigureAwait(false) != _have.Task)
                {
                    token.ThrowIfCancellationRequested();
                    if (_tcp != null)
                    {
                        long idle = _tcp.IdleMilliseconds;
                        if (idle < WorldTransferDeadline.DownloadIdleMs)
                        {
                            remaining = WorldTransferDeadline.DownloadIdleMs - (int)idle;
                            continue;
                        }
                        _tcp.Dispose();
                    }
                    throw new TimeoutException("Client did not acknowledge the map manifest.");
                }
                timeout.Cancel();
            }

            var have = await _have.Task.ConfigureAwait(false);
            waiting.Stop();
            var timer = Stopwatch.StartNew();
            var pacer = new WorldTransferPacer();
            Func<int, int> queued = lane => peer.GetPacketsCountInReliableQueue(Channel(lane), true);
            long bytes = 0, cached = 0;
            int sent = 0, compressed = 0, maxLanes = 1;
            for (int i = 0; i < blocks.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if ((have[i >> 3] & (1 << (i & 7))) != 0)
                {
                    cached += blocks[i].Length;
                    continue;
                }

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
                _usedLanes = maxLanes;
                bytes += packet.Length;
                _sentBlocks = ++sent;
                if (cmd.Compressed) compressed++;
            }

            return $"[WorldTransfer] #{Id} TCP wrote {_tcp?.Written ?? 0} bytes, " +
                     $"connections={_tcp?.Opened ?? 0}, cache and TCP receipt in {waiting.ElapsedMilliseconds}ms, UDP queued {sent}/{blocks.Count} blocks " +
                     $"({bytes} bytes, {compressed} LZ4) in {timer.ElapsedMilliseconds}ms, client already verified {cached} bytes, " +
                     $"peak lanes={maxLanes}, RTT={peer.RoundTripTime}ms, MTU={peer.Mtu}";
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
