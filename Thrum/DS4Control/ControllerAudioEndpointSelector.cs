using System;
using System.Collections.Generic;

namespace DS4Windows
{
    /// <summary>Where a controller audio endpoint sits in the USB tree.</summary>
    internal enum ControllerEndpointAncestry
    {
        /// <summary>Windows has not finished building the device's entry.</summary>
        Unresolved,
        /// <summary>A real controller on a USB port.</summary>
        Physical,
        /// <summary>A virtual controller attached through USB/IP.</summary>
        Usbip,
    }

    internal readonly struct ControllerEndpointCandidate
    {
        public ControllerEndpointCandidate(string id,
            ControllerAudioEndpointKind kind,
            ControllerEndpointAncestry ancestry, int usbipPort = -1,
            int score = 0)
        {
            Id = id ?? string.Empty;
            Kind = kind;
            Ancestry = ancestry;
            UsbipPort = usbipPort;
            Score = score;
        }

        public string Id { get; }
        public ControllerAudioEndpointKind Kind { get; }
        public ControllerEndpointAncestry Ancestry { get; }
        public int UsbipPort { get; }
        public int Score { get; }
    }

    /// <summary>
    /// Chooses which Windows audio endpoint is the controller in the user's
    /// hands and which one is Thrum's virtual controller. A wired DualSense
    /// and a virtual one look the same by name and by USB id, so playback used
    /// to land on the virtual pad and capture on the real one.
    /// </summary>
    internal static class ControllerAudioEndpointSelector
    {
        /// <summary>How long a missing endpoint is reported as starting before
        /// it is reported as unavailable. Retries go on after that.</summary>
        internal const long WaitingGraceMilliseconds = 60_000;
        private const int UnresolvedAcceptedAfterAttempts = 3;

        /// <summary>
        /// Index of the first unused physical endpoint, or -1. A USB/IP
        /// endpoint is never chosen. One whose place in the USB tree is not
        /// known yet is chosen only with <paramref name="allowUnresolved"/>.
        /// </summary>
        internal static int PickPhysical(
            IReadOnlyList<ControllerEndpointCandidate> candidates,
            ICollection<string> usedIds, bool allowUnresolved)
        {
            int unresolved = -1;
            for (int index = 0; index < candidates.Count; index++)
            {
                ControllerEndpointCandidate candidate = candidates[index];
                if (usedIds?.Contains(candidate.Id) == true)
                {
                    continue;
                }

                if (candidate.Ancestry == ControllerEndpointAncestry.Physical)
                {
                    return index;
                }

                if (candidate.Ancestry == ControllerEndpointAncestry.Unresolved &&
                    unresolved < 0)
                {
                    unresolved = index;
                }
            }

            return allowUnresolved ? unresolved : -1;
        }

        /// <summary>
        /// Index of the virtual controller's endpoint, or -1 to keep waiting.
        /// With a known USB/IP port only that virtual controller counts, so
        /// another pad's game audio is not taken while this one enumerates.
        /// </summary>
        internal static int PickVirtual(
            IReadOnlyList<ControllerEndpointCandidate> candidates,
            ControllerAudioEndpointKind kind, int usbipPort,
            string playbackEndpointId)
        {
            int best = -1;
            int bestRank = int.MinValue;
            for (int index = 0; index < candidates.Count; index++)
            {
                ControllerEndpointCandidate candidate = candidates[index];
                if (candidate.Ancestry == ControllerEndpointAncestry.Physical ||
                    string.Equals(candidate.Id, playbackEndpointId,
                        StringComparison.OrdinalIgnoreCase) ||
                    (kind != ControllerAudioEndpointKind.Any &&
                        candidate.Kind != kind &&
                        candidate.Kind != ControllerAudioEndpointKind.Any))
                {
                    continue;
                }

                bool usbip = candidate.Ancestry ==
                    ControllerEndpointAncestry.Usbip;
                bool exactPort = usbip && usbipPort >= 0 &&
                    candidate.UsbipPort == usbipPort;
                if (usbipPort >= 0 && !exactPort &&
                    (!usbip || candidate.UsbipPort >= 0))
                {
                    continue;
                }

                int rank = (exactPort ? 200_000 : usbip ? 100_000 : 0) +
                    candidate.Score;
                if (rank > bestRank)
                {
                    best = index;
                    bestRank = rank;
                }
            }

            return best;
        }

        /// <summary>
        /// Some drivers never report where an endpoint sits. After a few looks
        /// such an endpoint is accepted as the real controller, but not while
        /// a virtual controller exists that it could be.
        /// </summary>
        internal static bool AllowUnresolvedPhysical(int attempt,
            bool virtualControllerPresent) =>
            !virtualControllerPresent &&
            attempt >= UnresolvedAcceptedAfterAttempts;

        /// <summary>An endpoint appears within seconds of the controller, so
        /// look every second at first and rarely after a minute.</summary>
        internal static long RetryDelayMilliseconds(long waitedMilliseconds) =>
            waitedMilliseconds < WaitingGraceMilliseconds ? 1000 : 10_000;

        /// <summary>Lane state while an endpoint is missing.</summary>
        internal static ControllerRuntimeLaneState WaitingState(
            long waitedMilliseconds) =>
            waitedMilliseconds < WaitingGraceMilliseconds
                ? ControllerRuntimeLaneState.Starting
                : ControllerRuntimeLaneState.Unavailable;
    }
}
