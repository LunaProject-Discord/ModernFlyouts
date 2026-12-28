using System;

namespace ModernFlyouts.WinUI
{
    /// <summary>
    /// Entry point. The same executable also runs as the watchdog, which must not load WinUI:
    /// it stays small and is unaffected by whatever crashes the app.
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            if (Watchdog.TryRun(args))
            {
                return;
            }

            XamlGeneratedProgram.XamlGeneratedMain();
        }
    }
}
