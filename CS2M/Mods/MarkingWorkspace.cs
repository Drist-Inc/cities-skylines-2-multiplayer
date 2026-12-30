using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unity.Entities;

namespace CS2M.Mods
{
    // JunctionMarkings 0.4.2. Bind once against the loaded mod. The extractor
    // builds a detached workspace from roads in this World, not from the
    // center, radius, anchors or road geometry claimed by the sender.
    internal sealed class MarkingWorkspace
    {
        private readonly MethodInfo _instance, _extract, _extractEdges, _nodes, _edges, _hybrid, _export, _apply;
        private readonly FieldInfo _entries, _workspace, _entryNodes, _entryEdges, _key, _center, _radius,
            _x, _y, _z, _anchors, _anchorId, _curves, _curveId, _boundary;
        private readonly MarkingFormat.Binding _codec;
        internal readonly MethodInfo Dirty, Remove, Render, Preload, Load, Save, ExpandEdges, ExpandHybrid;
        internal readonly FieldInfo Pending;

        internal MarkingWorkspace(Assembly assembly)
        {
            Type Mod(string name) => assembly.GetType("JunctionMarkings." + name, true);
            Type render = Mod("JunctionRenderSystem"), entry = Mod("JunctionRenderSystem+JunctionEntry");
            Type storage = Mod("ExternalSaveSystem"), extractor = Mod("JunctionExtractor"), codec = Mod("Geo.JunctionStoreCodec");
            Type ws = Mod("Geo.JunctionWorkspace"), point = Mod("Geo.Vec3"), surface = Mod("Geo.SurfaceField");
            Type anchor = Mod("Geo.JunctionAnchor"), curve = Mod("Geo.MarkingCurve"), dto = Mod("Geo.SavedJunctionDto");
            Type list = typeof(IReadOnlyList<Entity>), em = typeof(EntityManager), flag = typeof(bool);
            Type target = ws.MakeByRefType(), field = surface.MakeByRefType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            MethodInfo Method(Type owner, string name, Type result, bool shared, params Type[] args)
            {
                var method = owner.GetMethod(name, flags | (shared ? BindingFlags.Static : BindingFlags.Instance),
                    null, args, null);
                return method?.ReturnType == result ? method : throw new MissingMethodException(owner.FullName, name);
            }
            FieldInfo Field(Type owner, string name, Type type)
            {
                var member = owner.GetField(name, flags | BindingFlags.Instance);
                return member?.FieldType == type ? member : throw new MissingFieldException(owner.FullName, name);
            }
            _instance = Method(render, "get_Instance", render, true);
            _entries = Field(render, "m_Entries", typeof(Dictionary<,>).MakeGenericType(typeof(string), entry));
            _workspace = Field(entry, "Workspace", ws);
            _entryNodes = Field(entry, "Nodes", typeof(List<Entity>));
            _entryEdges = Field(entry, "Edges", typeof(List<Entity>));
            _extract = Method(extractor, "Extract", flag, true, em, list, list, target, field);
            _extractEdges = Method(extractor, "ExtractEdges", flag, true, em, list, target, field);
            _nodes = Method(render, "GetOrCreateForNodes", entry, false, list, flag);
            _edges = Method(render, "GetOrCreateForEdges", entry, false, list, flag);
            _hybrid = Method(render, "GetOrCreateForHybrid", entry, false, list, list, flag);
            _key = Field(ws, "Key", typeof(string));
            _center = Field(ws, "Center", point);
            _radius = Field(ws, "Radius", typeof(float));
            _x = Field(point, "X", typeof(float));
            _y = Field(point, "Y", typeof(float));
            _z = Field(point, "Z", typeof(float));
            _anchors = Field(ws, "Anchors", typeof(List<>).MakeGenericType(anchor));
            _anchorId = Field(anchor, "Id", typeof(string));
            _curves = Field(ws, "Curves", typeof(List<>).MakeGenericType(curve));
            _curveId = Field(curve, "Id", typeof(string));
            _boundary = Field(curve, "IsBoundary", flag);
            _export = Method(codec, "Export", dto, true, ws);
            _apply = Method(codec, "ApplyToWorkspace", typeof(void), true, dto, ws);
            _codec = new MarkingFormat.Binding(dto);
            Dirty = Method(render, "MarkDirty", typeof(void), false, typeof(string));
            Remove = Method(render, "RemoveEntry", typeof(void), false, typeof(string));
            Render = Method(render, "OnUpdate", typeof(void), false);
            ExpandHybrid = Method(render, "ExpandHybridForEntry", flag, false, entry, list, list);
            ExpandEdges = Method(render, "ExpandEdgesForEntry", flag, false, entry, list);
            Preload = Method(storage, "OnGamePreload", typeof(void), false,
                typeof(Colossal.Serialization.Entities.Purpose), typeof(Game.GameMode));
            Load = Method(storage, "LoadForCurrentCity", typeof(void), false);
            Save = Method(storage, "SaveCurrentCity", typeof(void), false);
            Pending = Field(storage, "m_LoadPending", flag);
        }

