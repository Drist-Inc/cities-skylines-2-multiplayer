using System;
using System.IO;
using System.Security.Cryptography;
using CS2M.API;
using CS2M.API.Helpers;
using CS2M.API.Networking;
using CS2M.Commands.Data.Tools;
using CS2M.Injections;
using CS2M.Networking;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Routes;
using Game.Tools;
using Game.UI.InGame;
using HarmonyLib;
using Unity.Entities;

namespace CS2M.Systems
{
    // Deleting from the information panel bypasses CreationDefinition and ApplyTool.
    // Keep the original EndFrameBarrier timing, but only after the host verifies the target.
    [HarmonyPatch(typeof(ActionsSection), "OnDelete")]
    internal static class DistrictDeletePatch
    {
        private static bool Prefix(ActionsSection __instance)
        {
            if (!CityPatchGuard.ShouldSend()) return true;
            var world = __instance.World;
            var target = world.GetExistingSystemManaged<SelectedInfoUISystem>().selectedEntity;
            var em = world.EntityManager;
            if (!em.Exists(target)) return false;
            if (IsDistrict(em, target)) Request(world, target, AreaRemoval.District);
            else if (em.HasComponent<ServiceUpgrade>(target) || em.HasComponent<Extension>(target))
                Request(world, target, AreaRemoval.Upgrade);
            else if (em.HasComponent<TransportLine>(target)) Request(world, target, AreaRemoval.TransportLine);
            else return true;
            return false;
        }

        internal static bool IsDistrict(EntityManager em, Entity target) => em.Exists(target) &&
            em.HasComponent<Area>(target) && (em.HasComponent<District>(target) ||
            em.HasComponent<OverlayDistrict>(target) || em.HasComponent<LeisureDistrict>(target));

        private static string Tool(AreaRemoval mode) => mode switch
        {
            AreaRemoval.District or AreaRemoval.Park or AreaRemoval.ParkAndBuildings => "Area Tool",
            AreaRemoval.Upgrade => "Upgrade Tool",
            AreaRemoval.TransportLine => "Route Tool",
            _ => null
        };

        private static bool Live(EntityManager em, Entity entity) => entity != Entity.Null && em.Exists(entity) &&
            !em.HasComponent<Deleted>(entity) && !em.HasComponent<Temp>(entity);

        internal static bool Installed(EntityManager em, Entity target, out Entity owner)
        {
            owner = Entity.Null;
            if (!Live(em, target) || !em.HasComponent<Owner>(target) ||
                !(em.HasComponent<ServiceUpgrade>(target) || em.HasComponent<Extension>(target))) return false;
            owner = em.GetComponentData<Owner>(target).m_Owner;
            if (!Live(em, owner) || !em.HasBuffer<InstalledUpgrade>(owner)) return false;
            var upgrades = em.GetBuffer<InstalledUpgrade>(owner, true);
            for (int i = 0; i < upgrades.Length; i++)
                if (upgrades[i].m_Upgrade == target) return true;
            return false;
        }

        // A route has no unique transform. Include the ordered points and their connected
        // stops, or the upgrade's parent, without sending process-local entity indices.
        internal static string Detail(EntityManager em, NetworkEntityRegistrySystem registry,
            Entity target, AreaRemoval mode)
        {
            if (!Live(em, target)) return null;
            if (mode == AreaRemoval.District)
                return IsDistrict(em, target) ? registry.Describe(target) : null;
            if (mode is AreaRemoval.Park or AreaRemoval.ParkAndBuildings)
                return IsDistrict(em, target) && em.HasComponent<LeisureDistrict>(target)
                    ? registry.Describe(target) : null;

            using var data = new MemoryStream();
            using var writer = new BinaryWriter(data);
            bool WriteIdentity(Entity e)
            {
                if (!Live(em, e) || !registry.TryGetNetId(e, out ulong id) || id == 0) return false;
                writer.Write(id);
                writer.Write(registry.GetCanonicalKey(e));
                return true;
            }

            writer.Write((byte)mode);
            if (mode == AreaRemoval.Upgrade)
            {
                if (!Installed(em, target, out Entity owner) || !WriteIdentity(owner)) return null;
                writer.Write(em.HasComponent<Extension>(target));
                writer.Write(registry.Describe(target));
            }
            else if (mode == AreaRemoval.TransportLine)
            {
                if (!em.HasComponent<Route>(target) || !em.HasComponent<TransportLine>(target) ||
                    !em.HasBuffer<RouteWaypoint>(target)) return null;
                var points = em.GetBuffer<RouteWaypoint>(target, true);
                writer.Write(points.Length);
                for (int i = 0; i < points.Length; i++)
                {
                    Entity waypoint = points[i].m_Waypoint;
                    if (!WriteIdentity(waypoint) || !em.HasComponent<Waypoint>(waypoint)) return null;
                    Entity stop = em.HasComponent<Connected>(waypoint)
                        ? em.GetComponentData<Connected>(waypoint).m_Connected : Entity.Null;
                    // The stop may already have disappeared with its road. Both
                    // peers must agree it is gone. A live, unbound stop still fails.
                    if (stop == Entity.Null || !em.Exists(stop) || em.HasComponent<Deleted>(stop)) writer.Write(0UL);
                    else if (!WriteIdentity(stop)) return null;
                }
            }
            else return null;
            writer.Flush();
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(data.GetBuffer(), 0, (int)data.Length));
        }

