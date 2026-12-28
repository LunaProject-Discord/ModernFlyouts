using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using ModernFlyouts.Core.Display;
using ModernFlyouts.Core.Interop;
using ModernFlyouts.Core.Threading;
using ModernFlyouts.Core.Utilities;
using ModernFlyouts.Properties;
using ModernFlyouts.WinUI.Audio;
using ModernFlyouts.WinUI.Interop;
using ModernFlyouts.WinUI.Media;
using ModernFlyouts.WinUI.Settings;

namespace ModernFlyouts.WinUI
{
    public partial class App : Application
    {
        private const string InstanceKey = "ModernFlyouts.WinUI";

        private const int VK_INSERT = 0x2D;
        private const int VK_CAPITAL = 0x14;
        private const int VK_NUMLOCK = 0x90;
        private const int VK_SCROLL = 0x91;

        private static readonly TimeSpan FallbackVolumeChangeWindow = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan FallbackVolumeChangeGrace = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan ShellTriggerWindow = TimeSpan.FromMilliseconds(1000);

        private VolumeService? _volume;
        private FlyoutWindow? _flyout;
        private SettingsWindow? _settingsWindow;
        private KeyboardHook? _keyboardHook;
        private MediaController? _media;

        /// <summary>The running media backend (settings pages list its apps).</summary>
        public static MediaController? Media => (Current as App)?._media;
        private WindowMessageHook? _messageHook;
        private ShellHook? _shellHook;
        private TrayIcon? _trayIcon;
        private TrayMenu? _trayMenu;
        private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
        private AirplaneModeWatcher? _airplaneModeWatcher;
        private int? _pressedLockKey;
        private long _lastShellTriggerTick;
        private Guid? _lastVirtualDesktopId;

        /// <summary>Command line Windows Error Reporting uses when it restarts the app after a crash.</summary>
        private const string RestartedAfterCrashArg = "--restarted";
        private const int RESTART_NO_REBOOT = 8;

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int virtualKey);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterApplicationRestart(string commandLine, int flags);

        [DllImport("kernel32.dll")]
        private static extern int UnregisterApplicationRestart();

        /// <summary>Crash dumps of the packaged app under its own local data folder (Windows 10 1709+).</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int WerRegisterAppLocalDump(string localAppDataRelativePath);

        private const string CrashDumpFolder = "CrashDumps";

        public App()
        {
            // Before any UI is created, so every string and WinUI control uses the chosen language.
            Localization.Apply();
            InitializeComponent();
            UnhandledException += (_, e) => Log($"Unhandled: {e.Exception}");
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"Fatal: {e.ExceptionObject}");
        }

        private static AppSettings S => AppSettings.Instance;

        protected override async void OnLaunched(LaunchActivatedEventArgs args)
        {
            // Single instance: a second launch asks the running instance to open its settings.
            var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);
            string[] commandLine = Environment.GetCommandLineArgs();
            bool restartedByWindows = Array.IndexOf(commandLine, RestartedAfterCrashArg) > 0;
            bool restartedByWatchdog = Array.IndexOf(commandLine, Watchdog.RestartedArg) > 0;
            if (!mainInstance.IsCurrent)
            {
                // Windows and the watchdog both restart a crashed app; the slower one just leaves.
                if (restartedByWindows || restartedByWatchdog)
                {
                    Log("already restarted, exiting");
                    Exit();
                    return;
                }

                await mainInstance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                Exit();
                return;
            }

            Log(restartedByWatchdog ? "launch (restarted after a crash by the watchdog)"
                : restartedByWindows ? "launch (restarted after a crash by Windows)"
                : "launch");

            // Restarts the app after a crash, so the flyouts don't silently disappear until the
            // next sign-in. Windows Error Reporting (below) does too, but not every time.
            Watchdog.Start();

            // Only works when the process ran for at least 60 s.
            int restartHr = RegisterApplicationRestart(RestartedAfterCrashArg, RESTART_NO_REBOOT);
            if (restartHr != 0)
            {
                Log($"restart registration failed: 0x{restartHr:X8}");
            }

            // The machine-wide WER LocalDumps setting did not leave a dump of the 1.0.3 crash, so
            // also ask WER to keep one in the package's own folder. Unpackaged (debug) runs fail here.
            try
            {
                int dumpHr = WerRegisterAppLocalDump(CrashDumpFolder);
                if (dumpHr != 0)
                {
                    Log($"local dump registration failed: 0x{dumpHr:X8}");
                }
            }
            catch (Exception ex)
            {
                Log($"local dump registration failed: {ex.Message}");
            }

            // Core marshals media/brightness updates to the UI thread through this.
            UiDispatcher.Initialize(SynchronizationContext.Current
                ?? throw new InvalidOperationException("No UI SynchronizationContext"));

            mainInstance.Activated += (_, _) => UiDispatcher.Post(ShowSettings);

            DisplayManager.Initialize();
            TryRun("brightness", BrightnessManager.Initialize);

            _volume = new VolumeService();
            _flyout = new FlyoutWindow(_volume);
            _flyout.SettingsRequested += ShowSettings;

            _media = new MediaController(() => _flyout.IsTimelineDisplayed);
