using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace CS2M.Networking
{
    // At most one writer owns the download. The UDP dispatcher waits until this
    // worker has stopped before advertising the new bitmap or reusing its blocks.
    internal sealed class TcpWorldReceiver
    {
        private readonly WorldDownload _download;
        private readonly CancellationTokenSource _stop = new();
        private readonly int _cached;
        private readonly Task _worker;
        private bool _closed;
        internal bool Done => _worker.IsCompleted;
        internal string Error => _worker.Exception?.GetBaseException().Message;
        internal int Received { get { lock (_download) return _download.ReceivedBytes; } }
        internal int Transferred => Received - _cached;

        internal TcpWorldReceiver(IPEndPoint server, byte[] token, WorldDownload download)
        {
            _download = download;
            _cached = download.ReceivedBytes;
            var bitmap = download.GetHaveBitmap();
            _worker = Task.Run(() => WorldTcp.DownloadAsync(server, token, download.TotalBytes, bitmap, Accept, _stop.Token));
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
