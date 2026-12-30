using System.Collections.Generic;
using CS2M.API.Commands;
using CS2M.Systems;

namespace CS2M.Commands.Data.Tools
{
    public class EntityNetIdBinding
    {
        public ulong NetId { get; set; }
        public string CanonicalKey { get; set; }
        public string Detail { get; set; }
        public RoadWitness Witness { get; set; }
    }

    public class CoursePosDto
    {
        public ulong EntityNetId { get; set; }
        public float PosX { get; set; }
        public float PosY { get; set; }
        public float PosZ { get; set; }
        public float RotX { get; set; }
        public float RotY { get; set; }
        public float RotZ { get; set; }
        public float RotW { get; set; }
        public float ElevX { get; set; }
        public float ElevY { get; set; }
        public float CourseDelta { get; set; }
        public float SplitPosition { get; set; }
        public uint Flags { get; set; }
        public int ParentMesh { get; set; }
    }

    public class NetCourseDto
    {
        public CoursePosDto Start { get; set; }
        public CoursePosDto End { get; set; }
        public float Ax { get; set; }
        public float Ay { get; set; }
        public float Az { get; set; }
        public float Bx { get; set; }
        public float By { get; set; }
        public float Bz { get; set; }
        public float Cx { get; set; }
        public float Cy { get; set; }
        public float Cz { get; set; }
        public float Dx { get; set; }
        public float Dy { get; set; }
        public float Dz { get; set; }
        public float ElevX { get; set; }
        public float ElevY { get; set; }
        public float Length { get; set; }
        public int FixedIndex { get; set; }
    }

    public class ObjectDefinitionDto
    {
        public float PosX { get; set; }
        public float PosY { get; set; }
        public float PosZ { get; set; }
        public float LocalPosX { get; set; }
        public float LocalPosY { get; set; }
        public float LocalPosZ { get; set; }
        public float ScaleX { get; set; }
        public float ScaleY { get; set; }
        public float ScaleZ { get; set; }
        public float RotX { get; set; }
        public float RotY { get; set; }
        public float RotZ { get; set; }
        public float RotW { get; set; }
        public float LocalRotX { get; set; }
        public float LocalRotY { get; set; }
        public float LocalRotZ { get; set; }
        public float LocalRotW { get; set; }
        public float Elevation { get; set; }
        public float Intensity { get; set; }
        public float Age { get; set; }
        public bool IsDecoration { get; set; }
        public int ParentMesh { get; set; }
        public int GroupIndex { get; set; }
        public int Probability { get; set; }
        public int PrefabSubIndex { get; set; }
        public byte ColorVariationNumber { get; set; }
    }

    public class OwnerDefinitionDto
    {
        public NetPrefabKey Prefab { get; set; }
        public float PosX { get; set; }
        public float PosY { get; set; }
        public float PosZ { get; set; }
        public float RotX { get; set; }
        public float RotY { get; set; }
        public float RotZ { get; set; }
        public float RotW { get; set; }
    }

    public class BrushDefinitionDto
    {
        public NetPrefabKey ToolPrefab { get; set; }
        public float LineAx { get; set; }
        public float LineAy { get; set; }
        public float LineAz { get; set; }
        public float LineBx { get; set; }
        public float LineBy { get; set; }
        public float LineBz { get; set; }
        public float Angle { get; set; }
        public float Size { get; set; }
        public float Strength { get; set; }
        public float Time { get; set; }
        public float TargetX { get; set; }
        public float TargetY { get; set; }
        public float TargetZ { get; set; }
        public float StartX { get; set; }
        public float StartY { get; set; }
        public float StartZ { get; set; }
    }

    public class ZoningDto
    {
        public float Ax { get; set; }
        public float Ay { get; set; }
        public float Az { get; set; }
        public float Bx { get; set; }
        public float By { get; set; }
        public float Bz { get; set; }
        public float Cx { get; set; }
        public float Cy { get; set; }
        public float Cz { get; set; }
        public float Dx { get; set; }
        public float Dy { get; set; }
        public float Dz { get; set; }
        public uint Flags { get; set; }
    }

