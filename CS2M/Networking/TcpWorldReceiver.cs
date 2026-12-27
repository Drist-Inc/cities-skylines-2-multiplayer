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
        internal int Transferred => Received - _cached;

        internal TcpWorldReceiver(IPEndPoint server, byte[] token, WorldDownload download)
        {
            _download = download;
            _cached = download.ReceivedBytes;
            _worker = Task.Run(() => ReceiveAsync(server, token, _stop.Token));
        }

        private async Task ReceiveAsync(IPEndPoint server, byte[] token, CancellationToken stop)
        {
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                int before = Received;
                int missing = 0;
                for (int i = 0; i < _download.Count; i++)
                    if (_download.GetBlock(i) == null) missing++;
                if (missing == 0) return;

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
                    if (_download.GetBlock(i) != null) continue;
                    maps[next++ % count][i >> 3] &= (byte)~(1 << (i & 7));
                }

                var workers = new Task[count];
                for (int lane = 0; lane < count; lane++)
                    workers[lane] = WorldTcp.DownloadAsync(server, token, _download.TotalBytes, maps[lane], Accept, stop);
                Connections += count;
                var all = Task.WhenAll(workers);
                try
                {
                    await all.ConfigureAwait(false);
                    return;
                }
                catch (Exception) when (!stop.IsCancellationRequested && all.IsFaulted)
                {
                    // Repartition only after every writer stopped. An unreachable server
                    // or invalid data goes straight to the reliable UDP fallback.
                    foreach (var error in all.Exception.InnerExceptions)
                        if (error is InvalidDataException || !(error is SocketException ||
                            error is IOException || error is ObjectDisposedException)) throw;
                    if (Received == before || Retries >= WorldTcp.MaxRounds - 1) throw;
                    Retries++;
                }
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