        internal ComponentSystemBase SystemFor(World world)
        {
            var system = (ComponentSystemBase)_instance.Invoke(null, null);
            if (system == null || system.World != world) throw new InvalidOperationException("No marking renderer");
            return system;
        }

        internal IDictionary Entries(ComponentSystemBase system) => (IDictionary)_entries.GetValue(system);
        internal object Workspace(object entry) => _workspace.GetValue(entry);
        internal string Key(object ws) => (string)_key.GetValue(ws);
        internal Entity[] Targets(object entry, out int nodes)
        {
            var first = (List<Entity>)_entryNodes.GetValue(entry);
            nodes = first.Count;
            return first.Concat((List<Entity>)_entryEdges.GetValue(entry)).ToArray();
        }

        internal MarkingDocument.Design Capture(object ws) => _codec.Capture(_export.Invoke(null, new[] { ws }));
        internal void Apply(object ws, MarkingDocument.Design design) =>
            _apply.Invoke(null, new[] { _codec.Materialize(design), ws });

        internal object Create(ComponentSystemBase system, Entity[] targets, int nodes)
        {
            if (nodes == 0) return _edges.Invoke(system, new object[] { targets, false });
            if (nodes == targets.Length) return _nodes.Invoke(system, new object[] { targets, false });
            return _hybrid.Invoke(system, new object[] { targets.Take(nodes).ToArray(), targets.Skip(nodes).ToArray(), false });
        }

        internal bool CanRender(EntityManager em, Entity[] targets, MarkingDocument doc, byte[] encoded)
            => CanRender(em, targets, doc, encoded, out _);

        internal bool CanRender(EntityManager em, Entity[] targets, MarkingDocument doc, byte[] encoded, out string error)
        {
            error = "unable to extract road geometry";
            var args = doc.NodeCount == 0 ? new object[] { em, targets, null, null }
                : new object[] { em, targets.Take(doc.NodeCount).ToArray(), targets.Skip(doc.NodeCount).ToArray(), null, null };
            if (!(bool)(doc.NodeCount == 0 ? _extractEdges : _extract).Invoke(null, args)) return false;
            var ws = args[args.Length - 2];
            error = "workspace key changed";
            if (ws == null || Key(ws) != doc.Key) return false;
            var center = _center.GetValue(ws);
            var anchors = new HashSet<string>(StringComparer.Ordinal);
            var boundaries = new HashSet<string>(StringComparer.Ordinal);
            foreach (var anchor in (IEnumerable)_anchors.GetValue(ws)) anchors.Add((string)_anchorId.GetValue(anchor));
            foreach (var curve in (IEnumerable)_curves.GetValue(ws))
                if ((bool)_boundary.GetValue(curve)) boundaries.Add((string)_curveId.GetValue(curve));
            error = "layout outside geometry or missing anchors";
            if (!doc.Fits((float)_x.GetValue(center), (float)_y.GetValue(center), (float)_z.GetValue(center),
                (float)_radius.GetValue(ws), anchors, boundaries)) return false;
            // The native codec can repair IDs, drop a rule or snap an anchor.
            // Reject lossy imports before touching the selected junction.
            Apply(ws, doc.Layout);
            doc.Layout = Capture(ws);
            if (!MarkingFormat.Encode(doc).SequenceEqual(encoded))
            {
                error = "native import changed layout";
                return false;
            }
            error = null;
            return true;
        }
    }
}
