using System;
using System.IO;

namespace ModernFlyouts.WinUI
{
    /// <summary>The app's log file. Separate from <see cref="App"/> so the watchdog can log without loading WinUI.</summary>
    internal static class AppLog
    {
        private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "ModernFlyouts.WinUI.log");

        public static void Write(string message)
        {
            try
            {
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }
}
