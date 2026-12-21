extern alias UnityShims;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Helpers;
using CS2M.Mods;
using CS2M.Networking;
using CS2M.Util;
using MessagePack;
using MessagePack.Attributeless;
using MessagePack.Resolvers;
using UnityShims::MessagePack.Unity;
using UnityShims::MessagePack.Unity.Extension;

namespace CS2M.Commands
{
    public class CommandInternal
    {
        public static CommandInternal Instance;

        private readonly ConcurrentDictionary<Type, CommandHandler> _cmdMapping =
            new ConcurrentDictionary<Type, CommandHandler>();

        private MessagePackSerializerOptions _model;

        public CommandInternal()
        {
            Command.ConnectToCSM(SendToAll, SendToServer, SendToClients, GetCommandHandler);
        }

        public void SendToClient(Player player, CommandBase command)
        {
            TransactionHandler.StartTransaction(command);
            NetworkInterface.Instance.SendToClient(player, command);
        }

        public void SendToClients(CommandBase command)
        {
            TransactionHandler.StartTransaction(command);
            NetworkInterface.Instance.SendToClients(command);
        }

        public void SendToOtherClients(CommandBase command, Player exclude)
        {
            foreach (Player player in NetworkInterface.Instance.PlayerListJoined.ToList())
            {
                if (player is not RemotePlayer remotePlayer)
                {
                    continue;
                }

                if (exclude != null && remotePlayer.PlayerId == exclude.PlayerId)
                {
                    continue;
                }

                NetworkInterface.Instance.SendToClient(remotePlayer, command);
            }
        }

        public void SendToServer(CommandBase command)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerStatus == PlayerStatus.INACTIVE)
            {
                return;
            }

            TransactionHandler.StartTransaction(command);
            NetworkInterface.Instance.SendToServer(command);
        }

        public void SendToAll(CommandBase command)
        {
            if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.SERVER)
            {
                SendToClients(command);
            }
            else if (NetworkInterface.Instance.LocalPlayer.PlayerType == PlayerType.CLIENT)
            {
                SendToServer(command);
            }
        }

        public void HandleClientConnect(Player player)
        {
            foreach (CommandHandler handler in _cmdMapping.Values)
            {
                try
                {
                    handler.OnClientConnect(player);
                }
                catch (Exception ex)
                {
                    Log.Error($"Exception in OnClientConnect for {handler.GetType().Name}", ex);
                }
            }
        }

        public void HandleClientDisconnect(Player player)
        {
            foreach (CommandHandler handler in _cmdMapping.Values)
            {
                try
                {
                    handler.OnClientDisconnect(player);
                }
                catch (Exception ex)
                {
                    Log.Error($"Exception in OnClientDisconnect for {handler.GetType().Name}", ex);
                }
            }
        }

        public CommandHandler GetCommandHandler(Type commandType)
        {
            _cmdMapping.TryGetValue(commandType, out CommandHandler handler);
            return handler;
        }

        public TH GetCommandHandler<T, TH>() where T : CommandBase where TH : CommandHandler<T>
        {
            _cmdMapping.TryGetValue(typeof(T), out CommandHandler handler);
            return (TH)handler;
        }

        public DeliveryChannel GetDeliveryChannel(CommandBase command)
        {
            CommandHandler handler = GetCommandHandler(command.GetType());
            return handler?.Channel ?? DeliveryChannel.Gameplay;
        }

        public byte[] Serialize(CommandBase command)
        {
            return MessagePackSerializer.Serialize(command, _model);
        }

        public CommandBase Deserialize(byte[] bytes)
        {
            return MessagePackSerializer.Deserialize<CommandBase>(bytes, _model);
        }

        public void RefreshModel()
        {
            _cmdMapping.Clear();
            try
            {
                IFormatterResolver resolver = CompositeResolver.Create(
                    ColossalResolver.Instance,
                    UnityBlitResolver.Instance,
                    UnityResolver.Instance,
                    StandardResolver.Instance
                );
                MessagePackSerializerOptionsBuilder options =
                    MessagePackSerializerOptions.Standard.WithResolver(resolver).Configure();

                List<Type> packets = AssemblyHelper.FindClassesInCSM(typeof(CommandHandler)).ToList();
                var assemblies = new List<Assembly>
                {
                    typeof(CommandBase).Assembly,
                    typeof(Mod).Assembly
                };
                foreach (ModConnection connection in ModSupport.Instance.ConnectedMods.OrderBy(mod => mod.Name))
                {
                    assemblies.AddRange(connection.CommandAssemblies);
                    connection.CommandAssemblies.ForEach(input =>
                        packets.AddRange(AssemblyHelper.FindImplementationsInAssembly(input, typeof(CommandHandler))));
                }

                options.BetterGraphOf(typeof(CommandBase), assemblies.ToArray());

                Log.Info($"Initializing data model with {packets.Count} commands...");

                foreach (Type type in packets)
                {
                    var handler = (CommandHandler)Activator.CreateInstance(type);
                    bool added = _cmdMapping.TryAdd(handler.GetDataType(), handler);
                    if (!added)
                    {
                        Log.Debug($"Handler for {handler.GetDataType()} already exists");
                    }
                }

                _model = options.Build();
            }
            catch (Exception ex)
            {
                Log.Error("Failed to initialize data model", ex);
            }
        }
    }
}
