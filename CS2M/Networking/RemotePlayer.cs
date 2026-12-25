using CS2M.API.Networking;
using LiteNetLib;

namespace CS2M.Networking
{
    public class RemotePlayer : Player
    {
        public NetPeer NetPeer { get; }
        internal WorldUpload Upload { get; set; }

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
