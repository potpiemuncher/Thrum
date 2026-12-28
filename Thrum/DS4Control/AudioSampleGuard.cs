namespace DS4Windows
{
    /// <summary>
    /// Math.Clamp lets NaN through, and one NaN stays in a filter or an
    /// envelope for good: every later sample is then NaN as well, and casting
    /// it to an integer gives a constant or a full-scale value. Audio read
    /// from Windows goes through here first.
    /// </summary>
    internal static class AudioSampleGuard
    {
        internal static float FiniteOrZero(float sample) =>
            float.IsFinite(sample) ? sample : 0.0f;
    }
}
