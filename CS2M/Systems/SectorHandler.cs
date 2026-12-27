using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CS2M.API;
using CS2M.API.Commands;
using CS2M.API.Networking;
using CS2M.Networking;
using Unity.Entities;

namespace CS2M.Systems
{
    // Page requests and replies travel on the idle bulk channel. The server
    // never accepts a mutation and never describes more than one page per call.
    public sealed class SectorHandler : CommandHandler<SectorCommand>
    {
        private sealed class Budget { internal long Next; internal long LastLogged = -1; }
        private readonly ConditionalWeakTable<RemotePlayer, Budget> _limits = new();

        public SectorHandler()
        {
            TransactionCmd = false;
            RelayOnServer = false;
            Channel = DeliveryChannel.WorldTransfer;
        }

        protected override void Handle(SectorCommand cmd)
        {
            var network = NetworkInterface.Instance;
            var local = network.LocalPlayer;
            if (cmd == null || !SectorRepair.CanInspect(network)) return;
            var registry = World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (registry == null) return;
            if (local.PlayerType == PlayerType.CLIENT)
            {
                if (cmd.Reply && cmd.SenderId == 0) SectorRepair.Receive(registry, cmd);
                return;
            }
            var table = registry.Sectors;
            if (local.PlayerType != PlayerType.SERVER || network.Journal.Revision != table.Revision ||
                !SectorPlan.IsRequest(cmd, table.Revision, table.WorldHash)) return;
            var player = network.GetPlayerById(cmd.SenderId);
            if (player == null || player.PlayerStatus != PlayerStatus.PLAYING || player.Upload != null) return;
            var budget = _limits.GetValue(player, _ => new Budget());
            if (local.NowMs < budget.Next) return;
            budget.Next = local.NowMs + 75;
            var response = new SectorCommand
            {
                Survey = cmd.Survey, Revision = table.Revision, WorldHash = table.WorldHash, Reply = true,
                Summary = cmd.Summary, Page = cmd.Page, MaxPage = table.MaxPage
            };
            if (cmd.Summary)
            {
                response.Values = table.Summaries(cmd.Page);
            }
            else
            {
                var values = table.Values(cmd.Page);
                var rows = new List<SectorRecord>();
                for (int i = 0; i < values.Length; i++)
                {
                    if (values[i] == cmd.Values[i]) continue;
                    var row = registry.ReadSectorRecord(SectorTable.Id(cmd.Page, i), values[i]);
                    if (row == null) return; // sample is stale
                    rows.Add(row);
                }
                response.Rows = rows;
                if (budget.LastLogged != cmd.Revision)
                {
                    budget.LastLogged = cmd.Revision;
                    Log.Info($"[Sector] Peer #{player.PlayerId} differs at revision {cmd.Revision}, page {cmd.Page}, {rows.Count} IDs.");
                    for (int i = 0; i < Math.Min(rows.Count, 3); i++)
                    {
                        var row = rows[i];
                        ulong other = cmd.Values[(row.Id - 1) % SectorTable.Width];
                        Log.Info($"[Sector] id={row.Id}, host={row.Fingerprint:x16}, peer={other:x16}, host key={row.Key ?? "absent"}.");
                    }
                }
            }
            network.SendToClient(player, response);
        }
    }
}
