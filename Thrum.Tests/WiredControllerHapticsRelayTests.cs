using DS4Windows;
using NAudio.Wave;

namespace DS4WindowsTests
{
    [TestClass]
    public class WiredControllerHapticsRelayTests
    {
        private static readonly WaveFormat FourFloat =
            WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);

        private static byte[] Floats(params float[] samples)
        {
            byte[] bytes = new byte[samples.Length * sizeof(float)];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            return bytes;
        }

        private static float[] ToFloats(byte[] bytes)
        {
            float[] samples = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
            return samples;
        }

        [TestMethod]
        public void HapticsChannelsReachTheSameChannelsOfTheController()
        {
            byte[] captured = Floats(
                0.2f, 0.4f, 0.5f, -0.25f,
                0.0f, 0.0f, -0.75f, 0.125f);
            byte[] output = new byte[captured.Length];

            float peak = WiredControllerFrameMapper.Write(captured, FourFloat,
                2, output, FourFloat, speakerVolume: 0.5f, relayHaptics: true);

            // The speaker is channel 2 and follows the volume; the haptics
            // do not.
            CollectionAssert.AreEqual(new[]
            {
                0.0f, 0.15f, 0.5f, -0.25f,
                0.0f, 0.0f, -0.75f, 0.125f,
            }, ToFloats(output).Select(value =>
                MathF.Round(value, 4)).ToArray());
            Assert.AreEqual(0.75f, peak);
        }

        [TestMethod]
        public void HapticsSurviveASilencedSpeaker()
        {
            byte[] captured = Floats(1.0f, 1.0f, 0.5f, 0.5f);
            byte[] output = new byte[captured.Length];
            WiredControllerFrameMapper.Write(captured, FourFloat, 1, output,
                FourFloat, speakerVolume: 0.0f, relayHaptics: true);
            CollectionAssert.AreEqual(new[] { 0.0f, 0.0f, 0.5f, 0.5f },
                ToFloats(output));
        }

        [TestMethod]
        public void WithoutARelayTheHapticsChannelsStaySilent()
        {
            byte[] captured = Floats(0.2f, 0.4f, 0.5f, 0.5f);
            byte[] output = new byte[captured.Length];
            output[^1] = 0x3F; // left over from the previous block
            float peak = WiredControllerFrameMapper.Write(captured, FourFloat,
                1, output, FourFloat, speakerVolume: 1.0f, relayHaptics: false);
            float[] written = ToFloats(output);
            Assert.AreEqual(0.0f, written[2]);
            Assert.AreEqual(0.0f, written[3]);
            Assert.AreEqual(0.0f, peak);
        }

        [TestMethod]
        public void SixteenBitEndpointsAreRelayedToo()
        {
            WaveFormat format = new WaveFormat(48000, 16, 4);
            short[] samples = { 0, 0, 16384, -16384 };
            byte[] captured = new byte[8];
            Buffer.BlockCopy(samples, 0, captured, 0, 8);
            byte[] output = new byte[16];
            WiredControllerFrameMapper.Write(captured, format, 1, output,
                FourFloat, speakerVolume: 1.0f, relayHaptics: true);
            Assert.AreEqual(0.5f, ToFloats(output)[2]);
            Assert.AreEqual(-0.5f, ToFloats(output)[3]);
        }

        [TestMethod]
        public void ABadSampleIsRelayedAsSilence()
        {
            byte[] captured = Floats(float.NaN, float.NaN, float.NaN, 0.5f);
            byte[] output = new byte[captured.Length];
            Assert.AreEqual(0.5f, WiredControllerFrameMapper.Write(captured,
                FourFloat, 1, output, FourFloat, speakerVolume: 1.0f,
                relayHaptics: true));
            CollectionAssert.AreEqual(new[] { 0.0f, 0.0f, 0.0f, 0.5f },
                ToFloats(output));
        }

        [DataTestMethod]
        [DataRow(true, true, 4, 4, true)]
        // The relay needs a game that drives haptics...
        [DataRow(false, true, 4, 4, false)]
        // ...the virtual controller as the source: channels 3 and 4 of a
        // surround device are not haptics...
        [DataRow(true, false, 8, 4, false)]
        // ...and channels 3 and 4 on both sides.
        [DataRow(true, true, 2, 4, false)]
        [DataRow(true, true, 4, 2, false)]
        public void RelayNeedsHapticsChannelsOnBothSides(bool requested,
            bool sourceIsVirtual, int captureChannels, int outputChannels,
            bool expected)
        {
            Assert.AreEqual(expected, WiredControllerFrameMapper.CanRelayHaptics(
                requested, sourceIsVirtual, captureChannels, outputChannels));
        }

        [DataTestMethod]
        // Bluetooth: as before, native haptics always switch it off.
        [DataRow(true, false, false, true)]
        [DataRow(true, false, true, true)]
        // Wired: only while the relay carries the game's haptics.
        [DataRow(true, true, false, false)]
        [DataRow(true, true, true, true)]
        [DataRow(false, true, true, false)]
        [DataRow(false, false, false, false)]
        public void AudioHapticsYieldsOnlyToHapticsThatArrive(bool nativePath,
            bool wired, bool relayCarriesHaptics, bool expected)
        {
            Assert.AreEqual(expected,
                ControllerRuntimeStatusPolicy.ShouldSuspendAudioHaptics(
                    nativePath, wired, relayCarriesHaptics));
        }

        [TestMethod]
        public void ActuatorsAreHeldForHapticsAndGivenBackInSilence()
        {
            int held = 0;
            int acquired = 0;
            HapticsOwnershipHold hold = new HapticsOwnershipHold(() =>
            {
                held++;
                acquired++;
                return new Lease(() => held--);
            });

            hold.Update(0.0f, 0);
            Assert.AreEqual(0, held, "Silence switched rumble off.");

            hold.Update(0.5f, 100);
            hold.Update(0.5f, 110);
            Assert.AreEqual(1, held);
            Assert.AreEqual(1, acquired, "Every block took another lease.");

            hold.Update(0.0f, 2000);
            Assert.AreEqual(1, held, "A short pause gave the actuators up.");

            // A silent source sends no blocks; the timer ends the hold.
            hold.ReleaseIfIdle(2110);
            Assert.AreEqual(0, held, "Rumble stayed off after the haptics.");

            hold.Update(0.5f, 3000);
            hold.Release();
            hold.Release();
            Assert.AreEqual(0, held);
        }

        private sealed class Lease : IDisposable
        {
            private readonly Action release;
            public Lease(Action release) => this.release = release;
            public void Dispose() => release();
        }
    }
}
