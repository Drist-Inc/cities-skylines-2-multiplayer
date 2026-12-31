using System.Collections.Generic;
using CS2M.Commands.Data.Tools;

namespace CS2M.Systems
{
    internal sealed class ToolReplayGuard
    {
        public int ConsecutiveMismatches { get; private set; }
        private bool _warningShown;

        public bool ShouldWarn()
        {
            if (_warningShown) return false;
            _warningShown = true;
            return true;
        }

        public void ObserveChecksum(bool matched)
        {
            if (matched)
            {
                Reset();
            }
            else if (ConsecutiveMismatches < int.MaxValue)
            {
                ConsecutiveMismatches++;
            }
        }

        public void Reset()
        {
            ConsecutiveMismatches = 0;
            _warningShown = false;
        }

        // A pure bulldozer click must actually remove every target. Road upgrades
        // can legitimately retain the original entity and are checked by binding.
        public static string VerifyDemolition(ToolActionCommand cmd, System.Func<ulong, bool> exists)
        {
            const uint delete = (uint)Game.Tools.CreationFlags.Delete;
            if (!cmd.AwaitHost || !cmd.Definitions.TrueForAll(d => (d.Flags & delete) != 0)) return null;
            foreach (var d in cmd.Definitions)
                if (exists(d.OriginalNetId)) return $"Demolition target #{d.OriginalNetId} still exists after apply";
            return null;
        }

        // Validate the entire batch before any definition reaches the game.
        public string GetRejection(ToolActionCommand cmd, bool validateDependencies = false)
        {
            if (cmd?.Definitions == null || cmd.Definitions.Count == 0)
            {
                return "Missing tool definitions";
            }
            if (cmd.Removal != AreaRemoval.None && !DistrictDeletePatch.Valid(cmd))
                return "Invalid removal target or identity";
            if (!DirectEdits.Handles(cmd) && !EcsOutcome.Valid(cmd.Outcome, cmd.Revision))
                return "Invalid ECS result";

            // Host-authorized edits and deletions always require an identity for each
            // world dependency. Replay checks those identities against live entities.
            const uint delete = (uint)Game.Tools.CreationFlags.Delete;
            bool deleting = cmd.Definitions.Exists(d => d != null && (d.Flags & delete) != 0);
            bool requireReferences = validateDependencies || cmd.AwaitHost || ConsecutiveMismatches >= 2 || deleting;
            HashSet<ulong> references = null;
            if (requireReferences && cmd.References != null && cmd.References.Count > 0)
            {
                references = new HashSet<ulong>();
                foreach (EntityNetIdBinding reference in cmd.References)
                {
                    if (reference == null || reference.NetId == 0 || string.IsNullOrWhiteSpace(reference.CanonicalKey) ||
                        !references.Add(reference.NetId))
                    {
                        return "Invalid or duplicate tool reference";
                    }
                }
            }

            bool Missing(ulong id) => id != 0 && references?.Contains(id) != true;
            if (!TrafficTool.ValidBatch(cmd, Missing)) return "Invalid traffic junction or lane identity";

            bool hasRoute = false;
            foreach (SerializedToolDefinition definition in cmd.Definitions)
            {
                if (definition == null)
                {
                    return "Null tool definition";
                }
                if (definition.Property != null && cmd.EditKind != DirectEditKind.Property ||
                    definition.Document != null && cmd.EditKind != DirectEditKind.Document ||
                    definition.SubElement != null && cmd.EditKind != DirectEditKind.SubElement ||
                    definition.Move != null && cmd.EditKind != DirectEditKind.Transform ||
                    definition.OptionChange != null && cmd.EditKind != DirectEditKind.ObjectOption)
                    return "Unexpected direct edit data";

                if ((definition.Flags & (uint)Game.Tools.CreationFlags.Permanent) != 0)
                    return "Permanent definition cannot be replayed as a preview";
                if (definition.MissingDependency) return "Unregistered tool dependency";
                if (definition.AttachedPrefab != null)
                {
                    if (definition.AttachedNetId != 0) return "Ambiguous tool attachment";
                    if (!definition.AttachedPrefab.IsValid) return "Invalid attachment prefab";
                }

                if ((definition.Flags & delete) != 0)
                {
                    if (definition.OriginalNetId == 0) return "Cannot delete without an original target";
                    if (definition.MissingDeleteDependency) return "Unregistered dependency in demolition";
                }

                if (requireReferences && (Missing(definition.OriginalNetId) || Missing(definition.OwnerNetId) ||
                                          Missing(definition.AttachedNetId)))
                {
                    return "Missing tool target identity";
                }

                if (definition.AreaNodes != null && definition.AreaNodes.Exists(n => n == null ||
                    !IsFinite(n.X) || !IsFinite(n.Y) || !IsFinite(n.Z) || !IsFinite(n.Elevation)))
                    return "Invalid area boundary";

                if (definition.ObjectDef is { } obj && !IsFinite(obj)) return "Invalid object geometry";
                if (definition.OwnerDef is { } owner && !IsFinite(owner)) return "Invalid owner transform";
                if (definition.Zoning is { } zone && !IsFinite(zone)) return "Invalid zoning geometry";
                // GenerateBrushes divides the stroke length by a quarter of the brush size.
                if (definition.BrushDef is { } brush && (!IsFinite(brush) || brush.Size <= 0 || brush.Time < 0))
                    return "Invalid brush stroke";
                // A receipt alone cannot establish which competing brush won.
                // The author must apply the host's ordered action as well.
                if (validateDependencies && !cmd.AwaitHost && (definition.Zoning != null || definition.BrushDef != null))
                    return "Surface editing requires host confirmation";

                if (definition.RouteWaypoints != null)
                {
                    // GenerateRoutesSystem.FindSubElements indexes one shared
                    // preview's points and segments into each route's buffers.
                    // Two lines in a single preview can overwrite each other.
                    if (hasRoute) return "Multiple routes in one preview";
                    hasRoute = true;
                    if (!cmd.AwaitHost) return "Route requires host confirmation";
                    if (definition.OriginalNetId == 0 && definition.Prefab?.IsValid != true)
                        return "Route has no valid prefab or original entity";
                    if (definition.RouteWaypoints.Count == 0 && (definition.Flags & delete) == 0)
                        return "Missing route waypoints";
                    foreach (var wp in definition.RouteWaypoints)
                    {
                        if (wp == null || !IsFinite(wp.X) || !IsFinite(wp.Y) || !IsFinite(wp.Z))
                            return "Invalid route waypoint";
                        if (Missing(wp.ConnectionNetId) || Missing(wp.OriginalNetId))
                            return "Missing route waypoint identity";
                    }
                }

                NetCourseDto course = definition.NetCourse;
                if (course == null) continue;

                if (definition.Prefab?.IsValid != true && definition.OriginalNetId == 0)
                {
                    return "Network course has no valid prefab or original entity";
                }

                if (course.Start == null || course.End == null)
                {
                    return "Missing network course endpoint";
                }

                if (!IsFinite(course) || !IsFinite(course.Start) || !IsFinite(course.End))
                {
                    return "Non-finite network course geometry";
                }

                if (course.Length < 0)
                {
                    return "Negative network course length";
                }

                if (requireReferences && (Missing(course.Start.EntityNetId) || Missing(course.End.EntityNetId)))
                {
                    return "Missing course endpoint identity";
                }
            }

            return DirectEdits.Handles(cmd) ? DirectEdits.Validate(cmd) : null;
        }

