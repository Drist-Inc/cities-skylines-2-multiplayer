using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace CS2M.Networking
{
    // Only validated blocks are committed under the download lock. UDP waits until this
    // worker has stopped before advertising the new bitmap or reusing its blocks.
    internal sealed class TcpWorldReceiver
    {
        private readonly WorldDownload _download;
        private readonly CancellationTokenSource _stop = new();
        private readonly int _cached;
        private readonly Task _worker;
        private bool _closed;
        internal int Connections { get; private set; }
        internal int Retries { get; private set; }
        internal bool Done => _worker.IsCompleted;
        internal string Error => _worker.Exception?.GetBaseException().Message;
        internal int Received { get { lock (_download) return _download.ReceivedBytes; } }
        internal int PatchedBytes { get; private set; }
        internal int PatchPayload { get; private set; }
        internal string PatchError { get; private set; }
        internal int Transferred => Progress.transferred;
        internal (int received, int transferred) Progress
        {
            get
            {
                lock (_download)
                {
                    int received = _download.ReceivedBytes;
                    return (received, received - _cached - PatchedBytes + PatchPayload);
                }
            }
        }

        internal TcpWorldReceiver(IPEndPoint server, byte[] token, WorldDownload download)
        {
            _download = download;
            _cached = download.ReceivedBytes;
            _worker = Task.Run(() => ReceiveAsync(server, token, _stop.Token));
        }

        private async Task ReceiveAsync(IPEndPoint server, byte[] token, CancellationToken stop)
        {
            var delta = _download.Delta;
            _download.Delta = null;
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                int before = Received;
                int missing = 0, patches = 0;
                for (int i = 0; i < _download.Count; i++)
                {
                    if (_download.GetBlock(i) != null) continue;
                    if (delta != null && delta.Covers(i)) patches++;
                    else missing++;
                }
                if (patches < 2)
                {
                    delta = null;
                    missing += patches;
                }
                if (missing == 0 && delta == null) return;

                // Assign disjoint blocks. Use a single request for transfers up to 1 MiB.
                int count = Math.Min(WorldTcp.MaxStreams, (missing + 31) / 32);
                var maps = new byte[count][];
                for (int lane = 0; lane < count; lane++)
                {
                    maps[lane] = new byte[(_download.Count + 7) / 8];
                    for (int j = 0; j < maps[lane].Length; j++) maps[lane][j] = 0xff;
                }
                int next = 0;
                for (int i = 0; i < _download.Count; i++)
                {
                    if (_download.GetBlock(i) != null || (delta != null && delta.Covers(i))) continue;
                    maps[next++ % count][i >> 3] &= (byte)~(1 << (i & 7));
                }

                var workers = new Task[count + (delta == null ? 0 : 1)];
                if (delta != null) workers[count] = TryDeltaAsync(server, delta, _download.GetHaveBitmap(), stop);
                for (int lane = 0; lane < count; lane++)
                    workers[lane] = WorldTcp.DownloadAsync(server, token, _download.TotalBytes, maps[lane], Accept, stop);
                Connections += workers.Length;
                var all = Task.WhenAll(workers);
                try
                {
                    await all.ConfigureAwait(false);
                    if (delta == null || _download.Complete) return;
                    // Request unprofitable, interrupted or non-identical frames as raw blocks.
                    delta = null;
                }
                catch (Exception) when (!stop.IsCancellationRequested && all.IsFaulted)
                {
                    // Repartition only after every writer stopped. An unreachable server
                    // or invalid data goes straight to the reliable UDP fallback.
                    foreach (var error in all.Exception.InnerExceptions)
                        if (error is InvalidDataException || !(error is SocketException ||
                            error is IOException || error is ObjectDisposedException)) throw;
                    if ((Received == before && delta == null) || Retries >= WorldTcp.MaxRounds - 1) throw;
                    delta = null;
                    Retries++;
                }
            }
        }

        private async Task TryDeltaAsync(IPEndPoint server, WorldDelta delta, byte[] have, CancellationToken stop)
        {
            try
            {
                await WorldTcp.DownloadDeltaAsync(server, delta, have, _download.TotalBytes, (i, block) =>
                {
                    lock (_download)
                    {
                        if (_closed) throw new OperationCanceledException();
                        if (_download.Add(i, block)) PatchedBytes += block.Length;
                    }
                }, bytes => { lock (_download) PatchPayload += bytes; }, stop).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                PatchError = ex.GetType().Name;
            }
        }

        private void Accept(int index, byte[] block)
        {
            lock (_download)
            {
                if (_closed) throw new OperationCanceledException();
                _download.Add(index, block);
            }
        }

        internal void Stop()
        {
            lock (_download)
            {
                if (_closed) return;
                _closed = true;
            }
            _stop.Cancel();
            _ = _worker.ContinueWith(task =>
            {
                _ = task.Exception;
                _stop.Dispose();
            }, TaskScheduler.Default);
        }
    }
}
