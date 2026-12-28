using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using ModernFlyouts.Core.Utilities;

namespace ModernFlyouts.WinUI
{
    /// <summary>
    /// A second process of this executable that waits for the app to end and starts it again
    /// after a crash. Windows Error Reporting is also asked to do that, but it didn't always.
    /// It ends together with the app, except for the moment it needs for the restart.
    /// </summary>
    internal static class Watchdog
    {
        private const string WatchArg = "--watch";

        /// <summary>Followed by the number of quick crashes in a row so far.</summary>
        public const string RestartedArg = "--restarted-by-watchdog";

        private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);

        private const uint SYNCHRONIZE = 0x00100000;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint INFINITE = 0xFFFFFFFF;
        private const uint WAIT_OBJECT_0 = 0;
        private const int SM_SHUTTINGDOWN = 0x2000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        private static Process? s_process;

        /// <summary>Starts the watchdog for the current process.</summary>
        public static void Start()
        {
            try
            {
                s_process = Launch(WatchArg, Environment.ProcessId, QuickCrashesFromCommandLine());
                AppLog.Write($"watchdog started: pid {s_process?.Id}");
            }
            catch (Exception ex)
            {
                AppLog.Write($"watchdog start failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Ends the watchdog before a deliberate exit: WinUI sometimes crashes while it shuts down,
        /// and the app must not come back then.
        /// </summary>
        public static void Stop()
        {
            try
            {
                s_process?.Kill();
                s_process?.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"watchdog stop failed: {ex.Message}"); // most likely it had already ended
            }

            s_process = null;
        }

        /// <summary>Runs as the watchdog when the command line asks for it. Returns when the app has ended.</summary>
        public static bool TryRun(string[] args)
        {
            if (args.Length != 3 || args[0] != WatchArg)
            {
                return false;
            }

            try
            {
                Watch(
                    int.Parse(args[1], CultureInfo.InvariantCulture),
                    int.Parse(args[2], CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                AppLog.Write($"watchdog failed: {ex.Message}");
            }

            return true;
        }

        private static void Watch(int processId, int quickCrashes)
        {
            // Not closed: the handle lives as long as this process, and keeps the id from being reused.
            IntPtr app = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (app == IntPtr.Zero)
            {
                AppLog.Write($"watchdog: cannot open pid {processId}, error {Marshal.GetLastWin32Error()}");
                return;
            }

            if (WaitForSingleObject(app, INFINITE) != WAIT_OBJECT_0
                || !GetExitCodeProcess(app, out uint exitCode)
                || !GetProcessTimes(app, out long created, out long ended, out _, out _))
            {
                AppLog.Write($"watchdog: waiting for pid {processId} failed, error {Marshal.GetLastWin32Error()}");
                return;
            }

            if (!CrashRestartPolicy.IsCrash(exitCode))
            {
                AppLog.Write($"watchdog: pid {processId} exited with 0x{exitCode:X8}");
                return;
            }

            quickCrashes = CrashRestartPolicy.CountQuickCrashes(quickCrashes, TimeSpan.FromTicks(ended - created));
            if (!CrashRestartPolicy.ShouldRestart(exitCode, quickCrashes))
            {
                AppLog.Write($"watchdog: pid {processId} crashed with 0x{exitCode:X8}; giving up after {quickCrashes} quick crashes");
                return;
            }

            AppLog.Write($"watchdog: pid {processId} crashed with 0x{exitCode:X8}, restarting");
            Thread.Sleep(RestartDelay);

            if (GetSystemMetrics(SM_SHUTTINGDOWN) != 0)
            {
                return;
            }

            // If Windows Error Reporting was faster, this second instance exits by itself.
            using var process = Launch(RestartedArg, quickCrashes);
        }

        private static Process? Launch(params object[] args)
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            foreach (object arg in args)
            {
                info.ArgumentList.Add(Convert.ToString(arg, CultureInfo.InvariantCulture)!);
            }

            return Process.Start(info);
        }

        private static int QuickCrashesFromCommandLine()
        {
            string[] args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, RestartedArg);
            return index > 0 && index + 1 < args.Length
                && int.TryParse(args[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                ? count
                : 0;
        }
    }
}
