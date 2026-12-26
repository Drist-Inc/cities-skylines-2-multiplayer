using CS2M.API.Networking;
using CS2M.API.Commands;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using LiteNetLib;

namespace CS2M.Networking
{
    public class RemotePlayer : Player
    {
        public NetPeer NetPeer { get; }
        internal WorldUpload Upload { get; set; }
        internal long JoinedThrough { get; set; }
        internal uint LastAcceptedAction { get; set; }
        internal readonly Stopwatch ReplayCooldown = new();
        internal readonly Stopwatch BindingRefreshCooldown = new();
        private WorldUpload _watched;

        internal bool DeliverConstruction(byte[] packet, NetPeer origin)
        {
            if (NetPeer?.ConnectionState != ConnectionState.Connected) return true;
            // A resync replaces even an originating client's local preview.
            if (Upload != null) return Upload.QueueEdit(packet);
            if (PlayerStatus == PlayerStatus.PLAYING && NetPeer != origin)
                SendConstruction(packet);
            return true;
        }

        internal void SendConstruction(byte[] packet) =>
            NetPeer.Send(packet, (byte)DeliveryChannel.Gameplay, DeliveryMethod.ReliableOrdered);

        internal bool FinishWorldTransfer(int transferId, out int sent)
        {
            sent = 0;
            try
            {
                if (Upload == null || !Upload.Finish(transferId, SendConstruction, out sent))
                    return false;
            }
            catch
            {
                // A failed backlog flush cannot leave a cancelled upload holding the pause.
                Upload = null;
                Disconnect();
                throw;
            }
            Upload = null;
            SetStatus(PlayerStatus.PLAYING);
            return true;
        }

        public RemotePlayer(NetPeer peer, int playerId, string username, PlayerType playerType)
        {
            NetPeer = peer;
            PlayerId = playerId;
            Username = username;
            PlayerType = playerType;
            PlayerStatusChangedEvent += PlayerStatusChanged;
            PlayerTypeChangedEvent += PlayerTypeChanged;
        }

        public RemotePlayer(int playerId, string username, PlayerType playerType)
        {
            NetPeer = null;
            PlayerId = playerId;
            Username = username;
            PlayerType = playerType;
            PlayerStatusChangedEvent += PlayerStatusChanged;
            PlayerTypeChangedEvent += PlayerTypeChanged;
        }

        public void SetStatus(PlayerStatus status)
        {
            PlayerStatus = status;
            if (status == PlayerStatus.DOWNLOADING_MAP && Upload != null && NetPeer != null && _watched != Upload)
            {
                _watched = Upload;
                _ = WatchTransferAsync(Upload);
            }
        }

        private async Task WatchTransferAsync(WorldUpload upload)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                // Keep Unity's synchronization context for the player and backlog.
                while (Upload == upload && NetPeer.ConnectionState == ConnectionState.Connected)
                {
                    await Task.Delay(1000, upload.Stopped);
                    if (NetPeer.ConnectionState != ConnectionState.Connected) return;
                    string reason = ExpireTransfer(upload, clock.ElapsedMilliseconds);
                    if (reason == null) continue;
                    Log.Warn($"[WorldTransfer] #{upload.Id} disconnected '{Username}' after timeout {reason}.");
                    return;
                }
            }
            catch (OperationCanceledException) when (upload.Stopped.IsCancellationRequested)
            {
                // Successful load, disconnect or server shutdown.
            }
            finally
            {
                if (_watched == upload) _watched = null;
            }
        }

        internal string ExpireTransfer(WorldUpload upload, long elapsedMs)
        {
            if (upload == null || Upload != upload ||
                (PlayerStatus != PlayerStatus.DOWNLOADING_MAP && PlayerStatus != PlayerStatus.LOADING_MAP))
                return null;
            string reason = upload.ExpireIfIdle(elapsedMs, NetPeer, PlayerStatus == PlayerStatus.LOADING_MAP);
            if (reason != null && Upload == upload)
            {
                Upload = null;
                Disconnect();
            }
            return reason;
        }

        public void PlayerStatusChanged(PlayerStatus oldPlayerStatus, PlayerStatus newPlayerStatus)
        {
            Log.Debug(
                $"RemotePlayer: {Username} ({PlayerId}) changed player status from {oldPlayerStatus} to {newPlayerStatus}");
        }

        public void PlayerTypeChanged(PlayerType oldPlayerType, PlayerType newPlayerType)
        {
            Log.ErrorWithStackTrace(
                $"RemotePlayer: {Username} ({PlayerId}) Player type for remote player shouldn't be changed after initialization");
        }

        public void HandleConnect()
        {
        }

        public void Disconnect()
        {
            NetPeer?.Disconnect();
        }

        public void HandleDisconnect()
        {
            Upload?.Cancel();
            Upload = null;
            PlayerStatus = PlayerStatus.INACTIVE;
        }
    }
}
