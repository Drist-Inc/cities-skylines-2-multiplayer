using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Data.Tools;
using CS2M.Networking;
using CS2M.Systems;
using Game.Common;
using Game.Tools;
using Unity.Entities;

namespace CS2M.Commands.Handler.Internal
{
    public sealed class BindingRefreshHandler : CommandHandler<BindingRefreshCommand>
    {
        public BindingRefreshHandler()
        {
            Channel = DeliveryChannel.Gameplay;
            TransactionCmd = false;
            RelayOnServer = false;
        }

        internal static bool TryAcceptRequest(RemotePlayer player, BindingRefreshCommand command)
        {
            if (player == null || player.PlayerType != PlayerType.CLIENT || player.PlayerStatus != PlayerStatus.PLAYING ||
                player.Upload != null || command == null || command.SenderId != player.PlayerId ||
                command.Bindings != null || command.Ids == null || command.Ids.Length == 0 ||
                command.Ids.Length > BindingRefreshCommand.MaxIds) return false;

            var cooldown = player.BindingRefreshCooldown;
            if (cooldown.IsRunning && cooldown.ElapsedMilliseconds < 250) return false;
            var seen = new HashSet<ulong>();
            foreach (ulong id in command.Ids)
            {
                if (id == 0 || !seen.Add(id)) return false;
            }
            cooldown.Restart();
            return true;
        }

        internal static bool IsValidResponse(BindingRefreshCommand command)
        {
            // An empty reply is valid when every requested entity has been removed.
            if (command == null || command.SenderId != 0 || command.Ids != null ||
                command.Bindings == null || command.Bindings.Count > BindingRefreshCommand.MaxIds) return false;

            var seen = new HashSet<ulong>();
            foreach (EntityNetIdBinding binding in command.Bindings)
            {
                if (binding == null || binding.NetId == 0 || !seen.Add(binding.NetId) ||
                    string.IsNullOrWhiteSpace(binding.CanonicalKey)) return false;
            }
            return true;
        }

        protected override void Handle(BindingRefreshCommand command)
        {
            var network = NetworkInterface.Instance;
            if (command == null || network.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING) return;
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated) return;

            if (network.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                if (IsValidResponse(command))
                    world.GetExistingSystemManaged<ToolSyncReplaySystem>()?.RefreshBindings(command.Bindings);
                return;
            }

            if (network.LocalPlayer.PlayerType != PlayerType.SERVER) return;
            RemotePlayer player = network.GetPlayerById(command.SenderId);
            if (!TryAcceptRequest(player, command)) return;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return;

            var bindings = new List<EntityNetIdBinding>(command.Ids.Length);
            var entities = world.EntityManager;
            foreach (ulong id in command.Ids)
            {
                if (!registry.TryGetEntity(id, out Entity entity) ||
                    entities.HasComponent<Temp>(entity) || entities.HasComponent<Deleted>(entity)) continue;
                string key = registry.GetCanonicalKey(entity);
                if (!string.IsNullOrWhiteSpace(key))
                    bindings.Add(new EntityNetIdBinding { NetId = id, CanonicalKey = key, Detail = registry.Describe(entity) });
            }
            network.SendToClient(player, new BindingRefreshCommand { Bindings = bindings });
        }
    }
}
