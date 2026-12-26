using System;
using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.API.Helpers;
using CS2M.Commands.Data.Internal;

namespace CS2M.Commands
{
    /// <summary>
    ///     Batches multi-command gameplay mutations per sender so that compound operations
    ///     execute atomically in order once a FinishTransactionCommand arrives.
    /// </summary>
    public static class TransactionHandler
    {
        private readonly struct QueuedCommand
        {
            public readonly CommandHandler Handler;
            public readonly CommandBase Command;
            public readonly int SenderId;

            public QueuedCommand(CommandHandler handler, CommandBase command, int senderId)
            {
                Handler = handler;
                Command = command;
                SenderId = senderId;
            }
        }

        private static bool _sendStarted;
        private static readonly List<QueuedCommand> _receivedTransactions = new();

        public static void StartTransaction()
        {
            _sendStarted = true;
        }

        public static void StartTransaction(CommandBase command)
        {
            CommandHandler handler = CommandInternal.Instance?.GetCommandHandler(command.GetType());
            if (handler != null && handler.TransactionCmd)
            {
                _sendStarted = true;
            }
        }

        public static void FinishSend()
        {
            if (_sendStarted)
            {
                _sendStarted = false;
                CommandInternal.Instance?.SendToAll(new FinishTransactionCommand());
            }
        }

        /// <summary>
        ///     Returns true if the command is transactional and has been queued until FinishTransactionCommand.
        /// </summary>
        public static bool CheckReceived(CommandHandler handler, CommandBase cmd)
        {
            if (!handler.TransactionCmd)
            {
                return false;
            }

            _receivedTransactions.Add(new QueuedCommand(handler, cmd, cmd.SenderId));
            return true;
        }

        public static void FinishReceived(int senderId)
        {
            if (_receivedTransactions.Count == 0)
            {
                return;
            }

            List<QueuedCommand> batch = null;
            for (int i = 0; i < _receivedTransactions.Count; i++)
            {
                if (_receivedTransactions[i].SenderId == senderId)
                {
                    batch ??= new List<QueuedCommand>();
                    batch.Add(_receivedTransactions[i]);
                }
            }

            if (batch == null)
            {
                return;
            }

            ClearTransactions(senderId);

            using (IgnoreHelper.Instance.Scope())
            {
                foreach (QueuedCommand item in batch)
                {
                    try
                    {
                        item.Handler.Parse(item.Command);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Exception while executing transaction command {item.Command.GetType().Name}", ex);
                    }
                }
            }
        }

        public static void ClearTransactions(int senderId)
        {
            _receivedTransactions.RemoveAll(q => q.SenderId == senderId);
        }

        public static void ClearTransactions()
        {
            _sendStarted = false;
            _receivedTransactions.Clear();
        }
    }
}
