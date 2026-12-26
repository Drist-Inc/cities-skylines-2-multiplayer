using Colossal.UI.Binding;
using CS2M.API;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Networking;
using CS2M.Util;
using Game.UI.InGame;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace CS2M.UI
{
    /// <summary>
    /// Displays a chat to the users screen in a pop up bubble.
    /// Allows a user to send messages to other players and view
    /// events such as server startup and player connections.
    /// </summary>
    public class ChatPanel : EntityGamePanel, IChat
    {
        public readonly struct Message : IJsonWritable
        {
            public string Timestamp { get; }
            public string User { get; }
            public string Text { get; }

            public Message(string timestamp, string user, string text)
            {
                Timestamp = timestamp;
                User = user;
                Text = text;
            }

            public void Write(IJsonWriter writer)
            {
                writer.TypeBegin(this.GetType().FullName);
                writer.PropertyName("timestamp");
                writer.Write(this.Timestamp);
                writer.PropertyName("user");
                writer.Write(this.User);
                writer.PropertyName("text");
                writer.Write(this.Text);
                writer.TypeEnd();
            }
        }

        public ValueBinding<List<Message>> ChatMessages { get; }
        public ValueBinding<string> CurrentUsername { get; }
        public ValueBinding<string> LocalChatMessage { get; }
        public TriggerBinding SendChatMessage { get; }
        public TriggerBinding<string> SetLocalChatMessage { get; }
        internal ValueBinding<int> ResyncWaitSeconds { get; } = new(Mod.Name, nameof(ResyncWaitSeconds), 0);

        private const int ResyncTimeoutSeconds = 60;
        private readonly Stopwatch _resyncWait = new();

        public override LayoutPosition position => LayoutPosition.Right;

        public ChatPanel()
        {
            Chat.Instance = this;

            ChatMessages = new ValueBinding<List<Message>>(Mod.Name, nameof(ChatMessages), new List<Message>(),
                new ListWriter<Message>(new ValueWriter<Message>()));
            CurrentUsername = new ValueBinding<string>(Mod.Name, nameof(CurrentUsername), GetCurrentUsername());
            LocalChatMessage = new ValueBinding<string>(Mod.Name, nameof(LocalChatMessage), string.Empty);
            SendChatMessage = new TriggerBinding(Mod.Name, nameof(SendChatMessage), () => SendMessage());
            SetLocalChatMessage = new TriggerBinding<string>(Mod.Name, nameof(SetLocalChatMessage),
                message => UpdateChatMessage(message));
        }

        private void UpdateChatMessage(string message)
        {
            if (message.EndsWith("\n"))
            {
                // User has pressed 'Enter' so we send the message they have input.
                SendMessage();
            }
            else
            {
                LocalChatMessage.Update(message);
            }
        }

        internal void RequestResync() => RequestResync("toolbar");
        internal void RecoverConstruction() => RequestResync("confirmed construction mismatch");

        private void RequestResync(string source)
        {
            Log.Info($"[Resync] Local request from {source}.");
            var player = NetworkInterface.Instance.LocalPlayer;
            if (_resyncWait.IsRunning || player.PlayerStatus == PlayerStatus.DOWNLOADING_MAP ||
                player.PlayerStatus == PlayerStatus.LOADING_MAP)
                return;

            if (player.PlayerType != PlayerType.CLIENT || player.PlayerStatus != PlayerStatus.PLAYING)
            {
                PrintGameMessage("CS2M.UI.Resync.ClientOnly".Translate());
                return;
            }

            // Both the button and /resync can fire before the UI receives a binding update.
            _resyncWait.Restart();
            ResyncWaitSeconds.Update(ResyncTimeoutSeconds);
            try
            {
                CommandInternal.Instance.SendToServer(new ResyncRequestCommand());
            }
            catch (Exception ex)
            {
                ResetResyncWait();
                Log.Error("Failed to request a city reload", ex);
                PrintGameMessage("CS2M.UI.Resync.Failed".Translate());
            }
        }

        internal void ResetResyncWait()
        {
            if (!_resyncWait.IsRunning) return;
            _resyncWait.Reset();
            ResyncWaitSeconds.Update(0);
        }

        internal void TickResyncWait()
        {
            if (!_resyncWait.IsRunning) return;
            int seconds = ResyncTimeoutSeconds - (int)(_resyncWait.ElapsedMilliseconds / 1000);
            if (seconds <= 0)
            {
                ResetResyncWait();
                PrintGameMessage("CS2M.UI.Resync.Timeout".Translate());
            }
            else if (seconds != ResyncWaitSeconds.value)
            {
                ResyncWaitSeconds.Update(seconds);
            }
        }

        private void SendMessage()
        {
            string text = (LocalChatMessage.value ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
            {
                LocalChatMessage.Update(string.Empty);
                return;
            }

            if (text.Equals("/resync", StringComparison.OrdinalIgnoreCase))
            {
                RequestResync("chat");
                LocalChatMessage.Update(string.Empty);
                return;
            }

            string username = GetCurrentUsername();
            if (string.IsNullOrEmpty(username))
            {
                username = "Local";
            }

            PrintChatMessage(username, text);

            ChatMessageCommand message = new ChatMessageCommand()
            {
                Username = username,
                Message = text
            };
            CommandInternal.Instance.SendToAll(message);

            LocalChatMessage.Update(string.Empty);
        }

        private void PrintMessage(string sender, string msg)
        {
            Log.Info($"Chat message: [{sender}] - {msg}");
            ChatMessages.value.Add(new Message(DateTime.Now.ToShortTimeString(), sender, msg));
            ChatMessages.TriggerUpdate();
        }

        /// <summary>
        /// Prints a game message to the ChatPanel
        /// </summary>
        /// <param name="msg">The message.</param>
        public void PrintGameMessage(string msg)
        {
            PrintMessage(Mod.Name, msg);
        }

        /// <summary>
        /// Prints a game message of a specific type to the ChatPanel
        /// </summary>
        /// <param name="type">The message type</param>
        /// <param name="msg">The message</param>
        /// <exception cref="NotImplementedException"></exception>
        public void PrintGameMessage(Chat.MessageType type, string msg)
        {
            // TODO: Format according to type
            PrintMessage(Mod.Name, msg);
        }

        /// <summary>
        /// Prints a chat message to the ChatPanel
        /// </summary>
        /// <param name="username">The name of the sending user.</param>
        /// <param name="msg">The message.</param>
        public void PrintChatMessage(string username, string msg)
        {
            PrintMessage(username, msg);
        }

        /// <summary>
        /// Fetches the username for the current player and returns it as a string.
        /// </summary>
        /// <returns>The username of the current player</returns>
        public string GetCurrentUsername()
        {
            return NetworkInterface.Instance.LocalPlayer.Username ?? string.Empty;
        }

        public void WelcomeChatMessage()
        {
            PrintGameMessage("Welcome to Cities: Skylines 2 Multiplayer!");
        }
    }
}
