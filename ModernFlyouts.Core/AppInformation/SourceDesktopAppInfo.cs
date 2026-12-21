using ModernFlyouts.Core.Interop;
using ModernFlyouts.Core.Utilities;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using static ModernFlyouts.Core.Interop.NativeMethods;

namespace ModernFlyouts.Core.AppInformation
{
    internal class SourceDesktopAppInfo : SourceAppInfo
    {
        public SourceDesktopAppInfo(SourceAppInfoData data)
        {
            Data = data;
        }

        public override event EventHandler InfoFetched;

        private Process sourceProcess;

        public override void Activate()
        {
            if (sourceProcess == null)
                return;

            IntPtr hWnd = IsWindow(Data.MainWindowHandle)
                ? Data.MainWindowHandle : sourceProcess.MainWindowHandle;

            ActivateWindow(hWnd);
        }

        // Icon and name per executable (AUMID "app.exe"), so a player that comes back does not
        // open its main module and extract the icon again.
        private static readonly PlayerIconCache iconCache = new();

        public override async void FetchInfosAsync()
        {
            await Task.Run(() =>
            {
                Process process = null;
                try
                {
                    if (Data.DataType == SourceAppInfoDataType.FromAppUserModelId)
                    {
                        // Browsers run many processes with this name: keep the first, release the rest
                        // right away instead of leaving them to the finalizer.
                        var processes = Process.GetProcessesByName(Data.AppUserModelId[..^4]);
                        for (int i = 0; i < processes.Length; i++)
                        {
                            if (i == 0)
                                process = processes[i];
                            else
                                processes[i].Dispose();
                        }
                    }
                    else if (Data.DataType == SourceAppInfoDataType.FromProcessId)
                    {
                        process = Process.GetProcessById((int)Data.ProcessId);
                    }
                }
                catch { }

                sourceProcess = process;
                if (process == null)
                    return;

                string cacheKey = Data.DataType == SourceAppInfoDataType.FromAppUserModelId ? Data.AppUserModelId : null;
                if (cacheKey != null && iconCache.TryGet(cacheKey, out var cached))
                {
                    DisplayName = cached.DisplayName;
                    LogoStream = cached.CreateStream();
                    return;
                }

                string path = null;
                try
                {
                    // MainModule creates a ProcessModule each time it is read: read it once.
                    using var module = process.MainModule;
                    path = module?.FileName;
                }
                catch { }

                if (!string.IsNullOrEmpty(path))
                {
                    try
                    {
                        DisplayName = FileVersionInfo.GetVersionInfo(path).FileDescription;
                    }
                    catch { }
                }

                MemoryStream memoryStream = new();
                try
                {
                    using var icon = new IconExtractor(path).GetIcon(0);
                    using var bitmap = icon.ToBitmap();
                    bitmap.Save(memoryStream, ImageFormat.Png);
                }
                catch
                {
                    memoryStream.SetLength(0);
                    using Bitmap blank = new(16, 16);
                    blank.Save(memoryStream, ImageFormat.Png);
                }
                memoryStream.Seek(0, SeekOrigin.Begin);
                LogoStream = memoryStream;

                if (cacheKey != null && !string.IsNullOrEmpty(path))
                {
                    iconCache.Store(cacheKey, DisplayName, memoryStream);
                }
            });

            InfoFetched?.Invoke(this, null);
        }

        protected override void Disconnect()
        {
            base.Disconnect();

            sourceProcess?.Dispose();
            sourceProcess = null;
        }

        #region Window activation things

        internal static void ActivateWindow(IntPtr hWnd)
        {
            if (hWnd != IntPtr.Zero)
            {
                if (GetWindowSizeState(hWnd) == WindowSizeState.Minimized)
                {
                    ShowWindowAsync(hWnd, ShowWindowCommands.Restore);
                }

                SetForegroundWindow(hWnd);
                FlashWindow(hWnd, true);
            }
        }

        private static WindowSizeState GetWindowSizeState(IntPtr hWnd)
        {
            GetWindowPlacement(hWnd, out WINDOWPLACEMENT placement);

            return placement.ShowCmd switch
            {
                ShowWindowCommands.Normal => WindowSizeState.Normal,
                ShowWindowCommands.Minimize or ShowWindowCommands.ShowMinimized => WindowSizeState.Minimized,
                ShowWindowCommands.Maximize => WindowSizeState.Maximized,
                _ => WindowSizeState.Unknown,
            };
        }

        private enum WindowSizeState
        {
            Normal,
            Minimized,
            Maximized,
            Unknown,
        }

        #endregion
    }
}
