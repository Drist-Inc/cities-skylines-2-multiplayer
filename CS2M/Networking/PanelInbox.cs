using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Commands.Data.City;
using LiteNetLib;

namespace CS2M.Networking
{
    // Reliable delivery preserves packet order, but replaying a construction can
    // take several frames. Wait for its receipt before editing the new entity.
    internal sealed class PanelInbox
    {
        internal const int PerUpdate = 32;
        internal const int PerPeer = 4096;
        private readonly Queue<(CommandHandler handler, CommandBase command, NetPeer sender, int session, long revision)> _pending = new();
        internal int Count => _pending.Count;

        internal bool Enqueue(CommandHandler handler, CommandBase command, NetPeer sender, int session,
            ConstructionReceiver stream)
        {
            if (Count >= PerPeer)
            {
                int count = 0;
                foreach (var item in _pending)
                    if (ReferenceEquals(item.sender, sender) && ++count >= PerPeer) return false;
            }

            bool needsEntity = command is CustomNameCommand { IsCityTarget: false }
                or PolicyModifyCommand { IsCityTarget: false } or RouteColorCommand
                or BuildingHistoricalCommand or ServiceDistrictSyncCommand or VehicleModelSyncCommand;
            _pending.Enqueue((handler, command, sender, session, needsEntity ? stream?.ObservedThrough ?? 0 : 0));
            return true;
        }

        internal bool TryTake(int session, ConstructionReceiver stream,
            out (CommandHandler handler, CommandBase command, NetPeer sender, int session, long revision) item)
        {
            item = _pending.Peek();
            if (item.session == session && item.revision > stream.ProcessedThrough) return false;
            _pending.Dequeue();
            return true;
        }

        internal void Clear() => _pending.Clear();
    }
}