#if DEBUG
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--demo-media") > 0)
            {
                _media.DemoSession = new DemoMediaSession();
            }
            else if (Array.IndexOf(Environment.GetCommandLineArgs(), "--demo-media-noseek") > 0)
            {
                _media.DemoSession = new DemoMediaSession(canSeek: false);
            }
#endif
            _flyout.AttachMedia(_media);
            StartMediaAsync();

            // Shell hook: volume/media/brightness keys from any device; display changes for DisplayManager.
            _messageHook = new WindowMessageHook(_flyout.Handle);
            _messageHook.MessageReceived += (msg, w, l) => DisplayManager.Instance?.OnWndProc(_flyout.Handle, msg, w, l);
            _shellHook = new ShellHook(_messageHook);
            _shellHook.VolumeKey += () => ShowFromShell(S.AudioModuleEnabled, _flyout.ShowVolume);
            _shellHook.MediaKey += () => ShowFromShell(S.AudioModuleEnabled, _flyout.ShowMedia);
            _shellHook.BrightnessKey += () => ShowFromShell(S.BrightnessModuleEnabled, _flyout.ShowBrightness);

            // Notification area icon (uses the same message hook).
            _trayIcon = new TrayIcon(_messageHook, "ModernFlyouts");
            _trayIcon.OpenSettingsRequested += ShowSettings;
            _trayMenu = new TrayMenu(Strings.SettingsItem, Strings.ExitItem);
            _trayMenu.SettingsRequested += ShowSettings;
            _trayMenu.ExitRequested += ExitApp;
            _trayIcon.ContextMenuRequested += _trayMenu.Show;
            UpdateTrayIconFile();
            _trayIcon.IsVisible = S.TrayIconEnabled;
            S.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AppSettings.TrayIconEnabled))
                {
                    UiDispatcher.Post(() => _trayIcon.IsVisible = S.TrayIconEnabled);
                }
                else if (e.PropertyName == nameof(AppSettings.UseColoredTrayIcon))
                {
                    UiDispatcher.Post(UpdateTrayIconFile);
                }
            };
            // The monochrome icon and the flyout (by default) follow the Windows mode.
            _uiSettings.ColorValuesChanged += (_, _) => UiDispatcher.Post(() =>
            {
                UpdateTrayIconFile();
                _flyout.ApplyTheme();
            });

            // Lock keys (the shell doesn't report them).
            _keyboardHook = new KeyboardHook();
            _keyboardHook.KeyDown += OnKeyDown;
            _keyboardHook.KeyUp += vk =>
            {
                if (_pressedLockKey == vk) _pressedLockKey = null;
            };

            _airplaneModeWatcher = new AirplaneModeWatcher();
            _airplaneModeWatcher.Changed += (_, e) => UiDispatcher.Post(() =>
            {
                if (CanShowOurFlyouts && S.AirplaneModeModuleEnabled)
                {
                    _flyout.ShowInfo(
                        e.IsEnabled ? "" : "", // Airplane / SignalBars
                        e.IsEnabled ? Strings.AirplaneModeOn : Strings.AirplaneModeOff);
                }
            });
            TryRun("airplane mode watcher", _airplaneModeWatcher.Start);

            // Hides the shell OSD; also covers triggers the shell hook doesn't report
            // (virtual desktop switcher, touchpad/headset volume). Re-hooks after explorer restarts.
            NativeFlyoutHandler.Instance = new NativeFlyoutHandler();
            NativeFlyoutHandler.Instance.Initialize();
            NativeFlyoutHandler.Instance.NativeFlyoutShown += (_, _) => OnNativeFlyoutShown();
            _lastVirtualDesktopId = VirtualDesktopManager.Instance.TryGetCurrentDesktop()?.Id;

            SyncRunAtStartupAsync();

            if (Environment.GetCommandLineArgs() is { Length: > 1 } cmd && cmd[1] == "--settings")
            {
                ShowSettings();
            }

            Log("ready");
