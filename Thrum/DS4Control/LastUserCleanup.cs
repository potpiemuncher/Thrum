using System;
using System.Threading;

namespace DS4Windows
{
    /// <summary>
    /// Runs a cleanup once, when the last user lets go. An owner that waits
    /// only a bounded time for its worker thread must not free what the worker
    /// may still be using; with this, whoever finishes last frees it.
    /// </summary>
    internal sealed class LastUserCleanup
    {
        private readonly Action cleanup;
        private int users = 1;

        /// <summary>The creator is the first user.</summary>
        internal LastUserCleanup(Action cleanup)
        {
            this.cleanup = cleanup;
        }

        internal void AddUser() => Interlocked.Increment(ref users);

        internal void Release()
        {
            if (Interlocked.Decrement(ref users) == 0)
            {
                cleanup();
            }
        }
    }
}
