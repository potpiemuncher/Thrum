/*
Thrum
Copyright (C) 2026  Thrum contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using System;

namespace DS4WindowsTests;

/// <summary>Shared by the tests that prove a hot path allocates nothing.</summary>
internal static class HotPathAllocation
{
    /// <summary>
    /// The bytes one round allocates on this thread, as the least of up to five
    /// rounds. The runtime adds to that counter for its own reasons, once at a
    /// time: its table of type checks grows to 98,352 bytes on whichever thread
    /// fills it, and a background collection can count the unused rest of the
    /// thread's buffer. An allocation in the code under test is in every round.
    /// </summary>
    internal static long PerRound(Action round)
    {
        long least = long.MaxValue;
        for (int attempt = 0; attempt < 5 && least > 0; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            round();
            least = Math.Min(least,
                GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return least;
    }
}