        internal static bool Request(World world, Entity target, AreaRemoval mode)
        {
            var net = NetworkInterface.Instance;
            var local = net.LocalPlayer;
            var registry = world.GetExistingSystemManaged<NetworkEntityRegistrySystem>();
            if (!local.CanEdit || !CityPatchGuard.ShouldSend() || registry == null || !registry.TryGetNetId(target, out ulong id))
                return false;
            string detail = Detail(world.EntityManager, registry, target, mode);
            if (string.IsNullOrEmpty(detail)) return false;
            var reference = new EntityNetIdBinding
            {
                NetId = id, CanonicalKey = registry.GetCanonicalKey(target), Detail = detail
            };
            var cmd = new ToolActionCommand
            {
                SenderId = local.PlayerId, ActionSeq = ToolSyncState.NextActionSeq++,
                BaseRevision = local.PlayerType == PlayerType.CLIENT ? local.Construction.AppliedThrough : net.Journal.Revision,
                ToolName = Tool(mode), Removal = mode, AwaitHost = true,
                References = { reference },
                Definitions = { new SerializedToolDefinition { OriginalNetId = id, Flags = (uint)CreationFlags.Delete } }
            };
            if (!Valid(cmd)) return false;
            if (local.PlayerType == PlayerType.CLIENT && registry.TryGetEntity(id, out var bound) && bound == target)
                ToolSelection.TryUsePanelRevision(cmd, local.Construction);
            if (!ToolSyncState.QueueLocalRequest(cmd, local.PlayerType, local.NowMs)) return false;
            if (local.PlayerType == PlayerType.CLIENT) ToolSyncState.Outbox.Pump(local.NowMs, local.SendToServer);
            Log.Info($"[ToolSync] Requested {mode} removal, id={id}, seq={cmd.ActionSeq}.");
            return true;
        }

