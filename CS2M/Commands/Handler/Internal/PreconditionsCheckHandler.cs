using System.Collections.Generic;
using System.Linq;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Util;
using LiteNetLib;

namespace CS2M.Commands.Handler.Internal
{
    public class PreconditionsCheckHandler : CommandHandler<PreconditionsCheckCommand>
    {
        public PreconditionsCheckHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            AllowBeforeJoined = true;
        }

        protected override void Handle(PreconditionsCheckCommand command)
        {
        }

        public void HandleOnServer(PreconditionsCheckCommand command, NetPeer peer)
        {
            Log.Debug($"Received Preconditions Check [PeerId: {peer.Id}]");

            // Only disclose missing mods to a client that supplied the server password.
            string serverPassword = NetworkInterface.Instance.LocalPlayer.GetConnectionPassword();
            if (!string.IsNullOrEmpty(serverPassword) && !serverPassword.Equals(command.Password))
            {
                NetworkInterface.Instance.LocalPlayer.SendToClient(peer, new PreconditionsErrorCommand
                {
                    Errors = PreconditionsUtil.Errors.PASSWORD_INCORRECT
                });
                return;
            }
            PreconditionsUtil.Result result = PreconditionsUtil.CheckPreconditions(command,
                NetworkInterface.Instance.LocalPlayer.AllowDifferentModVersions);

            string requestedName = string.IsNullOrWhiteSpace(command.Username) ? $"Player{peer.Id}" : command.Username.Trim();

            // Check if anyone on the server already uses this username
            if (NetworkInterface.Instance.PlayerListConnected.Any(p =>
                    !string.IsNullOrEmpty(p.Username) && p.Username.Equals(requestedName)))
            {
                Log.Debug($"[Preconditions Check] Username '{requestedName}' is already connected.");
                result.Errors |= PreconditionsUtil.Errors.USERNAME_NOT_AVAILABLE;
            }

            if (result.Errors == PreconditionsUtil.Errors.NONE)
            {
                if (result.DifferentVersions.Count > 0)
                    Log.Warn($"[Preconditions] Peer {peer.Id} admitted with different builds of host mods: " +
                             string.Join(", ", result.DifferentVersions));
                RemotePlayer remotePlayer = NetworkInterface.Instance.CreateConnectedPlayer(peer, requestedName);

                var joinedIds = new List<int>();
                var joinedNames = new List<string>();
                foreach (Player p in NetworkInterface.Instance.PlayerListJoined)
                {
                    joinedIds.Add(p.PlayerId);
                    joinedNames.Add(p.Username ?? string.Empty);
                }

                NetworkInterface.Instance.LocalPlayer.SendToClient(peer, new PreconditionsSuccessCommand
                {
                    AssignedPlayerId = remotePlayer.PlayerId,
                    CitySession = NetworkInterface.Instance.Journal.SessionId,
                    ServerUsername = NetworkInterface.Instance.LocalPlayer.Username ?? "Host",
                    JoinedPlayerIds = joinedIds,
                    JoinedPlayerNames = joinedNames
                });

                NetworkInterface.Instance.PlayerConnected(remotePlayer);
            }
            else
            {
                NetworkInterface.Instance.LocalPlayer.SendToClient(peer, new PreconditionsErrorCommand
                {
                    Errors = result.Errors,
                    MissingMods = result.MissingMods,
                    DifferentBuilds = result.DifferentVersions.Intersect(result.MissingMods).ToList(),
                    ModVersion = VersionUtil.GetModVersion(),
                    GameVersion = VersionUtil.GetGameVersion(),
                    Mods = ModSupport.Instance.RequiredModsForSync,
                    DlcIds = DlcCompat.RequiredDLCsForSync,
                });
            }
        }
    }
}
