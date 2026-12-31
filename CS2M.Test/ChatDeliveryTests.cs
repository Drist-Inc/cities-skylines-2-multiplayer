using System;
using System.Collections.Generic;
using CS2M.API;
using CS2M.Commands;
using CS2M.Commands.Data.Internal;
using CS2M.Commands.Handler.Internal;
using CS2M.UI;
using NUnit.Framework;

namespace CS2M.Test
{
    [NonParallelizable]
    public class ChatDeliveryTests
    {
        private sealed class Sink : IChat
        {
            public readonly List<(string, string)> Received = new();
            public void PrintChatMessage(string username, string msg) => Received.Add((username, msg));
            public void PrintGameMessage(string msg) => Assert.Fail();
            public void PrintGameMessage(Chat.MessageType type, string msg) => Assert.Fail();
            public string GetCurrentUsername() => "host";
        }

        [Test]
        public void ReceivedChatUsesJoinedNameForHostAndRelayEvenWhenHostPanelIsAbsent()
        {
            var protocol = new CommandInternal(CommandModel.Build(Array.Empty<System.Reflection.Assembly>()));
            var packet = new ChatMessageCommand { Username = "host", Message = "Привет!", SenderId = 4 };
            var incoming = (ChatMessageCommand)protocol.Deserialize(protocol.Serialize(packet));
            var handler = protocol.GetCommandHandler(typeof(ChatMessageCommand));
            var previous = Chat.Instance;
            try
            {
                Assert.That(handler.RelayOnServer, Is.True);
                Assert.That(handler.TransactionCmd, Is.False);
                Assert.That(ChatMessageHandler.Prepare(incoming, "joker"), Is.True);
                Chat.Instance = null;
                handler.Parse(incoming);
                var sink = new Sink();
                Chat.Instance = sink;
                handler.Parse(protocol.Deserialize(protocol.Serialize(incoming)));
                Assert.That(sink.Received, Is.EqualTo(new[] { ("joker", "Привет!") }));
            }
            finally { Chat.Instance = previous; }
        }

        [Test]
        public void EmptyAndOversizedMessagesDoNotReachOtherPlayers()
        {
            var packet = new ChatMessageCommand();
            foreach (string value in new[] { null, "   ", new string('a', ChatMessageHandler.MaxLength + 1) })
            {
                packet.Message = value;
                Assert.That(ChatMessageHandler.Prepare(packet, "host"), Is.False);
            }
            packet.Message = new string('a', ChatMessageHandler.MaxLength);
            Assert.That(ChatMessageHandler.Prepare(packet, "host"), Is.True);
        }

        [Test]
        public void RepeatedMessagesStillAdvanceTheTailAfterTheWindowFills()
        {
            var history = new List<ChatPanel.Message>();
            for (int i = 0; i < 500; ++i) ChatPanel.Append(history, "10:00", "host", "ok");
            Assert.That(history.Count, Is.EqualTo(200));
            Assert.That(history[0].Id, Is.EqualTo(301));
            Assert.That(history[199].Id, Is.EqualTo(500));
        }
    }
}
