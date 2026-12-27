using Game.Routes;
using Game.UI.InGame;
using HarmonyLib;

namespace CS2M.Injections
{
    // The info card updates the line directly instead of calling SetLineColor
    // in the transport overview. Reuse its sender for the same eligible lines.
    [HarmonyPatch(typeof(ColorSection), "OnSetColor")]
    internal static class RouteInfoColorPatch
    {
        private static void Postfix(ColorSection __instance, UnityEngine.Color __0)
        {
            if (!CityPatchGuard.ShouldSend()) return;
            var route = __instance.World.GetExistingSystemManaged<SelectedInfoUISystem>().selectedEntity;
            var em = __instance.World.EntityManager;
            if (em.Exists(route) && em.HasComponent<Route>(route) && em.HasBuffer<RouteWaypoint>(route) &&
                em.HasComponent<Color>(route) && (em.HasComponent<TransportLine>(route) || em.HasComponent<WorkRoute>(route)))
                RouteColorPatch.Postfix(route, __0);
        }
    }
}
