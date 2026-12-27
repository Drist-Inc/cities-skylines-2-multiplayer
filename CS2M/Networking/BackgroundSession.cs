using System;

namespace CS2M.Networking
{
    // Called on the Unity thread. Keep the original value across loading and reconnects.
    internal sealed class BackgroundSession
    {
        private readonly Func<bool> _get;
        private readonly Action<bool> _set;
        private bool _original;
        internal bool Active { get; private set; }

        internal BackgroundSession(Func<bool> get, Action<bool> set)
        {
            _get = get;
            _set = set;
        }

        internal bool SetActive(bool active)
        {
            if (active == Active) return false;
            if (active)
            {
                _original = _get();
                if (!_original) _set(true);
            }
            else if (_get() != _original) _set(_original);
            Active = active;
            return true;
        }

        internal void Refresh()
        {
            if (Active && !_get()) _set(true);
        }
    }
}
