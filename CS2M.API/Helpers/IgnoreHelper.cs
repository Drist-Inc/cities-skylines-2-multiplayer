using System;
using System.Collections.Generic;
using System.Threading;

namespace CS2M.API.Helpers
{
    /// <summary>
    ///     Thread-local re-entrancy guard used to suppress outgoing multiplayer command capture
    ///     while applying incoming remote commands locally. Supports nested scopes and selective exceptions.
    /// </summary>
    public sealed class IgnoreHelper
    {
        private static readonly ThreadLocal<IgnoreHelper> _instance =
            new ThreadLocal<IgnoreHelper>(() => new IgnoreHelper());

        public static IgnoreHelper Instance
        {
            get => _instance.Value;
            set => _instance.Value = value;
        }

        private int _ignoreAll;
        private readonly HashSet<string> _exceptions = new HashSet<string>();

        public void StartIgnore()
        {
            _ignoreAll++;
        }

        public void StartIgnore(string except)
        {
            StartIgnore();
            if (!string.IsNullOrEmpty(except))
            {
                _exceptions.Add(except);
            }
        }

        public void EndIgnore()
        {
            _ignoreAll = Math.Max(_ignoreAll - 1, 0);
        }

        public void EndIgnore(string except)
        {
            EndIgnore();
            if (!string.IsNullOrEmpty(except))
            {
                _exceptions.Remove(except);
            }
        }

        public bool IsIgnored()
        {
            return _ignoreAll > 0;
        }

        public bool IsIgnored(string action)
        {
            return IsIgnored() && !_exceptions.Contains(action);
        }

        public void ResetIgnore()
        {
            _ignoreAll = 0;
            _exceptions.Clear();
        }

        /// <summary>
        ///     Starts an ignore scope that is guaranteed to end on Dispose, even if an exception is thrown.
        /// </summary>
        public IgnoreScope Scope(string except = null)
        {
            return new IgnoreScope(this, except);
        }

        public readonly struct IgnoreScope : IDisposable
        {
            private readonly IgnoreHelper _helper;
            private readonly string _except;

            internal IgnoreScope(IgnoreHelper helper, string except)
            {
                _helper = helper;
                _except = except;
                if (string.IsNullOrEmpty(except))
                {
                    _helper.StartIgnore();
                }
                else
                {
                    _helper.StartIgnore(except);
                }
            }

            public void Dispose()
            {
                if (string.IsNullOrEmpty(_except))
                {
                    _helper.EndIgnore();
                }
                else
                {
                    _helper.EndIgnore(_except);
                }
            }
        }
    }
}
