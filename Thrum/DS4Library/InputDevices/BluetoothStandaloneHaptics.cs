using System;

namespace DS4Windows
{
    /// <summary>
    /// Follows the haptics frames Thrum makes itself from audio and sends over
    /// Bluetooth. Haptics a game plays through the virtual DualSense are not
    /// counted: that game sends its own controller state.
    /// </summary>
    internal sealed class BluetoothStandaloneHapticsLane
    {
        /// <summary>Frames follow each other every 10.7 ms, and a slow write
        /// takes up to 30 ms. After this long without one, no next frame can
        /// be counted on to carry a state change.</summary>
        internal const int SendingMilliseconds = 60;

        /// <summary>Rumble stays off this long after the last frame that was
        /// not silent, so a short pause in the music does not switch the
        /// controller's mode back and forth.</summary>
        internal const int HoldMilliseconds = 2000;

        private readonly object sync = new object();
        private long lastFrame = -1;
        private long lastSignal = -1;
        private long carriedStateVersion = -1;

        /// <summary>Call before the frame goes out, so that the first frame
        /// already carries the haptics mode.</summary>
        internal void SignalAt(long now)
        {
            lock (sync)
            {
                lastSignal = now;
            }
        }

        internal void FrameSent(long now, long stateVersion)
        {
            lock (sync)
            {
                lastFrame = now;
                carriedStateVersion = Math.Max(carriedStateVersion,
                    stateVersion);
            }
        }

        internal bool OwnsActuators(long now)
        {
            lock (sync)
            {
                return lastSignal >= 0 && now - lastSignal <= HoldMilliseconds;
            }
        }

        internal bool IsSending(long now)
        {
            lock (sync)
            {
                return lastFrame >= 0 && now - lastFrame <= SendingMilliseconds;
            }
        }

        internal bool HasCarried(long stateVersion)
        {
            lock (sync)
            {
                return carriedStateVersion >= stateVersion;
            }
        }

        internal void Release()
        {
            lock (sync)
            {
                lastFrame = -1;
                lastSignal = -1;
            }
        }
    }

    /// <summary>
    /// The controller state that goes out with haptics made from audio.
    ///
    /// <para>The controller plays the haptics block only while it is not
    /// emulating rumble. The frame confirmed on a real controller
    /// (docs/dev/bt-haptics-attenuation.md) has flag 0x01 of the first byte
    /// set, 0x02 clear, and the improved-rumble bit set. A profile in rumble
    /// mode sends 0x02 set, and then there is no vibration. So the three mode
    /// bits always come from the confirmed frame. Lightbar, player LEDs,
    /// triggers, volumes and microphone come from the profile or the game.
    /// </para>
    /// </summary>
    internal static class BluetoothStandaloneHapticsState
    {
        private const byte EnableRumbleEmulation = 0x01;
        private const byte UseRumbleNotHaptics = 0x02;
        private const byte ImprovedRumbleEmulation = 0x04;
        private const int Flags0 = 0;
        private const int Flags1 = 1;
        private const int MotorRight = 2;
        private const int MotorLeft = 3;
        private const int Flags2 = 38;

        /// <summary>
        /// Puts <paramref name="state"/> in haptics mode. A setting the state
        /// leaves alone (its flag is clear) keeps the confirmed frame's value.
        /// </summary>
        internal static void Apply(byte[] state, byte[] confirmedState)
        {
            state[Flags0] = (byte)((state[Flags0] & ~UseRumbleNotHaptics) |
                EnableRumbleEmulation);
            state[MotorRight] = 0;
            state[MotorLeft] = 0;
            state[Flags2] |= ImprovedRumbleEmulation;

            FillIfUnset(state, confirmedState, Flags0, 0x10, 4);  // headphone volume
            FillIfUnset(state, confirmedState, Flags0, 0x20, 5);  // speaker volume
            FillIfUnset(state, confirmedState, Flags0, 0x80, 7);  // audio routing
            FillIfUnset(state, confirmedState, Flags1, 0x02, 9);  // power save and mutes
            FillIfUnset(state, confirmedState, Flags1, 0x20, 39); // haptics low-pass filter
            FillIfUnset(state, confirmedState, Flags1, 0x80, 37); // speaker gain
            // Not the microphone volume (0x40): the confirmed value of 0xFF
            // overdrives the microphone.
        }

        private static void FillIfUnset(byte[] state, byte[] confirmedState,
            int flags, byte flag, int value)
        {
            if ((state[flags] & flag) == 0)
            {
                state[flags] |= flag;
                state[value] = confirmedState[value];
            }
        }
    }
}