#if DEBUG
            int pageArg = Array.IndexOf(Environment.GetCommandLineArgs(), "--settings-page");
            if (pageArg > 0 && pageArg + 1 < Environment.GetCommandLineArgs().Length)
            {
                ShowSettings();
                _settingsWindow!.SelectPage(Environment.GetCommandLineArgs()[pageArg + 1]);
            }

            // Crashes after 65 s (Windows only restarts apps that ran for 60 s or more), or after the
            // seconds in the variable, which restarted processes inherit and so crash as well.
            bool demoCrash = int.TryParse(Environment.GetEnvironmentVariable("MODERNFLYOUTS_DEMO_CRASH"), out int crashSeconds);
            if (demoCrash || Array.IndexOf(Environment.GetCommandLineArgs(), "--demo-crash") > 0)
            {
                new Thread(() =>
                {
                    Thread.Sleep(TimeSpan.FromSeconds(demoCrash ? crashSeconds : 65));
                    throw new InvalidOperationException("--demo-crash");
                }) { IsBackground = true }.Start();
            }

            // Same as the restart button for a new language.
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--demo-restart") > 0)
            {
                UiDispatcher.Post(RestartApp);
            }

            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--demo-desktop") > 0)
            {
                _flyout.ShowVirtualDesktop("Desktop 2", 1, 4);
            }
            else if (Array.IndexOf(Environment.GetCommandLineArgs(), "--demo-brightness") > 0)
            {
                // Brightness flyout; the icon steps through levels without changing the display.
                _flyout.ShowBrightness();
                double[] levels = { 0, 0.33, 0.66, 1 };
                for (int i = 0; i < levels.Length; i++)
                {
                    double level = levels[i];
                    _ = System.Threading.Tasks.Task.Delay(1500 + i * 1000).ContinueWith(_ =>
                        UiDispatcher.Post(() => { _flyout.ShowBrightness(); _flyout.PreviewBrightnessIconLevel(level); }));
                }
            }
            else if (Array.IndexOf(Environment.GetCommandLineArgs(), "--demo-traymenu") > 0)
            {
                // Where the notification area is: bottom right corner of the primary screen.
                var bounds = Microsoft.UI.Windowing.DisplayArea.Primary.OuterBounds;
                _trayMenu.Show(bounds.X + bounds.Width - 40, bounds.Y + bounds.Height - 20);
            }