        internal static bool Valid(ToolActionCommand cmd) =>
            cmd != null && Tool(cmd.Removal) is { } tool && cmd.ToolName == tool && cmd.AwaitHost &&
            cmd.Definitions?.Count == 1 && cmd.Definitions[0] is { } def &&
            def.Flags == (uint)CreationFlags.Delete && def.OriginalNetId != 0 &&
            def.OwnerNetId == 0 && def.AttachedNetId == 0 && def.Prefab == null && def.SubPrefab == null &&
            def.AttachedPrefab == null && def.NetCourse == null && def.ObjectDef == null && def.OwnerDef == null &&
            def.BrushDef == null && def.Zoning == null && def.Upgraded == null && def.AreaNodes == null &&
            def.RouteWaypoints == null && def.RouteColor == null && def.Extras == null &&
            cmd.References?.Count == 1 && cmd.References[0] is { } proof &&
            proof.NetId == def.OriginalNetId && !string.IsNullOrWhiteSpace(proof.CanonicalKey) &&
            !string.IsNullOrWhiteSpace(proof.Detail);
    }

    [HarmonyPatch(typeof(UpgradesSection), "OnDelete")]
    internal static class UpgradeDeletePatch
    {
        private static bool Prefix(UpgradesSection __instance, Entity __0)
        {
            if (!CityPatchGuard.ShouldSend()) return true;
            var world = __instance.World;
            var em = world.EntityManager;
            Entity selected = world.GetExistingSystemManaged<SelectedInfoUISystem>().selectedEntity;
            if (!em.Exists(selected)) return false;
            // Mirror UpgradesSection.GetUpgradable for buildings attached to a parent.
            if (em.HasComponent<Game.Objects.Attached>(selected))
                selected = em.GetComponentData<Game.Objects.Attached>(selected).m_Parent;
            if (DistrictDeletePatch.Installed(em, __0, out var owner) && owner == selected)
                DistrictDeletePatch.Request(world, __0, AreaRemoval.Upgrade);
            return false;
        }
    }

    [HarmonyPatch(typeof(LeisureDistrictEconomyUISystem), "OnDeletePark")]
    internal static class ParkDeletePatch
    {
        private static bool Prefix(LeisureDistrictEconomyUISystem __instance, Entity __0, bool __1)
        {
            if (!CityPatchGuard.ShouldSend()) return true;
            var world = __instance.World;
            var target = __0 == Entity.Null ? world.GetExistingSystemManaged<SelectedInfoUISystem>().selectedPark : __0;
            DistrictDeletePatch.Request(world, target, __1 ? AreaRemoval.ParkAndBuildings : AreaRemoval.Park);
            return false;
        }
    }

    // ToolSystem runs before AllowBarrier<EndFrameBarrier> in MainLoop. Schedule panel
    // actions after it opens, then verify the deletion in PostTool on the following frame.
    public partial class PanelRemovalSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
            if (ToolSyncState.Incoming.Count != 0)
                World.GetExistingSystemManaged<ToolSyncReplaySystem>()?.SubmitPanelRemoval();
        }
    }

    public partial class ToolSyncReplaySystem
    {
        private ToolActionCommand _endingDistrict;
        private int _removalSession;
        private bool? _submittedRemoval;

        private void SchedulePanelRemoval(ToolActionCommand cmd)
        {
            _endingDistrict = cmd;
            _removalSession = ToolSyncState.Session;
            _submittedRemoval = null;
        }

        internal void SubmitPanelRemoval()
        {
            var cmd = _endingDistrict;
            if (cmd == null || _submittedRemoval.HasValue || _removalSession != ToolSyncState.Session ||
                !ReferenceEquals(ToolSyncState.Incoming.Peek(), cmd) ||
                NetworkInterface.Instance.LocalPlayer.PlayerStatus != PlayerStatus.PLAYING) return;
            _submittedRemoval = false;
            try
            {
                using (IgnoreHelper.Instance.Scope())
                    _submittedRemoval = ApplyPanelRemoval(cmd);
            }
            catch (Exception ex)
            {
                Log.Warn($"[ToolSync] Could not submit {cmd.Removal} #{cmd.ActionSeq}: {ex.GetBaseException().Message}");
            }
        }

        internal bool ValidPanelTarget(ToolActionCommand cmd, out Entity entity)
        {
            entity = Entity.Null;
            if (!DistrictDeletePatch.Valid(cmd)) return false;
            var proof = cmd.References[0];
            return _registry.TryGetEntity(proof.NetId, out entity) &&
                proof.CanonicalKey == _registry.GetCanonicalKey(entity) &&
                proof.Detail == DistrictDeletePatch.Detail(EntityManager, _registry, entity, cmd.Removal);
        }

        private bool ApplyPanelRemoval(ToolActionCommand cmd)
        {
            if (!ValidPanelTarget(cmd, out var entity)) return false;
            if (cmd.Removal is AreaRemoval.District or AreaRemoval.Upgrade or AreaRemoval.TransportLine)
                World.GetExistingSystemManaged<EndFrameBarrier>().CreateCommandBuffer().AddComponent<Deleted>(entity);
            else
            {
                if (!EntityManager.HasComponent<LeisureDistrict>(entity)) return false;
                var parks = World.GetExistingSystemManaged<LeisureDistrictEconomyUISystem>();
                if (parks == null) return false;
                // Inside IgnoreHelper.Scope, preserve the game's own refund and building rules.
                AccessTools.Method(typeof(LeisureDistrictEconomyUISystem), "OnDeletePark")
                    .Invoke(parks, new object[] { entity, cmd.Removal == AreaRemoval.ParkAndBuildings });
            }
            return true;
        }
    }
}
