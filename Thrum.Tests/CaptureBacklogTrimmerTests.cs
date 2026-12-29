using DS4Windows;

namespace DS4WindowsTests
{
    [TestClass]
    public class CaptureBacklogTrimmerTests
    {
        private const int BytesPerSecond = 48000 * 8;
        private const int BlockAlign = 8;

        private static int Bytes(double milliseconds) =>
            (int)(BytesPerSecond * milliseconds / 1000) / BlockAlign *
                BlockAlign;

        /// <summary>
        /// Windows adds 50 ms at a time and the reader takes 16 ms every
        /// 16 ms. Returns the lowest level in the last two seconds and how
        /// often the reader ran dry.
        /// </summary>
        private static (double Lowest, int Dry, int Trims) Play(
            double startMilliseconds, int seconds)
        {
            CaptureBacklogTrimmer trimmer = new CaptureBacklogTrimmer();
            int level = Bytes(startMilliseconds);
            int tick = Bytes(16);
            int dry = 0;
            int trims = 0;
            int lowest = int.MaxValue;
            for (int now = 0; now < seconds * 1000; now += 16)
            {
                if (now / 48 != (now - 16) / 48 && now > 0)
                {
                    level += Bytes(48);
                }

                int discard = trimmer.Observe(now, level, BytesPerSecond,
                    BlockAlign);
                Assert.AreEqual(0, discard % BlockAlign,
                    "A torn frame swaps the channels.");
                Assert.IsTrue(discard >= 0 && discard <= level);
                trims += discard > 0 ? 1 : 0;
                level -= discard;
                if (now >= (seconds - 2) * 1000)
                {
                    lowest = Math.Min(lowest, level);
                }

                dry += level < tick ? 1 : 0;
                level = Math.Max(0, level - tick);
            }

            return (lowest * 1000.0 / BytesPerSecond, dry, trims);
        }

        [TestMethod]
        public void ABacklogAfterAStallIsPlayedOff()
        {
            (double lowest, int dry, _) = Play(220, 10);
            Assert.IsTrue(lowest <= CaptureBacklogTrimmer.AllowedMilliseconds,
                $"{lowest:0} ms of old audio stayed in front of new audio.");
            Assert.AreEqual(0, dry, "Trimming made the speaker run dry.");
        }

        [TestMethod]
        public void NormalPlaybackIsNotTouched()
        {
            // 64 ms is the reserve the stream starts with.
            (_, int dry, int trims) = Play(64, 30);
            Assert.AreEqual(0, trims);
            Assert.AreEqual(0, dry);
        }
    }
}
