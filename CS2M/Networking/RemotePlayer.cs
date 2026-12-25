using CS2M.API.Networking;
using CS2M.API.Commands;
using LiteNetLib;

namespace CS2M.Networking
{
    public class RemotePlayer : Player
    {
        public NetPeer NetPeer { get; }
        internal WorldUpload Upload { get; set; }
        internal long JoinedThrough { get; set; }
        internal uint LastAcceptedAction { get; set; }
        internal readonly System.Diagnostics.Stopwatch ReplayCooldown = new();
        internal readonly System.Diagnostics.Stopwatch BindingRefreshCooldown = new();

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
            if (Upload == null || !Upload.Finish(transferId, SendConstruction, out sent))
                return false;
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
