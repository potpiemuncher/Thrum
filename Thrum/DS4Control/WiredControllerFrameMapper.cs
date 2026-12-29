using NAudio.Wave;
using System;

namespace DS4Windows
{
    /// <summary>
    /// Writes captured audio into a wired DualSense's audio endpoint. The
    /// controller has four channels: 1 and 2 are the headset and speaker, 3
    /// and 4 drive the left and right haptic actuators.
    /// </summary>
    internal static class WiredControllerFrameMapper
    {
        internal const int HapticsChannels = 4;
        /// <summary>Below this the haptics channels count as silent (about
        /// -66 dB). A virtual controller nothing plays to gives exact zeros.</summary>
        internal const float HapticsSilenceThreshold = 0.0005f;

        /// <summary>
        /// True when channels 3 and 4 of the source are the game's haptics and
        /// the controller can take them. Channels 3 and 4 of any other device
        /// are the centre and bass or the rear speakers of a surround mix.
        /// </summary>
        internal static bool CanRelayHaptics(bool requested,
            bool sourceIsVirtualController, int captureChannels,
            int outputChannels) =>
            requested && sourceIsVirtualController &&
            captureChannels >= HapticsChannels &&
            outputChannels >= HapticsChannels;

        /// <summary>
        /// Fills <paramref name="output"/> and returns the peak of the relayed
        /// haptics, 0 when none are relayed. The speaker volume does not apply
        /// to haptics.
        /// </summary>
        /// <param name="outputSampleFormat">The endpoint's format in its
        /// standard form (AsStandardWaveFormat).</param>
        internal static float Write(byte[] captured, WaveFormat captureFormat,
            int frames, byte[] output, WaveFormat outputSampleFormat,
            float speakerVolume, bool relayHaptics)
        {
            int captureSample = BytesPerSample(captureFormat);
            int outputSample = BytesPerSample(outputSampleFormat);
            int speakerChannel = outputSampleFormat.Channels >= 4 ? 1 : 0;
            float hapticsPeak = 0.0f;
            Array.Clear(output, 0, frames * outputSampleFormat.BlockAlign);

            for (int frame = 0; frame < frames; frame++)
            {
                int captureOffset = frame * captureFormat.BlockAlign;
                int outputOffset = frame * outputSampleFormat.BlockAlign;
                float left = ReadSample(captured, captureOffset, captureFormat);
                float right = captureFormat.Channels > 1 ?
                    ReadSample(captured, captureOffset + captureSample,
                        captureFormat) : left;
                float mono = Math.Clamp((left + right) * 0.5f * speakerVolume,
                    -1.0f, 1.0f);
                WriteSample(output, outputOffset + speakerChannel * outputSample,
                    outputSampleFormat, mono);

                if (!relayHaptics)
                {
                    continue;
                }

                float hapticLeft = ReadSample(captured,
                    captureOffset + captureSample * 2, captureFormat);
                float hapticRight = ReadSample(captured,
                    captureOffset + captureSample * 3, captureFormat);
                WriteSample(output, outputOffset + outputSample * 2,
                    outputSampleFormat, hapticLeft);
                WriteSample(output, outputOffset + outputSample * 3,
                    outputSampleFormat, hapticRight);
                hapticsPeak = Math.Max(hapticsPeak, Math.Max(
                    Math.Abs(hapticLeft), Math.Abs(hapticRight)));
            }

            return hapticsPeak;
        }

        private static int BytesPerSample(WaveFormat format)
        {
            return Math.Max(1, format.BitsPerSample / 8);
        }

        internal static float ReadSample(byte[] buffer, int offset, WaveFormat format)
        {
            if (offset < 0 || offset + BytesPerSample(format) > buffer.Length)
            {
                return 0.0f;
            }

            if (format.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                if (format.BitsPerSample == 32)
                {
                    return Math.Clamp(AudioSampleGuard.FiniteOrZero(
                        BitConverter.ToSingle(buffer, offset)), -1.0f, 1.0f);
                }

                if (format.BitsPerSample == 64)
                {
                    return Math.Clamp(AudioSampleGuard.FiniteOrZero(
                        (float)BitConverter.ToDouble(buffer, offset)), -1.0f, 1.0f);
                }
            }

            if (format.Encoding != WaveFormatEncoding.Pcm)
            {
                return 0.0f;
            }

            return format.BitsPerSample switch
            {
                16 => BitConverter.ToInt16(buffer, offset) / 32768.0f,
                24 => ReadInt24(buffer, offset) / 8388608.0f,
                32 => BitConverter.ToInt32(buffer, offset) / 2147483648.0f,
                _ => 0.0f,
            };
        }

        private static int ReadInt24(byte[] buffer, int offset)
        {
            int sample = buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16);
            if ((sample & 0x800000) != 0)
            {
                sample |= unchecked((int)0xFF000000);
            }

            return sample;
        }

        private static void WriteSample(byte[] buffer, int offset, WaveFormat format, float value)
        {
            if (offset < 0 || offset + BytesPerSample(format) > buffer.Length)
            {
                return;
            }

            value = Math.Clamp(value, -1.0f, 1.0f);
            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
            {
                BitConverter.TryWriteBytes(buffer.AsSpan(offset, sizeof(float)), value);
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16)
            {
                short sample = (short)Math.Clamp(value * short.MaxValue, (float)short.MinValue, short.MaxValue);
                BitConverter.TryWriteBytes(buffer.AsSpan(offset, sizeof(short)), sample);
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 24)
            {
                int sample = (int)Math.Clamp(value * 8388607.0f, -8388608.0f, 8388607.0f);
                buffer[offset] = (byte)(sample & 0xFF);
                buffer[offset + 1] = (byte)((sample >> 8) & 0xFF);
                buffer[offset + 2] = (byte)((sample >> 16) & 0xFF);
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 32)
            {
                int sample = (int)Math.Clamp(value * int.MaxValue, (float)int.MinValue, int.MaxValue);
                BitConverter.TryWriteBytes(buffer.AsSpan(offset, sizeof(int)), sample);
            }
        }
    }

    /// <summary>
    /// Holds the controller's actuators for relayed haptics only while there
    /// are any. The hold switches ordinary rumble off, so keeping it for the
    /// whole session would silence games that use rumble alone.
    /// </summary>
    internal sealed class HapticsOwnershipHold
    {
        internal const long HoldMilliseconds = 2000;

        private readonly Func<IDisposable> acquire;
        private IDisposable lease;
        private long lastSignal;

        internal HapticsOwnershipHold(Func<IDisposable> acquire)
        {
            this.acquire = acquire;
        }

        internal bool Held => lease != null;

        /// <summary>Call for every relayed block, before it is played.</summary>
        internal void Update(float peak, long nowMilliseconds)
        {
            if (peak > WiredControllerFrameMapper.HapticsSilenceThreshold)
            {
                lastSignal = nowMilliseconds;
                lease ??= acquire();
                return;
            }

            ReleaseIfIdle(nowMilliseconds);
        }

        /// <summary>Call from a timer too: a silent source sends no blocks.</summary>
        internal void ReleaseIfIdle(long nowMilliseconds)
        {
            if (lease != null && nowMilliseconds - lastSignal >= HoldMilliseconds)
            {
                Release();
            }
        }

        internal void Release()
        {
            IDisposable held = lease;
            lease = null;
            held?.Dispose();
        }
    }
}
