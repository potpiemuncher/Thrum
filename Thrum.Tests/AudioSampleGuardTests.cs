using DS4Windows;
using DS4Windows.InputDevices;
using NAudio.Wave;

namespace DS4WindowsTests
{
    [TestClass]
    public class AudioSampleGuardTests
    {
        private static AudioHapticsProcessor CreateProcessor() =>
            new AudioHapticsProcessor(new AudioHapticsProfileSettings
            {
                GainPercent = 100,
            }, 48000);

        private static float Loudest(AudioHapticsProcessor processor)
        {
            float loudest = 0;
            for (int sample = 0; sample < 24000; sample++)
            {
                float value = (float)Math.Sin(2.0 * Math.PI * 80.0 * sample /
                    48000.0) * 0.5f;
                processor.Process(value, value, out float left,
                    out float right);
                Assert.IsTrue(float.IsFinite(left) && float.IsFinite(right),
                    "The processor returned a sample that is not a number.");
                loudest = Math.Max(loudest, Math.Abs(left));
            }

            return loudest;
        }

        [DataTestMethod]
        [DataRow(float.NaN)]
        [DataRow(float.PositiveInfinity)]
        [DataRow(float.NegativeInfinity)]
        public void OneBadSampleDoesNotSilenceTheHapticsForGood(float bad)
        {
            AudioHapticsProcessor processor = CreateProcessor();
            processor.Process(bad, bad, out float left, out float right);
            Assert.IsTrue(float.IsFinite(left) && float.IsFinite(right));

            Assert.AreEqual(Loudest(CreateProcessor()), Loudest(processor),
                0.01f);
        }

        [TestMethod]
        public void ABadSampleQuantizesToSilence()
        {
            Assert.AreEqual((byte)0,
                AudioHapticsProcessor.Quantize(float.NaN));
            Assert.AreEqual((byte)0,
                AudioHapticsProcessor.Quantize(float.PositiveInfinity));
        }

        [TestMethod]
        public void ServiceReadsABadSampleAsSilence()
        {
            WaveFormat format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
            byte[] buffer = BitConverter.GetBytes(float.NaN);
            Assert.AreEqual(0.0f, AudioHapticsService.SlotRuntime.ReadSample(
                buffer, buffer.Length, 0, format));
        }

        [DataTestMethod]
        [DataRow(2)]
        [DataRow(6)]
        [DataRow(8)]
        public void StreamerDownmixTurnsABadSampleIntoSilence(int channels)
        {
            float[] frame = new float[channels];
            Array.Fill(frame, float.NaN);
            DualSenseHapticsStreamer.DownmixToStereo(frame, 0, channels,
                out float left, out float right);
            Assert.AreEqual(0.0f, left);
            Assert.AreEqual(0.0f, right);
        }
    }
}
