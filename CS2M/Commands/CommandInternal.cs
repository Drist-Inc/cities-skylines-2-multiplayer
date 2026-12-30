extern alias UnityShims;
using System;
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

        private volatile CommandModel _protocol;
        internal IEnumerable<string> WireCapabilities => _protocol?.Capabilities ?? Array.Empty<string>();

        public CommandInternal()
        {
            Command.ConnectToCSM(SendToAll, SendToServer, SendToClients, GetCommandHandler);
        }

        internal CommandInternal(CommandModel protocol) => _protocol = protocol;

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
            NetworkInterface.Instance.SendToOtherClients(command, exclude);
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
            foreach (CommandHandler handler in _protocol.Handlers.Values)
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
            foreach (CommandHandler handler in _protocol.Handlers.Values)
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
            _protocol.Handlers.TryGetValue(commandType, out CommandHandler handler);
            return handler;
        }

        public TH GetCommandHandler<T, TH>() where T : CommandBase where TH : CommandHandler<T>
        {
            _protocol.Handlers.TryGetValue(typeof(T), out CommandHandler handler);
            return (TH)handler;
        }

        public DeliveryChannel GetDeliveryChannel(CommandBase command)
        {
            CommandHandler handler = GetCommandHandler(command.GetType());
            return handler?.Channel ?? DeliveryChannel.Gameplay;
        }

        public byte[] Serialize(CommandBase command)
        {
            return MessagePackSerializer.Serialize(command, _protocol.Options);
        }

        public CommandBase Deserialize(byte[] bytes)
        {
            return MessagePackSerializer.Deserialize<CommandBase>(bytes, _protocol.Options);
        }

        // The reader is recycled after this callback. Decode synchronously and
        // keep only the deserialized command with its own arrays.
        internal CommandBase Deserialize(ArraySegment<byte> packet) =>
            MessagePackSerializer.Deserialize<CommandBase>(
                new ReadOnlyMemory<byte>(packet.Array, packet.Offset, packet.Count), _protocol.Options);

        public void RefreshModel() => RefreshModel(ModSupport.Instance.ConnectedMods);

        internal void RefreshModel(IEnumerable<ModConnection> connections)
        {
            if (Command.IsMultiplayerActive)
                throw new InvalidOperationException("Cannot replace the command protocol during a session.");
            _protocol = CommandModel.Build(connections.SelectMany(c => c.CommandAssemblies));
        }
    }

    // Publish the serializer and all handlers together after successful registration.
    internal sealed class CommandModel
    {
        internal readonly IReadOnlyDictionary<Type, CommandHandler> Handlers;
        internal readonly MessagePackSerializerOptions Options;
        internal readonly string[] Capabilities;

        private CommandModel(Dictionary<Type, CommandHandler> handlers, MessagePackSerializerOptions options,
            string[] capabilities)
        {
            Handlers = handlers;
            Options = options;
            Capabilities = capabilities;
        }

        internal static CommandModel Build(IEnumerable<Assembly> extensions)
        {
            var core = new[] { typeof(CommandBase).Assembly, typeof(Mod).Assembly, typeof(BaseGame.BaseGameMain).Assembly };
            var assemblies = core.Concat(extensions.Except(core)
                .OrderBy(a => a.GetName().Name, StringComparer.Ordinal)).ToArray();
            if (assemblies.Select(a => a.GetName().Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != assemblies.Length)
                throw new InvalidOperationException("Ambiguous command assembly name.");

            var handlers = new Dictionary<Type, CommandHandler>();
            foreach (var assembly in assemblies)
            foreach (var type in AssemblyHelper.FindImplementationsInAssembly(assembly, typeof(CommandHandler)))
            {
                var handler = (CommandHandler)Activator.CreateInstance(type);
                var command = handler.GetDataType();
                if (command == null || command.IsAbstract || !typeof(CommandBase).IsAssignableFrom(command) ||
                    !assemblies.Contains(command.Assembly) || handlers.ContainsKey(command) ||
                    !core.Contains(assembly) && (core.Contains(command.Assembly) || handler.AllowBeforeJoined ||
                        handler.Channel != DeliveryChannel.Gameplay &&
                        (handler.TransactionCmd || handler.Channel != DeliveryChannel.Transient)))
                    throw new InvalidOperationException($"Invalid or duplicate command handler {type.FullName}");
                handlers.Add(command, handler);
            }

            var resolver = CompositeResolver.Create(ColossalResolver.Instance, UnityBlitResolver.Instance,
                UnityResolver.Instance, StandardResolver.Instance);
            var options = MessagePackSerializerOptions.Standard.WithResolver(resolver).Configure();
            // The core protocol is versioned by CS2M. Keep its handshake unchanged
            // unless a mod actually contributes additional command assemblies.
            var schema = assemblies.Length == core.Length ? null : new CommandSchema();
            options.ConfigureGraph(typeof(CommandBase), assemblies, core.Length, schema == null ? null : schema.Record);
            return new CommandModel(handlers, options.Build(), schema == null ? Array.Empty<string>() :
                new[] { ModSupport.WirePrefix + schema.Fingerprint(handlers) });
        }
    }
}
