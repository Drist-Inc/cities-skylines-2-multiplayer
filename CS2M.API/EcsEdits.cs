using System;
using System.Collections.Generic;
using Unity.Entities;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CS2M")]

namespace CS2M.API
{
    public enum EcsTarget { StaticObject, District, Edge }

    /// <summary>
    /// Codec for one reversible property on an existing object. Return null from
    /// Read for an unsupported object. Only stable values can cross the network.
    /// Write must be synchronous and must not trigger other changes.
    /// </summary>
    public interface IEcsProperty
    {
        bool IsValid(byte[] value);
        byte[] Read(EntityManager em, Entity target);
        void Write(EntityManager em, Entity target, byte[] value);
    }

    public interface IEcsRegistry
    {
        /// <summary>Use a unique versioned key such as author.tool.property.v1.</summary>
        void Register(string schema, IEcsProperty property, EcsTarget target = EcsTarget.StaticObject);
    }

    /// <summary>
    /// Game thread only. True means queued or unchanged, not accepted by the host.
    /// Never repeat the edit locally on failure.
    /// </summary>
    public static class EcsEdits
    {
        internal static Func<string, Entity, byte[], bool> Submit;
        internal static Func<string, IReadOnlyList<Entity>, Action, bool> Capture;

        /// <summary>Request a new absolute value before changing the local object.</summary>
        public static bool TrySubmit(string schema, Entity target, byte[] desired) =>
            Submit?.Invoke(schema, target, desired) == true;

        /// <summary>
        /// Run one reversible synchronous edit of the specified property on up to
        /// 64 targets. CS2M compares and restores the local state before submission.
        /// Do not schedule jobs, create entities or mutate other properties here.
        /// </summary>
        public static bool TryCapture(string schema, IReadOnlyList<Entity> targets, Action edit) =>
            Capture?.Invoke(schema, targets, edit) == true;
    }
}
