using System;

namespace DS4Windows
{
    /// <summary>
    /// Finds audio that waits in a capture buffer for no reason. After a stall
    /// (a slow Bluetooth write, a busy PC) the reader goes on at normal speed,
    /// so whatever piled up stays as extra delay until the audio stops.
    ///
    /// <para>The level right now says little, because Windows delivers about
    /// 50 ms at a time. The lowest level over a few seconds is what is never
    /// used, so only that is dropped and normal playback cannot run dry.</para>
    /// </summary>
    internal sealed class CaptureBacklogTrimmer
    {
        internal const int WindowMilliseconds = 2000;
        internal const int AllowedMilliseconds = 40;
        internal const int KeepMilliseconds = 20;

        private long windowStart = -1;
        private int lowestBytes = int.MaxValue;

        /// <summary>
        /// Call before every read with the level at that moment. Returns how
        /// many bytes to discard: whole frames, usually 0.
        /// </summary>
        internal int Observe(long nowMilliseconds, int bufferedBytes,
            int bytesPerSecond, int blockAlign)
        {
            if (windowStart < 0)
            {
                windowStart = nowMilliseconds;
            }

            lowestBytes = Math.Min(lowestBytes, bufferedBytes);
            if (nowMilliseconds - windowStart < WindowMilliseconds)
            {
                return 0;
            }

            int lowest = lowestBytes;
            windowStart = nowMilliseconds;
            lowestBytes = int.MaxValue;
            if (blockAlign <= 0 ||
                lowest <= (long)bytesPerSecond * AllowedMilliseconds / 1000)
            {
                return 0;
            }

            int excess = lowest - (int)((long)bytesPerSecond *
                KeepMilliseconds / 1000);
            return Math.Max(0, excess - excess % blockAlign);
        }
    }
}
