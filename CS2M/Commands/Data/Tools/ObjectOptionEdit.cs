namespace CS2M.Commands.Data.Tools
{
    public enum ObjectOption : byte { PreventOverride = 1, TransformLock }

    // Both values must be present. Replaying a blind toggle would undo a newer edit.
    public sealed class ObjectOptionEdit
    {
        public ObjectOption Option { get; set; }
        public bool? Previous { get; set; }
        public bool? Desired { get; set; }
    }
}