#endif
        }

        private static bool CanShowOurFlyouts => S.DefaultFlyout == DefaultFlyout.ModernFlyouts;

        /// <summary>Shows the volume flyout so placement changes can be checked from the settings.</summary>
        private void UpdateTrayIconFile()
        {
            if (_trayIcon == null)
            {
                return;
            }

            if (S.UseColoredTrayIcon)
            {
                _trayIcon.IconFile = "Logo.ico";
                return;
            }

            _trayIcon.IconFile = WindowsTheme.IsLight ? "Logo_Tray_Black.ico" : "Logo_Tray_White.ico";
        }

        public void PreviewFlyout() => _flyout?.ShowVolume();

        public void ShowSettings()
        {
            if (_settingsWindow == null)
            {
                // Creating the window can pump messages; a second request arriving meanwhile
                // (tray click, relaunch) must not create another window.
                if (_creatingSettingsWindow)
                {
                    return;
                }

                _creatingSettingsWindow = true;
                try
                {
                    _settingsWindow = new SettingsWindow();
                    Log("settings window created");
                }
                finally
                {
                    _creatingSettingsWindow = false;
                }
            }

            _settingsWindow.ShowAndActivate();
        }

        private bool _creatingSettingsWindow;

        /// <summary>Removes the tray icon and hooks, gives the OSD back to Windows, then exits.</summary>
        private void ExitApp()
        {
            Log("exit");
            ReleaseResources();

            // Not Application.Exit(): WinUI crashes (0xC000027B) while it closes the tray menu this
            // was called from, and background work could keep the process alive with no UI.
            Environment.Exit(0);
        }

        /// <summary>Restarts the app (e.g. to apply a new language) and reopens the settings.</summary>
        public void RestartApp()
        {
            Log("restart");
            ReleaseResources();

            // Let the new process become the main instance instead of redirecting to this one.
            try
            {
                AppInstance.GetCurrent().UnregisterKey();
            }
            catch (Exception ex)
            {
                Log($"unregister instance key failed: {ex.Message}");
            }

            // Only returns when the restart could not be started.
            var failure = AppInstance.Restart("--settings");
            Log($"restart failed: {failure}");
            Exit();
            System.Threading.Tasks.Task.Delay(1500).ContinueWith(_ => Environment.Exit(0));
        }

        /// <summary>Tray icon, hooks and pending settings, before the process goes away.</summary>
        private void ReleaseResources()
        {
            // From here on a crash is no reason to start the app again.
            Watchdog.Stop();
            UnregisterApplicationRestart();

            _trayIcon?.Dispose();
            _shellHook?.Dispose();
            _keyboardHook = null;
            _airplaneModeWatcher?.Stop();
            _flyout?.HideFlyout();
            S.Flush(); // a change made just before exiting is still waiting for the save timer
        }

        private void ShowFromShell(bool moduleEnabled, Action show)
        {
            Interlocked.Exchange(ref _lastShellTriggerTick, Environment.TickCount64);
            if (CanShowOurFlyouts && moduleEnabled)
            {
                show();
            }
        }

        #region Lock keys

        private void OnKeyDown(int vk)
        {
            if (vk is not (VK_CAPITAL or VK_NUMLOCK or VK_SCROLL or VK_INSERT))
            {
                return;
            }

            // Ignore auto-repeat of the same lock key, but not other held keys
            // (Shift + Caps Lock toggles Caps Lock on JIS keyboards).
            if (_pressedLockKey == vk)
            {
                return;
            }
            _pressedLockKey = vk;

            bool keyEnabled = vk switch
            {
                VK_CAPITAL => S.CapsLockEnabled,
                VK_NUMLOCK => S.NumLockEnabled,
                VK_SCROLL => S.ScrollLockEnabled,
                _ => S.InsertEnabled,
            };
            if (!CanShowOurFlyouts || !S.LockKeysModuleEnabled || !keyEnabled)
            {
                return;
            }

            if (vk == VK_INSERT && AnyModifierDown())
            {
                return;
            }

            // The hook runs before the toggle state changes, so the new state is the inverse.
            bool on = (GetKeyState(vk) & 1) == 0;

            if (vk == VK_INSERT)
            {
                _flyout!.ShowInfo(string.Empty, on ? Strings.LockKeysFlyoutHelper_OvertypeMode : Strings.LockKeysFlyoutHelper_InsertMode);
                return;
            }

            string keyName = vk switch
            {
                VK_CAPITAL => Strings.LockKeysFlyoutHelper_CapsLock,
                VK_NUMLOCK => Strings.LockKeysFlyoutHelper_NumLock,
                _ => Strings.LockKeysFlyoutHelper_ScrollLock,
            };
            _flyout!.ShowInfo(on ? "" : "", // Lock / Unlock
                string.Format(on ? Strings.LockKeysFlyoutHelper_KeyIsOn : Strings.LockKeysFlyoutHelper_KeyIsOff, keyName));
        }

        private static bool AnyModifierDown()
        {
            foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }) // Shift, Ctrl, Alt, LWin, RWin
            {
                if (GetKeyState(key) < 0) return true;
            }
            return false;
        }

        #endregion

        #region Native OSD fallback

        private async void OnNativeFlyoutShown()
        {
            if (S.DefaultFlyout == DefaultFlyout.WindowsDefault)
            {
                return; // leave the shell OSD alone
            }

            // Windows 11 shows the virtual desktop switcher in the same host window.
            // Keep the native switcher when our virtual desktop flyout is turned off.
            if (TryShowVirtualDesktop())
            {
                return;
            }

            NativeFlyoutHandler.Instance.HideNativeFlyout();

            if (!CanShowOurFlyouts || !S.AudioModuleEnabled)
            {
                return;
            }

            // Already handled through the shell hook (keyboard volume/brightness keys).
            if (Environment.TickCount64 - Interlocked.Read(ref _lastShellTriggerTick) <= ShellTriggerWindow.TotalMilliseconds)
            {
                return;
            }

            // Touchpad gestures / headset buttons: only show the volume flyout when the volume
            // actually changed. The notification may arrive after the OSD, so wait a moment.
            if (!_volume!.HasRecentChange(FallbackVolumeChangeWindow))
            {
                await Task.Delay(FallbackVolumeChangeGrace);
                if (!_volume.HasRecentChange(FallbackVolumeChangeWindow + FallbackVolumeChangeGrace))
                {
                    // The shell may update the current desktop after showing its switcher.
                    TryShowVirtualDesktop();
                    return;
                }
            }

            _flyout!.ShowVolume();
        }

        /// <summary>
        /// Returns true when the current virtual desktop changed (the OSD was the desktop switcher).
        /// Shows our flyout (and hides the native one) only when that module is enabled.
        /// </summary>
        private bool TryShowVirtualDesktop()
        {
            var desktop = VirtualDesktopManager.Instance.TryGetCurrentDesktop();
            if (desktop == null)
            {
                return false;
            }

            bool changed = _lastVirtualDesktopId.HasValue && _lastVirtualDesktopId != desktop.Id;
            _lastVirtualDesktopId = desktop.Id;
            if (!changed)
            {
                return false;
            }

            if (CanShowOurFlyouts && S.VirtualDesktopModuleEnabled)
            {
                NativeFlyoutHandler.Instance.HideNativeFlyout();
                string name = string.IsNullOrWhiteSpace(desktop.Name) && desktop.Index >= 0
                    ? string.Format(Strings.VirtualDesktopFlyoutHelper_DefaultName, desktop.Index + 1)
                    : desktop.Name;
                _flyout!.ShowVirtualDesktop(name, desktop.Index, desktop.Count);
            }

            return true;
        }

        #endregion

        /// <summary>
        /// The real state lives in Windows (Task Manager / Settings can change it), so read it
        /// at startup, then push user changes from the settings page back to Windows.
        /// </summary>
        private async void SyncRunAtStartupAsync()
        {
            bool applying = false;
            try
            {
                applying = true;
                S.RunAtStartup = await StartupRegistration.IsEnabledAsync();
            }
            catch (Exception ex)
            {
                Log($"startup state read failed: {ex.Message}");
            }
            finally
            {
                applying = false;
            }

            S.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName != nameof(AppSettings.RunAtStartup) || applying)
                {
                    return;
                }

                try
                {
                    applying = true;
                    bool actual = await StartupRegistration.SetEnabledAsync(S.RunAtStartup);
                    // Still guarded: reflecting a refused request must not start another one.
                    // (The continuation runs on the UI thread, where the setting was changed.)
                    S.RunAtStartup = actual;
                }
                catch (Exception ex)
                {
                    Log($"startup registration failed: {ex.Message}");
                }
                finally
                {
                    applying = false;
                }
            };
        }

        private async void StartMediaAsync()
        {
            try
            {
                await _media!.StartAsync(S.EnhancedMediaBackendMode);
                Log($"media backend: {_media.BackendName}");
            }
            catch (Exception ex)
            {
                Log($"media backend failed: {ex}");
            }
        }

        private static void TryRun(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log($"{what} failed: {ex.Message}");
            }
        }

        internal static void Log(string message) => AppLog.Write(message);
    }
}