    public class UpgradedDto
    {
        public uint General { get; set; }
        public uint Left { get; set; }
        public uint Right { get; set; }
    }

    public class AreaNodeDto
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Elevation { get; set; }
    }

    public class RouteWaypointDto
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public ulong ConnectionNetId { get; set; }
        public ulong OriginalNetId { get; set; }
    }

    public class RouteColorDto
    {
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }
        public byte A { get; set; }
    }

    public enum DirectEditKind : byte { None, Transform, Tree, ObjectOption, Property, SubElement, Document }
    public enum MovedKind : byte { Object = 1, Node, Edge, Surface }

    public class MoveProperties
    {
        public MovedKind Kind { get; set; }
        public bool Elevated { get; set; }
        public float ElevationX { get; set; }
        public float ElevationY { get; set; }
        public int ElevationFlags { get; set; }
        // Only a detach has a previous parent distinct from the final AttachedNetId.
        public ulong PreviousAttachedNetId { get; set; }
    }

    public class SerializedToolDefinition
    {
        public NetPrefabKey Prefab { get; set; }
        public NetPrefabKey SubPrefab { get; set; }
        public ulong OriginalNetId { get; set; }
        public ulong OwnerNetId { get; set; }
        public ulong AttachedNetId { get; set; }
        // Zero normally means an optional reference. Preserve the difference when
        // a real demolition dependency could not be translated on the sender.
        public bool MissingDeleteDependency { get; set; }
        public uint Flags { get; set; }
        public int RandomSeed { get; set; }

        public NetCourseDto NetCourse { get; set; }
        public ObjectDefinitionDto ObjectDef { get; set; }
        public OwnerDefinitionDto OwnerDef { get; set; }
        public BrushDefinitionDto BrushDef { get; set; }
        public ZoningDto Zoning { get; set; }
        public UpgradedDto Upgraded { get; set; }
        public List<AreaNodeDto> AreaNodes { get; set; }
        public List<RouteWaypointDto> RouteWaypoints { get; set; }

        // CreationDefinition.m_Attached may point to a prefab instead of a world entity.
        // An unresolved dependency must never be treated as an optional null reference.
        public NetPrefabKey AttachedPrefab { get; set; }
        public bool MissingDependency { get; set; }
        public ToolExtras Extras { get; set; }
        public RouteColorDto RouteColor { get; set; }
        public MoveProperties Move { get; set; }
        public ObjectOptionEdit OptionChange { get; set; }
        public Mods.PropertyChange Property { get; set; }
        public Systems.SubElementEdit SubElement { get; set; }
        public Mods.DocumentChange Document { get; set; }
    }

    public enum AreaRemoval : byte { None, District, Park, ParkAndBuildings, Upgrade, TransportLine }

    /// <summary>
    ///     Unified ECS tool-application payload covering roads, networks, buildings, upgrades,
    ///     trees, props, bulldozing, zoning, areas/districts, routes, and terrain brushes.
    /// </summary>
    public class ToolActionCommand : CommandBase
    {
        public long Revision { get; set; }
        // Conflict boundary at selection time. Normally the last fully applied revision.
        public long BaseRevision { get; set; }
        // A deferred tool is applied even on the sender only after the host commits.
        public bool AwaitHost { get; set; }
        public DirectEditKind EditKind { get; set; }
        public AreaRemoval Removal { get; set; }
        public List<EntityNetIdBinding> References { get; set; } = new();
        public uint ActionSeq { get; set; }
        public string ToolName { get; set; }
        public List<SerializedToolDefinition> Definitions { get; set; } = new();
        public List<EntityNetIdBinding> AssignedBindings { get; set; } = new();
        public EcsOutcome Outcome { get; set; }
        // Local only. The previous parent can disappear during demolition.
        internal ulong[] PreviousOwners;
    }
}
