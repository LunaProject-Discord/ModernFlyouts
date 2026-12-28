using System;

namespace ModernFlyouts.Core.Utilities
{
    /// <summary>
    /// Decides whether the watchdog starts the app again after its process ended.
    /// </summary>
    public static class CrashRestartPolicy
    {
        /// <summary>A crash sooner than this after the start counts as a quick crash.</summary>
        public static readonly TimeSpan QuickCrashUptime = TimeSpan.FromSeconds(60);

        /// <summary>After this many quick crashes in a row the app stays closed.</summary>
        public const int MaxQuickCrashes = 3;

        /// <summary>
        /// Crashes end a process with an error status: an NTSTATUS such as 0xC0000005, or a .NET
        /// code such as 0xE0434352 and 0x80131506. A normal exit is 0, Task Manager uses 1, and
        /// Process.Kill / Stop-Process use -1; the app must stay closed after those.
        /// </summary>
        public static bool IsCrash(uint exitCode) => exitCode >= 0x80000000 && exitCode != 0xFFFFFFFF;

        /// <summary>The number of quick crashes in a row, including the one that just happened.</summary>
        public static int CountQuickCrashes(int previous, TimeSpan uptime) =>
            uptime < QuickCrashUptime ? Math.Max(previous, 0) + 1 : 0;

        public static bool ShouldRestart(uint exitCode, int quickCrashes) =>
            IsCrash(exitCode) && quickCrashes < MaxQuickCrashes;
    }
}