        private static bool IsFinite(ObjectDefinitionDto o) =>
            IsFinite(o.PosX) && IsFinite(o.PosY) && IsFinite(o.PosZ) &&
            IsFinite(o.LocalPosX) && IsFinite(o.LocalPosY) && IsFinite(o.LocalPosZ) &&
            IsFinite(o.ScaleX) && IsFinite(o.ScaleY) && IsFinite(o.ScaleZ) &&
            IsFinite(o.RotX) && IsFinite(o.RotY) && IsFinite(o.RotZ) && IsFinite(o.RotW) &&
            IsFinite(o.LocalRotX) && IsFinite(o.LocalRotY) && IsFinite(o.LocalRotZ) && IsFinite(o.LocalRotW) &&
            IsFinite(o.Elevation) && IsFinite(o.Intensity) && IsFinite(o.Age);

        private static bool IsFinite(OwnerDefinitionDto o) =>
            IsFinite(o.PosX) && IsFinite(o.PosY) && IsFinite(o.PosZ) &&
            IsFinite(o.RotX) && IsFinite(o.RotY) && IsFinite(o.RotZ) && IsFinite(o.RotW);

        private static bool IsFinite(BrushDefinitionDto b) =>
            IsFinite(b.LineAx) && IsFinite(b.LineAy) && IsFinite(b.LineAz) &&
            IsFinite(b.LineBx) && IsFinite(b.LineBy) && IsFinite(b.LineBz) &&
            IsFinite(b.TargetX) && IsFinite(b.TargetY) && IsFinite(b.TargetZ) &&
            IsFinite(b.StartX) && IsFinite(b.StartY) && IsFinite(b.StartZ) &&
            IsFinite(b.Angle) && IsFinite(b.Size) && IsFinite(b.Strength) && IsFinite(b.Time);

        private static bool IsFinite(ZoningDto z) =>
            IsFinite(z.Ax) && IsFinite(z.Ay) && IsFinite(z.Az) &&
            IsFinite(z.Bx) && IsFinite(z.By) && IsFinite(z.Bz) &&
            IsFinite(z.Cx) && IsFinite(z.Cy) && IsFinite(z.Cz) &&
            IsFinite(z.Dx) && IsFinite(z.Dy) && IsFinite(z.Dz);

        private static bool IsFinite(NetCourseDto c) =>
            IsFinite(c.Ax) && IsFinite(c.Ay) && IsFinite(c.Az) &&
            IsFinite(c.Bx) && IsFinite(c.By) && IsFinite(c.Bz) &&
            IsFinite(c.Cx) && IsFinite(c.Cy) && IsFinite(c.Cz) &&
            IsFinite(c.Dx) && IsFinite(c.Dy) && IsFinite(c.Dz) &&
            IsFinite(c.ElevX) && IsFinite(c.ElevY) && IsFinite(c.Length);

        private static bool IsFinite(CoursePosDto p) =>
            IsFinite(p.PosX) && IsFinite(p.PosY) && IsFinite(p.PosZ) &&
            IsFinite(p.RotX) && IsFinite(p.RotY) && IsFinite(p.RotZ) && IsFinite(p.RotW) &&
            IsFinite(p.ElevX) && IsFinite(p.ElevY) &&
            IsFinite(p.CourseDelta) && IsFinite(p.SplitPosition);

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
