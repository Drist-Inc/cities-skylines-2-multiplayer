using System;
using System.Collections.Generic;
using CS2M.Commands.Data.Tools;

namespace CS2M.Systems
{
    internal static class ToolBindingMatcher
    {
        public static IEnumerable<(int localIndex, ulong netId)> Match(
            IReadOnlyList<string> localKeys, IReadOnlyList<EntityNetIdBinding> bindings)
        {
            if (localKeys == null || localKeys.Count == 0 || bindings == null || bindings.Count == 0)
            {
                yield break;
            }

            var localIndices = new Dictionary<string, int>(localKeys.Count, StringComparer.Ordinal);
            for (int i = 0; i < localKeys.Count; i++)
            {
                string key = localKeys[i];
                if (!string.IsNullOrWhiteSpace(key))
                {
                    // Keep duplicate keys invalid even if the same key appears a third time.
                    localIndices[key] = localIndices.ContainsKey(key) ? -1 : i;
                }
            }

            // Check the entire batch before yielding. A later conflict invalidates both bindings.
            var remoteKeys = new HashSet<string>(StringComparer.Ordinal);
            var seenIds = new HashSet<ulong>();
            var duplicateIds = new HashSet<ulong>();
            foreach (EntityNetIdBinding binding in bindings)
            {
                if (binding == null) continue;

                if (!seenIds.Add(binding.NetId))
                {
                    duplicateIds.Add(binding.NetId);
                }

                if (binding.CanonicalKey != null && !remoteKeys.Add(binding.CanonicalKey))
                {
                    localIndices.Remove(binding.CanonicalKey);
                }
            }

            foreach (EntityNetIdBinding binding in bindings)
            {
                if (binding != null && binding.NetId != 0 && !duplicateIds.Contains(binding.NetId) &&
                    binding.CanonicalKey != null && localIndices.TryGetValue(binding.CanonicalKey, out int index) &&
                    index >= 0)
                {
                    yield return (index, binding.NetId);
                }
            }
        }
    }
}
