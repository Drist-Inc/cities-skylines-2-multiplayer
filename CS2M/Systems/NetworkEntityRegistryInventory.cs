using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Internal;

namespace CS2M.Systems
{
    public partial class NetworkEntityRegistrySystem
    {
        internal BindingInventoryCommand CreateInventoryPage(ulong fromId, long revision) =>
            BindingInventory.CreatePage(_netIdToEntity, _nextNetId, fromId, revision);

        internal ulong[] FindMissingBindings(BindingInventoryCommand page) =>
            BindingInventory.FindMissing(_netIdToEntity, page);
    }

    // One bounded range of dictionary lookups. The binding refresh pass checks
    // actual entity liveness later, only for the IDs it is asked to describe.
    internal static class BindingInventory
    {
        private const ulong PageSize = BindingInventoryCommand.MaxBytes * 8;

        private static bool IsPageStart(ulong id) => id > 0 && (id - 1) % PageSize == 0;

        private static ulong PreviousPage(ulong start) => start == 1 ? 0 : start - PageSize;

        internal static bool CanRequest(ulong fromId, ulong nextNetId) =>
            nextNetId != 0 && (fromId == 0 || (IsPageStart(fromId) && fromId < nextNetId));

        internal static BindingInventoryCommand CreatePage<T>(Dictionary<ulong, T> registry, ulong nextNetId,
            ulong fromId, long revision)
        {
            if (revision < 0 || !CanRequest(fromId, nextNetId)) return null;
            // NetIds start at 1. nextNetId is exclusive, including on exact page boundaries.
            if (fromId == 0)
                fromId = nextNetId == 1 ? 1UL : 1 + (nextNetId - 2) / PageSize * PageSize;

            int count = (int)Math.Min(PageSize, nextNetId - fromId);
            byte[] mask = new byte[(count + 7) / 8];
            for (int bit = 0; bit < count; bit++)
            {
                if (registry.TryGetValue(fromId + (ulong)bit, out _))
                    mask[bit >> 3] |= (byte)(1 << (bit & 7));
            }

            return new BindingInventoryCommand
            {
                FromId = fromId,
                Presence = mask,
                NextId = PreviousPage(fromId),
                Revision = revision
            };
        }

        internal static bool IsValidResponse(BindingInventoryCommand page)
        {
            if (page == null || page.SenderId != 0 || page.Revision < 0 || page.Presence == null ||
                page.Presence.Length > BindingInventoryCommand.MaxBytes || !IsPageStart(page.FromId) ||
                page.NextId != PreviousPage(page.FromId)) return false;
            if (page.Presence.Length == 0) return page.FromId == 1;

            // Leave room for the registry's exclusive next ID. The last byte of
            // the highest possible page has padding bits that must remain clear.
            ulong available = ulong.MaxValue - page.FromId;
            ulong bits = (ulong)page.Presence.Length * 8;
            return bits <= available || (bits - available < 8 &&
                page.Presence[page.Presence.Length - 1] >> (int)(available & 7) == 0);
        }

        internal static ulong[] FindMissing<T>(Dictionary<ulong, T> registry, BindingInventoryCommand page)
        {
            if (!IsValidResponse(page)) return null;
            List<ulong> result = null;
            for (int bit = page.Presence.Length * 8 - 1; bit >= 0; bit--)
            {
                if ((page.Presence[bit >> 3] & (1 << (bit & 7))) == 0) continue;
                ulong id = page.FromId + (ulong)bit;
                if (registry.TryGetValue(id, out _)) continue;
                result ??= new List<ulong>(BindingRefreshCommand.MaxIds);
                result.Add(id);
                if (result.Count == BindingRefreshCommand.MaxIds) break;
            }
            return result?.ToArray() ?? Array.Empty<ulong>();
        }
    }
}
