using Game.Routes;
using Game.UI.InGame;
using HarmonyLib;
using Unity.Entities;

namespace CS2M.Injections
{
    // The info card updates the line directly instead of calling SetLineColor
    // in the transport overview. Reuse its sender for the same eligible lines.
    [HarmonyPatch(typeof(ColorSection), "OnSetColor")]
    internal static class RouteInfoColorPatch
    {
        private static bool Prefix() => CityPatchGuard.AllowPanelChange();

        internal static bool CanSetColor(EntityManager em, Entity route) =>
            em.Exists(route) && !em.HasComponent<Game.Common.Deleted>(route) &&
            em.HasComponent<Route>(route) && em.HasBuffer<RouteWaypoint>(route) &&
            em.HasComponent<Color>(route) && (em.HasComponent<TransportLine>(route) || em.HasComponent<WorkRoute>(route));

        private static void Postfix(ColorSection __instance, UnityEngine.Color __0)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            var route = __instance.World.GetExistingSystemManaged<SelectedInfoUISystem>().selectedEntity;
            if (CanSetColor(__instance.World.EntityManager, route))
                RouteColorPatch.Postfix(route, __0);
        }
    }
}
