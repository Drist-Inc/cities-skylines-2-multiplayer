using Colossal.UI.Binding;
using CS2M.API;
using CS2M.API.Networking;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.Internal;
using CS2M.Networking;
using CS2M.Systems;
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
            public int Id { get; }
            public string Timestamp { get; }
            public string User { get; }
            public string Text { get; }

            public Message(string timestamp, string user, string text, int id = 0)
            {
                Id = id;
                Timestamp = timestamp;
                User = user;
                Text = text;
            }

            public void Write(IJsonWriter writer)
            {
                writer.TypeBegin(this.GetType().FullName);
                writer.PropertyName("id");
                writer.Write(Id);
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

        internal ValueBinding<string> DownloadStage { private get; set; }
        internal ValueBinding<int> RepairDone { get; } = new(Mod.Name, nameof(RepairDone), 0);
        internal ValueBinding<int> RepairTotal { get; } = new(Mod.Name, nameof(RepairTotal), 0);
        private const int ResyncTimeoutSeconds = 180;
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
            message ??= string.Empty;
            bool submit = message.EndsWith("\n", StringComparison.Ordinal);
            string value = submit ? message.TrimEnd('\r', '\n') : message;
            if (value.Length > ChatMessageHandler.MaxLength) return;
            LocalChatMessage.Update(value);
            if (submit) SendMessage();
        }

        internal void RequestResync() => RequestResync(ResyncOrigin.Toolbar);

        private void RequestResync(ResyncOrigin source)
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

            if (!player.Resync.Start(source, player.NowMs)) return;
            _resyncWait.Restart();
            TickResyncWait();
        }

        internal void ResetResyncWait()
        {
            if (!_resyncWait.IsRunning) return;
            NetworkInterface.Instance.LocalPlayer.Resync.Reset();
            _resyncWait.Reset();
            ResyncWaitSeconds.Update(0);
            DownloadStage.Update("");
            RepairDone.Update(0);
            RepairTotal.Update(0);
        }

        internal void TickResyncWait()
        {
            if (!_resyncWait.IsRunning) return;
            var player = NetworkInterface.Instance.LocalPlayer;
            var repair = player.Resync;
            if (player.PlayerStatus != PlayerStatus.PLAYING || player.PlayerType != PlayerType.CLIENT)
            {
                ResetResyncWait();
                return;
            }
            var request = repair.Poll(player.NowMs, player.Construction.ReceivedThrough, SectorRepair.Surveying);
            if (repair.Stage == ResyncStage.Idle)
            {
                ResetResyncWait();
                return;
            }
            string stage = repair.Stage switch
            {
                ResyncStage.Repair => "repair",
                ResyncStage.Verified => "verified",
                ResyncStage.Fallback => "fallback",
                _ => "prepare"
            };
            if (DownloadStage.value != stage)
            {
                Log.Info($"[Resync] Stage={stage}, received={player.Construction.ReceivedThrough}, applied={player.Construction.AppliedThrough}.");
                DownloadStage.Update(stage);
                if (stage == "fallback" || stage == "verified")
                    PrintGameMessage(("CS2M.UI.Transfer." + stage).Translate());
            }
            RepairDone.Update(repair.Checking ? SectorRepair.SurveyDone : 0);
            RepairTotal.Update(repair.Checking ? SectorRepair.SurveyTotal : 0);
            if (request != null)
            {
                try
                {
                    if (!request.MissingOnly) _resyncWait.Restart();
                    CommandInternal.Instance.SendToServer(request);
                }
                catch (Exception ex)
                {
                    ResetResyncWait();
                    Log.Warn($"[Resync] Could not send request: {ex.Message}");
                    PrintGameMessage("CS2M.UI.Resync.Failed".Translate());
                    return;
                }
            }
            int seconds = ResyncTimeoutSeconds - (int)(_resyncWait.ElapsedMilliseconds / 1000);
            if (seconds <= 0)
            {
                ResetResyncWait();
                PrintGameMessage("CS2M.UI.Resync.Timeout".Translate());
            }
            else ResyncWaitSeconds.Update(seconds);
        }

        private void SendMessage()
        {
            string text = (LocalChatMessage.value ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
            {
                LocalChatMessage.Update(string.Empty);
                return;
            }

            if (text.Equals("/resync", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("/sync", StringComparison.OrdinalIgnoreCase))
            {
                RequestResync(ResyncOrigin.Chat);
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

        internal static void Append(List<Message> history, string timestamp, string sender, string msg)
        {
            // The UI binding serializes the whole list for each notification.
            const int limit = 200;
            int id = history.Count == 0 ? 1 : history[history.Count - 1].Id + 1;
            if (history.Count >= limit) history.RemoveRange(0, history.Count - limit + 1);
            history.Add(new Message(timestamp, sender, msg, id));
        }

        private void PrintMessage(string sender, string msg)
        {
            Append(ChatMessages.value, DateTime.Now.ToShortTimeString(), sender, msg);
            ChatMessages.TriggerUpdate();
        }

        internal void EndSession()
        {
            ChatMessages.value.Clear();
            ChatMessages.TriggerUpdate();
            LocalChatMessage.Update(string.Empty);
            CurrentUsername.Update(string.Empty);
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
