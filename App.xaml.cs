using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using WinForms = System.Windows.Forms;
using MasselGUARD.Models;
using MasselGUARD.Services;

namespace MasselGUARD
{
    public partial class App : System.Windows.Application
    {
        /// <summary>
        /// Set to true immediately before Application.Shutdown() so the unhandled-exception
        /// handler can suppress all teardown noise (InvalidCastException, ResourceReference-
        /// KeyNotFoundException, etc.) that WPF fires while closing windows and unloading
        /// ResourceDictionaries. These are harmless artifacts, never real bugs.
        /// </summary>
        internal static bool IsShuttingDown;

        private WinForms.NotifyIcon?       _trayIcon;
        private WinForms.ContextMenuStrip? _trayMenu;
        private WinForms.ToolStripMenuItem? _tunnelMenuHeader;
        private WinForms.ToolStripMenuItem? _dnsMenuHeader;
        private WinForms.ToolStripSeparator? _dnsMenuSeparator;
        private Services.CommandPipe.Server? _commandPipe;   // lets the non-elevated CLI (Explorer right-click) trigger the DNS bypass
        private WinForms.ToolStripMenuItem? _bypassMenuItem;   // top-level "Bypass: <profile>" entry (tray right-click)
        private WinForms.ToolStripMenuItem? _traySysDiagItem;
        private WinForms.ToolStripMenuItem? _trayShowItem;
        private WinForms.ToolStripMenuItem? _trayExitItem;
        private MainWindow? _mainWindow;
        private Mutex?      _instanceMutex;
        private bool        _lastSystemDark = true;

        // ── System theme change handling ──────────────────────────────────────

        /// <summary>
        /// Reacts to a Windows dark ↔ light mode transition.
        /// Must be called on the UI / Dispatcher thread.
        /// </summary>
        private void OnSystemThemeChanged(bool isDark)
        {
            // __system__ theme always follows the current Windows dark/light mode.
            if (ThemeManager.Instance.CurrentThemeName is "__system__" or "system")
            {
                ThemeManager.Instance.LoadSystem(isDark);
                return;
            }

            var cfg = MasselGUARD.MainWindow.GetConfigStatic();
            if (cfg == null) return;

            // Reload the active theme for the new dark/light state
            var target = cfg.ActiveTheme;
            if (!string.IsNullOrEmpty(target) && target != "__system__")
                ThemeManager.Instance.Load(target, isDark);
        }

        /// <summary>Polling fallback - detects dark/light changes if the event fires late or is missed.</summary>
        private void PollSystemTheme()
        {
            bool isDark = ThemeManager.GetSystemIsDark();
            if (isDark == _lastSystemDark) return;
            _lastSystemDark = isDark;
            OnSystemThemeChanged(isDark);
        }

        /// <summary>Append an exception (full stack) to %APPDATA%\MasselGUARD\crash.log. Best-effort,
        /// never throws; the file is capped so it can't grow without bound.</summary>
        internal static void WriteCrashLog(Exception? ex, string source)
        {
            if (ex == null) return;
            try
            {
                var dir  = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MasselGUARD");
                var path = System.IO.Path.Combine(dir, "crash.log");
                System.IO.Directory.CreateDirectory(dir);
                if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 512 * 1024)
                    System.IO.File.Delete(path);
                System.IO.File.AppendAllText(path,
                    $"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss}  {source}  v{UpdateChecker.CurrentVersionString}{Environment.NewLine}" +
                    ex + Environment.NewLine + Environment.NewLine);
            }
            catch { /* diagnostics only */ }
        }

        private static void OnWindowEscape(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.Escape || e.Handled) return;
            if (sender is not Window w) return;
            if (w is MasselGUARD.MainWindow or Views.WizardWindow or Views.ToastWindow or Views.TrayToast) return;
            e.Handled = true;
            w.Close();   // same path as the window's ✕ / Cancel (unsaved-change prompts still apply)
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Global exception handler - show error instead of silent crash
            AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
                WriteCrashLog(ex.ExceptionObject as Exception, "AppDomain (fatal)");

            DispatcherUnhandledException += (_, ex) =>
            {
                // Always record it - including the ones swallowed below - so a startup that
                // silently stops half-way can be diagnosed from %APPDATA%\MasselGUARD\crash.log.
                WriteCrashLog(ex.Exception, IsShuttingDown ? "Dispatcher (shutdown)" : "Dispatcher");

                // During shutdown, suppress all dispatcher exceptions.
                // WPF's teardown fires FindResource / DynamicResource lookups against
                // already-unloaded ResourceDictionaries, producing InvalidCastException
                // (MS.Internal.NamedObject cast to Style/Brush) and
                // ResourceReferenceKeyNotFoundException. Both are harmless teardown noise.
                if (IsShuttingDown ||
                    ex.Exception is System.Windows.ResourceReferenceKeyNotFoundException)
                {
                    ex.Handled = true;
                    return;
                }

                System.Windows.MessageBox.Show(
                    $"{Lang.T("UnhandledErrorMsg")}\n\n{ex.Exception.GetType().Name}: {ex.Exception.Message}\n\n{ex.Exception.StackTrace?.Split('\n').FirstOrDefault()}",
                    Lang.T("UnhandledErrorTitle"),
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
                ex.Handled = true;
            };

            // Esc closes (= cancels) any dialog / secondary window, like the ✕ button does. Bubbling
            // KeyDown, not Preview: a control that uses Esc itself (open dropdown, the Theme Builder's
            // image zoom) marks it handled first and keeps it. Not for the main window (would hide the
            // app to the tray), the setup wizard (a stray Esc must not abandon it) or notifications.
            EventManager.RegisterClassHandler(typeof(Window), UIElement.KeyDownEvent,
                new System.Windows.Input.KeyEventHandler(OnWindowEscape));

            // ── 1. Load language immediately - needed by all dialogs below ───
            // ── 1. Load language and theme from persisted config ──────────────
            {
                var bootCfg = new Services.ConfigService();
                bootCfg.Load();

                // Consolidate any custom_themes\ / shared-themes\ / shared_themes\ folders
                // into the single themes\ folder before any load.
                ThemeManager.ConsolidateThemeFolders();

                // ── Emergency reset (Shift held at startup) ──────────────────────
                // Useful if a bad font choice (e.g. Wingdings) or custom theme makes
                // the UI unreadable.  Detect the key press immediately (before any
                // windows open), reset and save to disk, then show the confirmation
                // *after* the theme is loaded so the dialog uses the correct palette.
                bool shiftHeld       = (WinForms.Control.ModifierKeys & WinForms.Keys.Shift) != 0;
                bool shiftFontReset  = false;
                bool shiftThemeReset = false;
                bool shiftLangReset  = false;

                if (shiftHeld)
                {
                    if (bootCfg.Config.FontOverrideEnabled)
                    {
                        bootCfg.Config.FontOverrideEnabled = false;
                        bootCfg.Config.FontOverrideFamily  = "";
                        bootCfg.Config.FontOverrideSize    = 0.0;
                        shiftFontReset = true;
                    }
                    if (bootCfg.Config.ActiveTheme != "__system__" || bootCfg.Config.SystemThemeMode != "auto")
                    {
                        bootCfg.Config.ActiveTheme     = "__system__";
                        bootCfg.Config.SystemThemeMode = "auto";
                        shiftThemeReset = true;
                    }
                    // Escape a hard-to-read language choice back to the default (English).
                    if (!string.IsNullOrEmpty(bootCfg.Config.Language) &&
                        !string.Equals(bootCfg.Config.Language, "en", StringComparison.OrdinalIgnoreCase))
                    {
                        bootCfg.Config.Language = "en";
                        shiftLangReset = true;
                    }
                    if (shiftFontReset || shiftThemeReset || shiftLangReset)
                        bootCfg.Save();
                }

                // Use explicit load with fallback to ensure lang files are found
                string langCode = bootCfg.Config.Language ?? "en";
                var langFile = System.IO.Path.Combine(AppContext.BaseDirectory, "lang", langCode + ".json");
                if (!System.IO.File.Exists(langFile))
                    langFile = System.IO.Path.Combine(AppContext.BaseDirectory, "lang", "en.json");
                if (System.IO.File.Exists(langFile))
                    Lang.Instance.Load(langCode);

                if (shiftThemeReset)
                {
                    ThemeManager.Instance.LoadSystem(ThemeManager.GetSystemIsDark());
                }
                else
                {
                    var bootTheme = bootCfg.Config.ActiveTheme;
                    if (string.IsNullOrEmpty(bootTheme) || bootTheme == "__system__")
                        ThemeManager.Instance.LoadSystem(ThemeManager.GetSystemIsDark());
                    else
                        ThemeManager.Instance.Load(bootTheme, ThemeManager.GetSystemIsDark());
                }

                // Show the reset confirmation now that theme resources are loaded
                if (shiftFontReset || shiftThemeReset || shiftLangReset)
                {
                    var parts = new System.Collections.Generic.List<string>();
                    if (shiftFontReset)  parts.Add("• Font override reset to system UI font");
                    if (shiftThemeReset) parts.Add("• Custom theme reverted to Windows system colours (auto mode)");
                    if (shiftLangReset)  parts.Add("• Interface language reset to the default (English)");
                    ShowThemedInfo(
                        "MasselGUARD - Emergency Reset",
                        string.Join("\n", parts) + "\n\nThis was triggered by holding Shift at startup.");
                }
            }
            ThemeManager.Instance.ThemeChanged += OnThemeChanged;

            // ── 1c. System dark/light tracking ───────────────────────────────
            // Seed from the real current state so the first poll doesn't fire a
            // spurious change if the user is in light mode (field defaults to true).
            _lastSystemDark = ThemeManager.GetSystemIsDark();

            // React immediately when Windows flips dark ↔ light mode.
            // UserPreferenceChanged fires (on a thread-pool thread) when the shell
            // broadcasts WM_SETTINGCHANGE / WM_SYSCOLORCHANGE - marshal to Dispatcher.
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
                bool nowDark = ThemeManager.GetSystemIsDark();
                if (nowDark == _lastSystemDark) return;
                _lastSystemDark = nowDark;
                Dispatcher.BeginInvoke(() => OnSystemThemeChanged(nowDark));
            };

            // 5-second poll as a belt-and-braces backup (some Windows builds
            // deliver the colour-change message late or not at all to WPF).
            var sysPollTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(5)
            };
            sysPollTimer.Tick += (_, _) => PollSystemTheme();
            sysPollTimer.Start();

            // ── 2. Single-instance check ────────────────────────────────────
            bool isNewInstance = false;
            try
            {
                _instanceMutex = CreateInstanceMutex(out isNewInstance);
            }
            catch (UnauthorizedAccessException)
            {
                isNewInstance = false;
            }

            if (!isNewInstance)
            {
                // Retry acquiring the mutex for up to 3 s regardless of whether a
                // real process is visible.  This covers two scenarios:
                //   (1) Orphaned mutex - old process crashed without releasing it.
                //   (2) Update-installer - the installer closes the running instance
                //       and immediately launches the new one before the old process
                //       has fully exited and released the mutex.
                for (int i = 0; i < 6 && !isNewInstance; i++)
                {
                    System.Threading.Thread.Sleep(500);
                    try
                    {
                        _instanceMutex?.Dispose();
                        _instanceMutex = CreateInstanceMutex(out isNewInstance);
                    }
                    catch { }
                }

                if (!isNewInstance && RealInstanceExists())
                {
                    var choice = ShowAlreadyRunning();
                    if (choice == AlreadyRunningChoice.ReplaceRunning)
                    {
                        // User chose to close the running copy and continue here.
                        KillOtherInstances();

                        // Wait for the old process to release the single-instance mutex.
                        for (int i = 0; i < 20 && !isNewInstance; i++)
                        {
                            System.Threading.Thread.Sleep(250);
                            try
                            {
                                _instanceMutex?.Dispose();
                                _instanceMutex = CreateInstanceMutex(out isNewInstance);
                            }
                            catch { }
                        }
                        // Fall through to launch this instance.
                    }
                    else
                    {
                        // User chose to keep the running copy - restore it and exit. Prefer the
                        // in-process signal (works even when it's hidden in the tray); fall back to
                        // window-handle activation for older instances without the listener.
                        if (!SignalExistingInstance())
                            BringExistingToFront();
                        Shutdown();
                        return;
                    }
                }
                // Acquired after wait (orphaned mutex or update scenario) - continue normally
            }


            // ── 2b. config.json could not be read (issue #79) ───────────────
            // Ask before anything saves defaults over it. Closing the dialog quits.
            {
                var check = new Services.ConfigService();
                check.Load();
                if (check.LoadError != null)
                {
                    string kept = check.DamagedCopyPath ?? Lang.T("ConfigDamagedNoCopy");
                    bool reset = ShowThemedChoice(
                        Lang.T("ConfigDamagedTitle"),
                        Lang.T("ConfigDamagedMsg", check.LoadError, kept),
                        Lang.T("ConfigDamagedReset"),
                        Lang.T("ConfigDamagedQuit"));
                    if (!reset) { Shutdown(); return; }
                    try { check.AcceptDefaults(); }
                    catch (Exception ex)
                    {
                        ShowThemedInfo(Lang.T("ConfigDamagedTitle"), ex.Message);
                        Shutdown(); return;
                    }
                }
            }

            // ── 3. Launch main window ────────────────────────────────────────
            _mainWindow = new MainWindow();
            _commandPipe = new Services.CommandPipe.Server(line =>
            {
                var req = Services.CommandPipe.ParseBypass(line);
                if (req.Action == "invalid") return "error: unknown command";
                return _mainWindow.Dispatcher.Invoke(() => _mainWindow.RunBypassCommand(req.Action, req.Seconds));
            });
            _commandPipe.Start();
            _mainWindow.RefreshShellMenu();   // keep the Explorer menu entries pointing at this install

            bool startMinimized = _mainWindow.ConfigSvc.Config.StartMinimized;

            // Show() lets the window initialise (Loaded fires, services spin up) even when we then
            // hide it - needed so tray, polling and auto-connect all work in minimized mode.
            _mainWindow.Show();
            if (startMinimized)
            {
                // Straight to the tray - no visible window on launch.
                _mainWindow.Hide();
            }
            else
            {
                // Show() then Activate() ensures the window comes to foreground
                // even when launched via UAC elevation from a non-elevated parent.
                _mainWindow.Activate();
                _mainWindow.Dispatcher.BeginInvoke(new Action(() =>
                {
                    _mainWindow.Topmost = true;
                    _mainWindow.Topmost = false;
                    _mainWindow.Focus();
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            SetupTrayIcon();
            StartShowRequestListener();
            // Note: the "connect on start" tunnel is connected by MainWindow AFTER the initial WiFi
            // rule / default-action evaluation has settled, so it isn't immediately overridden.
        }

        // ── Cross-instance "show me" signal ──────────────────────────────────
        // A second instance the user chooses to dismiss ("Open running app") sets this named
        // event so THIS (running) instance restores its own window - necessary because when
        // MasselGUARD is minimised to the tray the window is hidden and has no MainWindowHandle
        // for the second process to restore from the outside.
        private const string ShowEventName = "Global\\MasselGUARD_ShowWindow";
        private EventWaitHandle? _showEvent;

        // The app can run unelevated (service mode) or elevated (direct mode). Named objects created by an
        // elevated process are not openable by an unelevated one with the default ACL, which would break the
        // single-instance check and the "show me" signal between the two. Grant the signed-in users access.
        private static System.Security.AccessControl.MutexSecurity InstanceMutexSecurity()
        {
            var sec = new System.Security.AccessControl.MutexSecurity();
            sec.AddAccessRule(new System.Security.AccessControl.MutexAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.AuthenticatedUserSid, null),
                System.Security.AccessControl.MutexRights.Synchronize | System.Security.AccessControl.MutexRights.Modify,
                System.Security.AccessControl.AccessControlType.Allow));
            return sec;
        }

        private static Mutex CreateInstanceMutex(out bool createdNew) =>
            MutexAcl.Create(true, "Global\\MasselGUARD_SingleInstance", out createdNew, InstanceMutexSecurity());

        private static EventWaitHandle CreateShowEvent()
        {
            var sec = new System.Security.AccessControl.EventWaitHandleSecurity();
            sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.AuthenticatedUserSid, null),
                System.Security.AccessControl.EventWaitHandleRights.Synchronize | System.Security.AccessControl.EventWaitHandleRights.Modify,
                System.Security.AccessControl.AccessControlType.Allow));
            return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, ShowEventName, out _, sec);
        }


        private void StartShowRequestListener()
        {
            try
            {
                _showEvent = CreateShowEvent();
            }
            catch { return; }   // event unavailable - falls back to BringExistingToFront elsewhere

            var t = new Thread(() =>
            {
                while (!IsShuttingDown)
                {
                    try
                    {
                        if (!_showEvent.WaitOne()) break;
                    }
                    catch { break; }
                    if (IsShuttingDown) break;
                    try { Dispatcher.BeginInvoke(new Action(ShowMainWindow)); } catch { }
                }
            })
            { IsBackground = true, Name = "MasselGUARD-ShowListener" };
            t.Start();
        }

        /// <summary>Asks an already-running instance to restore its window. Returns false if no
        /// listener is reachable (e.g. an older build), so the caller can fall back.</summary>
        private static bool SignalExistingInstance()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out var h))
                {
                    h.Set();
                    h.Dispose();
                    return true;
                }
            }
            catch { }
            return false;
        }

        private void SetupTrayIcon()
        {
            _trayIcon = new WinForms.NotifyIcon
            {
                Text    = ThemeManager.Instance.Current.AppName,
                Visible = true,
                Icon    = GetTrayIcon(0, false)
            };

            _trayMenu = new WinForms.ContextMenuStrip();
            ApplyTrayMenuTheme();
            _trayMenu.ShowImageMargin = false;
            _trayMenu.ShowCheckMargin = false;
            _trayMenu.Renderer = new DarkMenuRenderer();

            _trayShowItem = new WinForms.ToolStripMenuItem(Lang.T("TrayShowWindow"));
            _trayShowItem.Font   = GetTrayFont(bold: true);
            _trayShowItem.Image  = DrawMenuIcon(MenuIconKind.Window);
            _trayShowItem.Click += (_, _) => ShowMainWindow();
            _trayMenu.Items.Add(_trayShowItem);
            _trayMenu.Items.Add(new WinForms.ToolStripSeparator());

            // Tunnel submenu placeholder - rebuilt lazily by RebuildTrayTunnelMenu on Opening
            _tunnelMenuHeader = new WinForms.ToolStripMenuItem(Lang.T("TrayTunnels"));
            _tunnelMenuHeader.Font  = GetTrayFont(bold: true);
            _tunnelMenuHeader.Image = DrawMenuIcon(MenuIconKind.ShieldOff);
            _trayMenu.Items.Add(_tunnelMenuHeader);
            _trayMenu.Items.Add(new WinForms.ToolStripSeparator());

            // DNS-profiles submenu placeholder - rebuilt lazily by RebuildTrayDnsMenu on Opening.
            // Hidden (along with its trailing separator) when no DNS profiles are configured.
            _dnsMenuHeader = new WinForms.ToolStripMenuItem(Lang.T("TrayDns"));
            _dnsMenuHeader.Font  = GetTrayFont(bold: true);
            _dnsMenuHeader.Image = DrawMenuIcon(MenuIconKind.Dns);
            _trayMenu.Items.Add(_dnsMenuHeader);
            _dnsMenuSeparator = new WinForms.ToolStripSeparator();
            _trayMenu.Items.Add(_dnsMenuSeparator);

            // System diagnostics - read-only network / tunnel / DNS snapshot
            _traySysDiagItem = new WinForms.ToolStripMenuItem(Lang.T("SysDiagOpen"));
            _traySysDiagItem.Font  = GetTrayFont();
            _traySysDiagItem.Image = DrawMenuIcon(MenuIconKind.Diag);
            _traySysDiagItem.Click += (_, _) =>
                _mainWindow?.Dispatcher.Invoke(() => _mainWindow.OpenSystemDiagnostics());
            _trayMenu.Items.Add(_traySysDiagItem);
            _trayMenu.Items.Add(new WinForms.ToolStripSeparator());

            _trayExitItem = new WinForms.ToolStripMenuItem(Lang.T("TrayExit"));
            _trayExitItem.Font  = GetTrayFont();
            _trayExitItem.Image = DrawMenuIcon(MenuIconKind.Exit);
            _trayExitItem.Click += (_, _) =>
            {
                if (_mainWindow != null)
                    _mainWindow.Dispatcher.Invoke(TryExit);
                else
                    ShutdownApp();
            };
            _trayMenu.Items.Add(_trayExitItem);

            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.DoubleClick += (_, _) => ShowMainWindow();

            // Rebuild the grouped tunnel list + DNS-profile list lazily whenever the menu opens
            _trayMenu.Opening += (_, _) => { RebuildTrayTunnelMenu(); RebuildTrayDnsMenu(); };

            // Keep static menu item labels in sync with the active language
            Lang.Instance.LanguageChanged += (_, _) => UpdateTrayMenuLanguage();
        }

        private void UpdateTrayMenuLanguage()
        {
            if (_trayShowItem    != null) _trayShowItem.Text    = Lang.T("TrayShowWindow");
            if (_tunnelMenuHeader != null) _tunnelMenuHeader.Text = Lang.T("TrayTunnels");
            if (_dnsMenuHeader   != null) _dnsMenuHeader.Text    = Lang.T("TrayDns");
            if (_traySysDiagItem != null) _traySysDiagItem.Text  = Lang.T("SysDiagOpen");
            if (_trayExitItem    != null) _trayExitItem.Text    = Lang.T("TrayExit");
        }

        private enum MenuIconKind { ShieldOff, ShieldOn, Window, Exit, Dns, Diag }

        private static System.Drawing.Bitmap DrawMenuIcon(MenuIconKind kind)
        {
            const int S = 16;
            var bmp = new System.Drawing.Bitmap(S, S,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);

            System.Drawing.Color Res(string key, System.Drawing.Color fb)
            {
                var v = System.Windows.Application.Current?.Resources[key];
                if (v is System.Windows.Media.Color mc)
                    return System.Drawing.Color.FromArgb(mc.A, mc.R, mc.G, mc.B);
                if (v is System.Windows.Media.SolidColorBrush scb)
                    return System.Drawing.Color.FromArgb(
                        scb.Color.A, scb.Color.R, scb.Color.G, scb.Color.B);
                return fb;
            }

            float X(float x) => x * S / 16f;
            float Y(float y) => y * S / 16f;

            switch (kind)
            {
                case MenuIconKind.ShieldOff:
                case MenuIconKind.ShieldOn:
                {
                    var fill = kind == MenuIconKind.ShieldOn
                        ? Res("Success",    System.Drawing.Color.FromArgb(34,197,94))
                        : Res("BorderColor",System.Drawing.Color.FromArgb(71,85,105));
                    var shield = new System.Drawing.Drawing2D.GraphicsPath();
                    shield.AddLine(X(8),Y(1), X(14),Y(3.5f));
                    shield.AddLine(X(14),Y(3.5f), X(14),Y(9));
                    shield.AddBezier(X(14),Y(9), X(14),Y(13), X(11),Y(15), X(8),Y(16));
                    shield.AddBezier(X(8),Y(16), X(5),Y(15), X(2),Y(13), X(2),Y(9));
                    shield.AddLine(X(2),Y(9), X(2),Y(3.5f));
                    shield.CloseFigure();
                    using (var b = new System.Drawing.SolidBrush(fill)) g.FillPath(b, shield);
                    if (kind == MenuIconKind.ShieldOn)
                    {
                        using var p = new System.Drawing.Pen(System.Drawing.Color.White, X(1.8f))
                            { StartCap = System.Drawing.Drawing2D.LineCap.Round,
                              EndCap   = System.Drawing.Drawing2D.LineCap.Round,
                              LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
                        g.DrawLines(p, new[] {
                            new System.Drawing.PointF(X(5),Y(8.5f)),
                            new System.Drawing.PointF(X(7.5f),Y(11.5f)),
                            new System.Drawing.PointF(X(11.5f),Y(6)) });
                    }
                    shield.Dispose();
                    break;
                }
                case MenuIconKind.Window:
                {
                    var col  = Res("Accent", System.Drawing.Color.FromArgb(96,165,250));
                    var col2 = Res("TextMuted", System.Drawing.Color.FromArgb(100,116,139));
                    // Window frame
                    using var pen = new System.Drawing.Pen(col, 1.2f);
                    g.DrawRectangle(pen, X(1.5f), Y(1.5f), X(13), Y(13));
                    // Title bar
                    using var tb = new System.Drawing.SolidBrush(col);
                    g.FillRectangle(tb, X(1.5f), Y(1.5f), X(13), Y(3.5f));
                    // Three dots
                    using var dot = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                    g.FillEllipse(dot, X(3), Y(2.2f), X(1.4f), Y(1.4f));
                    g.FillEllipse(dot, X(5.2f), Y(2.2f), X(1.4f), Y(1.4f));
                    g.FillEllipse(dot, X(7.4f), Y(2.2f), X(1.4f), Y(1.4f));
                    break;
                }
                case MenuIconKind.Exit:
                {
                    var col = Res("ErrorColor", System.Drawing.Color.FromArgb(247,129,102));
                    using var pen = new System.Drawing.Pen(col, 1.5f)
                        { StartCap = System.Drawing.Drawing2D.LineCap.Round,
                          EndCap   = System.Drawing.Drawing2D.LineCap.Round };
                    // Arrow pointing right out of a box
                    g.DrawLine(pen, X(7), Y(3), X(7), Y(13));
                    g.DrawLine(pen, X(2), Y(3), X(7), Y(3));
                    g.DrawLine(pen, X(2), Y(13), X(7), Y(13));
                    g.DrawLine(pen, X(2), Y(3), X(2), Y(13));
                    // Arrow
                    g.DrawLine(pen, X(9), Y(8), X(14), Y(8));
                    g.DrawLine(pen, X(11.5f), Y(5.5f), X(14), Y(8));
                    g.DrawLine(pen, X(11.5f), Y(10.5f), X(14), Y(8));
                    break;
                }
                case MenuIconKind.Dns:
                {
                    // A globe: outline circle with a couple of "meridian/parallel" arcs.
                    var col = Res("Accent", System.Drawing.Color.FromArgb(96,165,250));
                    using var pen = new System.Drawing.Pen(col, 1.3f);
                    g.DrawEllipse(pen, X(2), Y(2), X(12), Y(12));       // globe outline
                    g.DrawEllipse(pen, X(5.5f), Y(2), X(5), Y(12));    // vertical meridian
                    g.DrawLine(pen, X(2), Y(8), X(14), Y(8));           // equator
                    g.DrawLine(pen, X(3), Y(5), X(13), Y(5));           // upper parallel
                    g.DrawLine(pen, X(3), Y(11), X(13), Y(11));         // lower parallel
                    break;
                }
                case MenuIconKind.Diag:
                {
                    // Activity / pulse line - the "diagnostics" motif.
                    var col = Res("Accent", System.Drawing.Color.FromArgb(96,165,250));
                    using var pen = new System.Drawing.Pen(col, 1.6f)
                        { StartCap = System.Drawing.Drawing2D.LineCap.Round,
                          EndCap   = System.Drawing.Drawing2D.LineCap.Round,
                          LineJoin = System.Drawing.Drawing2D.LineJoin.Round };
                    g.DrawLines(pen, new[] {
                        new System.Drawing.PointF(X(1.5f), Y(9)),
                        new System.Drawing.PointF(X(5),    Y(9)),
                        new System.Drawing.PointF(X(7),    Y(4)),
                        new System.Drawing.PointF(X(9.5f), Y(13)),
                        new System.Drawing.PointF(X(11.5f),Y(9)),
                        new System.Drawing.PointF(X(14.5f),Y(9)) });
                    break;
                }
            }
            return bmp;
        }

        public void ShutdownApp()
        {
            IsShuttingDown     = true;
            _trayIcon!.Visible = false;
            // Close any open SSID / DNS entry so the end-time is recorded correctly
            _mainWindow?.HistorySvc.RecordSsidDisconnect();
            _mainWindow?.HistorySvc.RecordDnsDeactivate();
            Shutdown();
        }

        /// <summary>
        /// Clean exit - identical behaviour to the tray "Exit" item:
        /// disconnects active tunnels (with optional confirm when ConfirmOnClose is set)
        /// then shuts down. Safe to call from any UI thread context.
        /// </summary>
        public void TryExit()
        {
            if (_mainWindow == null) { ShutdownApp(); return; }

            var activeTunnels = _mainWindow._vm.TunnelList
                .Where(t => t.IsActive).ToList();

            // No active tunnels - exit immediately
            if (activeTunnels.Count == 0)
            {
                ShutdownApp();
                return;
            }

            // Active tunnels - confirm only when ConfirmOnClose is set
            if (_mainWindow.ConfigSvc.Config.ConfirmOnClose)
            {
                bool doExit = _mainWindow.ShowThemedYesNo(
                    activeTunnels.Count == 1 ? Lang.T("ExitConfirmOne") : Lang.T("ExitConfirmMany", activeTunnels.Count),
                    Lang.T("ExitConfirmTitle"));
                if (!doExit) return;
            }

            // Disconnect all active tunnels then exit
            foreach (var t in activeTunnels)
                t.DisconnectCommand.Execute(null);
            _mainWindow._vm.RefreshTunnelStatus();

            ShutdownApp();
        }

        private void ShowMainWindow()
        {
            if (_mainWindow == null) return;
            _mainWindow.Show();
            _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }

        private Views.ToastWindow? _activeToast;
        private string _lastToastKey    = "";
        private int    _lastActiveCount = 0;  // preserved across theme changes
        private string _lastActiveTunnelName = "";  // preserved across theme changes, for the tray tooltip
        private bool   _lastDnsActive = false;  // DNS pip state, preserved across theme/menu redraws

        public void ShowTrayNotification(Views.ToastNotification n)
        {
            // Deduplicate identical routine notifications within 1 second. Interactive
            // toasts (a decision the user must make) are never deduplicated.
            if (!n.Interactive)
            {
                string key = $"{n.Category}|{n.Primary}|{n.Secondary}";
                if (key == _lastToastKey) return;
                _lastToastKey = key;
                var resetTimer = new System.Windows.Threading.DispatcherTimer
                    { Interval = TimeSpan.FromSeconds(1) };
                resetTimer.Tick += (_, _) => { _lastToastKey = ""; resetTimer.Stop(); };
                resetTimer.Start();
            }

            // Enhanced log level: keep a copy of the message in the activity log, in case the toast was missed.
            try
            {
                var log = _mainWindow?.LogSvc;
                if (log != null && log.IsExtended)
                {
                    var parts = new[] { n.Category, n.Primary, n.Secondary }.Where(s => !string.IsNullOrWhiteSpace(s));
                    log.Info("Notification: " + string.Join(" - ", parts));
                }
            }
            catch { }

            Dispatcher.Invoke(() =>
            {
                try
                {
                    if (_activeToast != null)
                    {
                        // A decision toast the user hasn't answered stays put - drop ANY new
                        // toast (routine or another decision) so it isn't swept away by a
                        // follow-up automation event. The 120 s safety timeout still frees it.
                        if (_activeToast.AwaitingDecision) return;
                        try { _activeToast.Close(); } catch { }
                        _activeToast = null;
                    }
                    var toast = new Views.ToastWindow(n);
                    _activeToast = toast;
                    toast.Closed += (_, _) =>
                    {
                        if (_activeToast == toast) _activeToast = null;
                    };
                    toast.Show();
                }
                catch { }
            });
        }

        // Convenience overload for plain text (legacy callers)
        public void ShowTrayNotification(string title, string body, int durationMs = 5000)
            => ShowTrayNotification(new Views.ToastNotification
            {
                Category  = title,
                Primary   = body,
                DurationMs = durationMs,
            });

        public void UpdateTrayStatus(string tunnelName, int activeCount)
        {
            if (_trayIcon == null) return;
            _lastActiveCount      = activeCount;   // remember for theme-change redraws
            _lastActiveTunnelName = tunnelName;
            _lastDnsActive        = _mainWindow?._vm.DnsActive ?? _lastDnsActive;
            var appName = ThemeManager.Instance.Current.AppName;
            _trayIcon.Text = activeCount > 0
                ? $"{appName} - {Lang.T("TrayActive", tunnelName)}"
                : $"{appName} - {Lang.T("TrayIdleSubtitle")}";
            _trayIcon.Icon = GetTrayIcon(activeCount, _lastDnsActive);

            // Update tunnel header shield to reflect active state
            if (_tunnelMenuHeader != null)
                _tunnelMenuHeader.Image = DrawMenuIcon(
                    activeCount > 0 ? MenuIconKind.ShieldOn : MenuIconKind.ShieldOff);
        }

        /// <summary>Redraw the tray icon when only the DNS state changed (tunnel count unchanged),
        /// so the DNS shield appears/disappears immediately. Called from the view-model.</summary>
        public void UpdateTrayDnsIndicator()
        {
            if (_trayIcon == null) return;
            _lastDnsActive = _mainWindow?._vm.DnsActive ?? false;
            try { _trayIcon.Icon = GetTrayIcon(_lastActiveCount, _lastDnsActive); } catch { }
        }

        /// <summary>The active DNS profile changed (manual OR automation) - refresh both the tray
        /// shield and the main-window DNS panel so the "active" marker tracks it live.</summary>
        public void OnDnsStateChanged()
        {
            UpdateTrayDnsIndicator();
            try { _mainWindow?.RebuildDnsPanel(); } catch { }
        }

        private static System.Drawing.Icon GetTrayIcon(int activeCount, bool dnsActive)
        {
            var res = Application.Current.Resources;
            // State-specific theme icons (connected/disconnected, resolved per
            // dark/light variant by ThemeManager) take precedence, then the single
            // custom AppIcon, then the built-in shield with badge.
            System.Drawing.Icon? baseIcon = null;
            var stateKey = activeCount > 0 ? "Theme.TrayIconConnected" : "Theme.TrayIconDisconnected";
            if (res[stateKey] is System.Drawing.Icon stateIcon)       baseIcon = stateIcon;
            else if (res["Theme.TrayIcon"] is System.Drawing.Icon cu) baseIcon = cu;
            baseIcon ??= TrayIconHelper.CreateIcon(activeCount);

            // A MasselGUARD DNS profile is applied → composite a small corner pip over whatever
            // base icon is in use (built-in or a theme's own connected/disconnected icon).
            return dnsActive ? TrayIconHelper.OverlayDnsPip(baseIcon) : baseIcon;
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (_trayIcon == null) return;
            // Redraw icon and menu with current active-count + DNS state so both are preserved
            _trayIcon.Icon = GetTrayIcon(_lastActiveCount, _lastDnsActive);
            // Tooltip text includes the theme's app name too - keep it in step with the
            // icon instead of leaving the previous theme's name showing until the next
            // tunnel status change.
            var appName = ThemeManager.Instance.Current.AppName;
            _trayIcon.Text = _lastActiveCount > 0
                ? $"{appName} - {Lang.T("TrayActive", _lastActiveTunnelName)}"
                : $"{appName} - {Lang.T("TrayIdleSubtitle")}";
            if (_tunnelMenuHeader != null)
                _tunnelMenuHeader.Image = DrawMenuIcon(
                    _lastActiveCount > 0 ? MenuIconKind.ShieldOn : MenuIconKind.ShieldOff);
            ApplyTrayMenuTheme();
            // Re-apply fonts so a font-override change saved from Settings takes effect
            ApplyTrayFonts();
        }

        /// <summary>
        /// Returns a System.Drawing.Font that respects the user's font-override settings.
        /// Falls back to "Segoe UI" at the given default size when no override is active.
        /// Tray fonts use the same family as the app font but 3 pt smaller by default,
        /// mirroring the Tiny tier (base − 2) at a size that fits WinForms menus.
        /// </summary>
        private System.Drawing.Font GetTrayFont(bool bold = false, float defaultSize = 9f)
        {
            string family = "Segoe UI";
            float  size   = defaultSize;

            var cfg = _mainWindow?.ConfigSvc?.Config;
            if (cfg?.FontOverrideEnabled == true)
            {
                if (!string.IsNullOrWhiteSpace(cfg.FontOverrideFamily))
                    family = cfg.FontOverrideFamily;
                if (cfg.FontOverrideSize > 0)
                    size = Math.Max(7f, (float)cfg.FontOverrideSize - 2f); // Tiny tier
            }

            var style = bold
                ? System.Drawing.FontStyle.Bold
                : System.Drawing.FontStyle.Regular;

            try   { return new System.Drawing.Font(family, size, style); }
            catch { return new System.Drawing.Font("Segoe UI", size,    style); }
        }

        /// <summary>Re-applies the current font override to the static tray menu items.</summary>
        private void ApplyTrayFonts()
        {
            if (_trayShowItem     != null) _trayShowItem.Font     = GetTrayFont(bold: true);
            if (_tunnelMenuHeader != null) _tunnelMenuHeader.Font = GetTrayFont(bold: true);
            if (_dnsMenuHeader    != null) _dnsMenuHeader.Font    = GetTrayFont(bold: true);
            if (_traySysDiagItem  != null) _traySysDiagItem.Font  = GetTrayFont();
            if (_trayExitItem     != null) _trayExitItem.Font     = GetTrayFont();
        }

        private void ApplyTrayMenuTheme()
        {
            if (_trayMenu == null) return;
            var bg  = GetDrawingColor("Theme.TrayBgColor",  System.Drawing.Color.FromArgb(22,  27,  34));
            var txt = GetDrawingColor("Theme.TrayTextColor", System.Drawing.Color.FromArgb(230, 237, 243));
            _trayMenu.BackColor = bg;
            _trayMenu.ForeColor = txt;
        }

        private static System.Drawing.Color GetDrawingColor(string key, System.Drawing.Color fallback)
        {
            var v = Application.Current?.Resources[key];
            return v is System.Drawing.Color c ? c : fallback;
        }

        private void RebuildTrayTunnelMenu()
        {
            if (_tunnelMenuHeader == null || _mainWindow == null) return;
            _tunnelMenuHeader.DropDownItems.Clear();

            // Gather tunnel + group data on the WPF UI thread
            List<ViewModels.TunnelEntryViewModel> allTunnels = new();
            List<Models.TunnelGroup> groups = new();
            _mainWindow.Dispatcher.Invoke(() =>
            {
                allTunnels = _mainWindow._vm.TunnelList.ToList();
                groups     = _mainWindow.ConfigSvc.Config.TunnelGroups.ToList();
            });

            // Read theme colours - handles Drawing.Color (Tray* keys), Media.Color (C.* keys),
            // and SolidColorBrush (named brush keys like Accent, TextMuted).
            System.Drawing.Color GetColor(string key, System.Drawing.Color fb)
            {
                try
                {
                    var v = System.Windows.Application.Current?.Resources[key];
                    if (v is System.Drawing.Color dc)                        return dc;  // Theme.Tray* stored as System.Drawing.Color
                    if (v is System.Windows.Media.Color mc)
                        return System.Drawing.Color.FromArgb(mc.A, mc.R, mc.G, mc.B);
                    if (v is System.Windows.Media.SolidColorBrush scb)
                        return System.Drawing.Color.FromArgb(
                            scb.Color.A, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                catch { }
                return fb;
            }

            var accentColor = GetColor("Accent",             System.Drawing.Color.FromArgb( 88, 166, 255));
            var mutedColor  = GetColor("TextMuted",          System.Drawing.Color.FromArgb(110, 118, 129));
            var bgColor     = GetColor("Theme.TrayBgColor",  System.Drawing.Color.FromArgb( 22,  27,  34));
            var txtColor    = GetColor("Theme.TrayTextColor",System.Drawing.Color.FromArgb(230, 237, 243));

            var activeTunnels = allTunnels.Where(t => t.IsActive).ToList();

            // ── "Disconnect All" - visible only when at least one tunnel is active ──
            if (activeTunnels.Count > 0)
            {
                var disconnectAll = new WinForms.ToolStripMenuItem(Lang.T("TrayDisconnectAll"));
                disconnectAll.Font      = GetTrayFont(bold: true);
                disconnectAll.ForeColor = accentColor;
                disconnectAll.Click += (_, _) =>
                {
                    _mainWindow?.Dispatcher.Invoke(() =>
                    {
                        _mainWindow._vm.CancelAutomationRetry();
                        foreach (var t in _mainWindow._vm.TunnelList.Where(t2 => t2.IsActive).ToList())
                            t.DisconnectCommand.Execute(null);
                        _mainWindow._vm.RefreshTunnelStatus();
                    });
                };
                _tunnelMenuHeader.DropDownItems.Add(disconnectAll);
                _tunnelMenuHeader.DropDownItems.Add(new WinForms.ToolStripSeparator());
            }

            // ── Empty state ───────────────────────────────────────────────────────
            if (allTunnels.Count == 0)
            {
                var none = new WinForms.ToolStripMenuItem(Lang.T("TrayNoTunnels"));
                none.Font      = new System.Drawing.Font("Segoe UI", 9f);
                none.ForeColor = mutedColor;
                none.Enabled   = false;
                _tunnelMenuHeader.DropDownItems.Add(none);
                return;
            }

            // ── Groups as fly-out submenus ────────────────────────────────────────
            bool hasGroupedTunnels = groups.Count > 0
                && allTunnels.Any(t => !string.IsNullOrEmpty(t.Group)
                                       && groups.Any(g => g.Name == t.Group));

            foreach (var grp in groups)
            {
                var tunnelsInGroup = allTunnels.Where(t => t.Group == grp.Name).ToList();
                if (tunnelsInGroup.Count == 0) continue;   // skip empty groups

                bool groupHasActive = tunnelsInGroup.Any(t => t.IsActive);

                // Group item - opens a submenu listing its tunnels
                var groupItem = new WinForms.ToolStripMenuItem(grp.Name);
                groupItem.Font      = GetTrayFont(bold: true);
                groupItem.ForeColor = groupHasActive ? accentColor : txtColor;
                groupItem.Image     = MakeStatusDot(groupHasActive ? accentColor : mutedColor);

                // Apply dark renderer + correct bg to the fly-out - without this the
                // submenu uses the Windows system renderer and looks completely different.
                ApplyDropDownStyle(groupItem, bgColor);

                foreach (var tunnel in tunnelsInGroup)
                    AddTunnelItem(groupItem.DropDownItems, tunnel, accentColor, mutedColor);

                _tunnelMenuHeader.DropDownItems.Add(groupItem);
            }

            // ── Ungrouped tunnels ─────────────────────────────────────────────────
            var ungrouped = allTunnels
                .Where(t => string.IsNullOrEmpty(t.Group)
                            || !groups.Any(g => g.Name == t.Group))
                .ToList();

            if (ungrouped.Count > 0)
            {
                if (hasGroupedTunnels)
                {
                    // When groups exist, ungrouped gets its own submenu too
                    bool ungroupedHasActive = ungrouped.Any(t => t.IsActive);
                    var ungroupedItem = new WinForms.ToolStripMenuItem(Lang.T("TrayUngrouped"));
                    ungroupedItem.Font      = GetTrayFont(bold: true);
                    ungroupedItem.ForeColor = ungroupedHasActive ? accentColor : txtColor;
                    ungroupedItem.Image     = MakeStatusDot(ungroupedHasActive ? accentColor : mutedColor);

                    ApplyDropDownStyle(ungroupedItem, bgColor);

                    foreach (var tunnel in ungrouped)
                        AddTunnelItem(ungroupedItem.DropDownItems, tunnel, accentColor, mutedColor);

                    // Separator before the ungrouped submenu when groups are present
                    if (groups.Any(g => allTunnels.Any(t => t.Group == g.Name)))
                        _tunnelMenuHeader.DropDownItems.Add(new WinForms.ToolStripSeparator());

                    _tunnelMenuHeader.DropDownItems.Add(ungroupedItem);
                }
                else
                {
                    // No groups at all - show tunnels as a flat list
                    foreach (var tunnel in ungrouped)
                        AddTunnelItem(_tunnelMenuHeader.DropDownItems, tunnel, accentColor, mutedColor);
                }
            }

            // Keep tray icon badge in sync
            if (_trayIcon != null)
                _trayIcon.Icon = GetTrayIcon(activeTunnels.Count, _lastDnsActive);
        }

        /// <summary>
        /// Rebuilds the DNS-profiles submenu: one item per configured profile (click toggles the
        /// manual override on/off - the active profile is marked), plus "Revert to default".
        /// The whole submenu (and its trailing separator) is hidden when no profiles are configured,
        /// so tunnel-only users never see it. Mirrors the main-window DNS panel's Enable/Disable.
        /// </summary>
        private void RebuildTrayDnsMenu()
        {
            if (_dnsMenuHeader == null || _mainWindow == null) return;
            _dnsMenuHeader.DropDownItems.Clear();
            // The quick-bypass entry lives at the top level of the tray menu; drop the previous one, it is rebuilt below.
            if (_bypassMenuItem != null) { _trayMenu?.Items.Remove(_bypassMenuItem); _bypassMenuItem.Dispose(); _bypassMenuItem = null; }

            // Gather profile + active-override data on the WPF UI thread.
            List<Models.DnsProfile> profiles = new();
            string? activeId = null;   // profile currently applied (manual OR automation)
            string? manualId = null;   // only the manual override
            _mainWindow.Dispatcher.Invoke(() =>
            {
                profiles = _mainWindow.ConfigSvc.Config.DnsProfiles.ToList();
                activeId = _mainWindow._vm.ActiveDnsProfileId;
                manualId = _mainWindow._vm.ManualDnsProfileId;
            });

            // Is there actually a DNS override to revert? If nothing is applied, hide "Revert to default".
            bool canRevert = activeId != null || _mainWindow._vm.DnsActive;

            // Hide the whole DNS section when there's nothing to manage.
            bool anyProfiles = profiles.Count > 0;
            _dnsMenuHeader.Visible = anyProfiles;
            if (_dnsMenuSeparator != null) _dnsMenuSeparator.Visible = anyProfiles;
            if (!anyProfiles) return;

            System.Drawing.Color GetColor(string key, System.Drawing.Color fb)
            {
                try
                {
                    var v = System.Windows.Application.Current?.Resources[key];
                    if (v is System.Drawing.Color dc)                        return dc;
                    if (v is System.Windows.Media.Color mc)
                        return System.Drawing.Color.FromArgb(mc.A, mc.R, mc.G, mc.B);
                    if (v is System.Windows.Media.SolidColorBrush scb)
                        return System.Drawing.Color.FromArgb(
                            scb.Color.A, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                catch { }
                return fb;
            }

            var accentColor = GetColor("Accent",             System.Drawing.Color.FromArgb( 88, 166, 255));
            var mutedColor  = GetColor("TextMuted",          System.Drawing.Color.FromArgb(110, 118, 129));
            var bgColor     = GetColor("Theme.TrayBgColor",  System.Drawing.Color.FromArgb( 22,  27,  34));

            // Dark-theme the fly-out so it matches the rest of the tray menu.
            ApplyDropDownStyle(_dnsMenuHeader, bgColor);

            // ── Revert to default - on top, accent-coloured (mirrors "Disconnect All"). Shown only
            //    when there's actually an active DNS override to revert. ──
            if (canRevert)
            {
                var revert = new WinForms.ToolStripMenuItem(Lang.T("BtnDnsRevertDefault"));
                revert.Font      = GetTrayFont(bold: true);
                revert.ForeColor = accentColor;
                revert.Click += (_, _) =>
                {
                    _mainWindow?.Dispatcher.Invoke(() =>
                    {
                        _mainWindow._vm.ManualRevertToDefault();
                        _mainWindow.RebuildDnsPanel();
                    });
                };
                _dnsMenuHeader.DropDownItems.Add(revert);
                _dnsMenuHeader.DropDownItems.Add(new WinForms.ToolStripSeparator());
            }

            // ── Quick bypass: the marked bypass profile for 10 s / 1 / 5 / 15 min, then back to automatic.
            //    Only when the option is on and a profile is marked. ──
            bool tempOn = false; Models.DnsProfile? bypass = null; bool tempRunning = false;
            _mainWindow.Dispatcher.Invoke(() =>
            {
                var c = _mainWindow.ConfigSvc.Config;
                tempOn = c.DnsTempOverrideEnabled && c.EnableDns;
                bypass = profiles.FirstOrDefault(p => p.Id == c.BypassDnsProfileId);
                tempRunning = _mainWindow._vm.DnsTempActive;
            });
            if (tempOn && bypass != null)
            {
                var head = new WinForms.ToolStripMenuItem(Lang.T("DnsBypassTray", bypass.Name));
                head.Font      = GetTrayFont(bold: true);
                head.ForeColor = accentColor;
                var shortcutText = _mainWindow.Dispatcher.Invoke(() => _mainWindow.BypassShortcutText);
                if (!string.IsNullOrEmpty(shortcutText)) head.ShortcutKeyDisplayString = shortcutText;   // display only
                foreach (var secs in Models.TempOverride.PresetSeconds)
                {
                    int s = secs;
                    var sub = new WinForms.ToolStripMenuItem(Lang.T(Models.TempOverride.LabelKey(s)));
                    sub.Font = GetTrayFont(); sub.ForeColor = mutedColor;
                    sub.Click += (_, _) => _mainWindow?.Dispatcher.Invoke(() => _mainWindow.BypassDnsNow(s));
                    head.DropDownItems.Add(sub);
                }
                if (tempRunning)
                {
                    head.DropDownItems.Add(new WinForms.ToolStripSeparator());
                    var stop = new WinForms.ToolStripMenuItem(Lang.T("DnsTempStop"));
                    stop.Font = GetTrayFont(); stop.ForeColor = accentColor;
                    stop.Click += (_, _) => _mainWindow?.Dispatcher.Invoke(() =>
                    {
                        _mainWindow._vm.ManualDisable();
                        _mainWindow.RebuildDnsPanel();
                    });
                    head.DropDownItems.Add(stop);
                }
                ApplyDropDownStyle(head, bgColor);
                head.Image = DrawMenuIcon(MenuIconKind.Dns);
                head.Click += (_, _) => _mainWindow?.Dispatcher.Invoke(() => _mainWindow.BypassDnsNow());   // click = bypass now / stop
                _bypassMenuItem = head;
                int at = _trayMenu != null ? _trayMenu.Items.IndexOf(_dnsMenuHeader) : -1;
                if (_trayMenu != null) _trayMenu.Items.Insert(at >= 0 ? at : _trayMenu.Items.Count, head);
            }

            foreach (var profile in profiles)
            {
                bool on   = string.Equals(profile.Id, activeId, StringComparison.Ordinal);
                var item  = new WinForms.ToolStripMenuItem(profile.Name);
                item.Font      = on ? GetTrayFont(bold: true) : GetTrayFont();
                item.ForeColor = on ? accentColor : mutedColor;
                item.Image     = MakeStatusDot(on ? accentColor : mutedColor);

                var capture   = profile;
                bool wasOn    = on;
                bool wasManual = string.Equals(profile.Id, manualId, StringComparison.Ordinal);
                item.Click += (_, _) =>
                {
                    _mainWindow?.Dispatcher.Invoke(() =>
                    {
                        // Toggle. Clicking the active one turns it off: clear the manual override if it
                        // was manual, otherwise revert (it was applied by automation). Clicking another
                        // enables it (replaces any current override).
                        if (wasOn)
                        {
                            if (wasManual) _mainWindow._vm.ManualDisable();
                            else           _mainWindow._vm.ManualRevertToDefault();
                        }
                        else _mainWindow._vm.ManualApplyDns(capture);
                        _mainWindow.RebuildDnsPanel();   // keep the main-window panel in sync
                    });
                };
                _dnsMenuHeader.DropDownItems.Add(item);
            }
        }

        /// <summary>
        /// Applies the DarkMenuRenderer and correct background colour to a submenu's DropDown,
        /// preventing WinForms from painting it with the Windows system colours.
        /// </summary>
        private static void ApplyDropDownStyle(
            WinForms.ToolStripMenuItem item,
            System.Drawing.Color bgColor)
        {
            item.DropDown.Renderer  = new DarkMenuRenderer();
            item.DropDown.BackColor = bgColor;
            if (item.DropDown is WinForms.ToolStripDropDownMenu ddm)
            {
                ddm.ShowImageMargin = false;
                ddm.ShowCheckMargin = false;
            }
        }

        private void AddTunnelItem(
            WinForms.ToolStripItemCollection items,
            ViewModels.TunnelEntryViewModel tunnel,
            System.Drawing.Color accentColor,
            System.Drawing.Color mutedColor)
        {
            var item = new WinForms.ToolStripMenuItem(tunnel.Name);

            if (tunnel.IsActive)
            {
                item.Font      = GetTrayFont(bold: true);
                item.ForeColor = accentColor;
                item.Image     = MakeStatusDot(accentColor);
            }
            else
            {
                item.Font      = GetTrayFont();
                item.ForeColor = mutedColor;
                item.Image     = MakeStatusDot(mutedColor);
            }

            var capture = tunnel;
            item.Click += (_, _) =>
            {
                _mainWindow?.Dispatcher.Invoke(() =>
                {
                    _mainWindow._vm.CancelAutomationRetry();   // a choice by hand wins over a pending automatic retry
                    if (capture.IsActive)
                        capture.DisconnectCommand.Execute(null);
                    else
                        capture.ConnectCommand.Execute(null);
                    _mainWindow._vm.RefreshTunnelStatus();
                });
            };

            items.Add(item);
        }



        // Small filled circle bitmap used as menu item icon
        private static System.Drawing.Bitmap MakeStatusDot(System.Drawing.Color color)
        {
            const int S = 12;
            var bmp = new System.Drawing.Bitmap(S, S, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using var brush = new System.Drawing.SolidBrush(color);
            g.FillEllipse(brush, 1, 1, S - 2, S - 2);
            return bmp;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // Restore any per-interface DNS override so we never strand a resolver after exit.
            try { _mainWindow?._vm.RestoreDnsOverrides(); } catch { }

            // With "keep automation running" and the service installed, tunnels and the kill switch stay in
            // place: the service continues the automation and owns them from here.
            if (_mainWindow != null && _mainWindow.ServiceKeepsAutomation)
            {
                _mainWindow.ReleaseAutomationLease();
            }
            else
            {
                // Restore Windows Firewall policy before disconnecting tunnels.
                try { _mainWindow?.KillSwitchSvc?.DisableAll(); } catch { }

                // Stop all active local tunnel services before the process exits.
                // This prevents orphaned WireGuardTunnel$ services remaining in the SCM.
                try { if (_mainWindow != null) _mainWindow.Backend.DisconnectAll(_mainWindow.ConfigSvc.Config.Tunnels); else TunnelDll.DisconnectAll(); } catch { }
                try { _mainWindow?.ReleaseAutomationLease(); } catch { }
            }
            try { _commandPipe?.Dispose(); } catch { }
            _trayIcon?.Dispose();
            // Wake the show-request listener so it observes IsShuttingDown and exits, then dispose.
            try { _showEvent?.Set(); } catch { }
            _showEvent?.Dispose();
            try { _instanceMutex?.ReleaseMutex(); } catch { }
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }

        // ── P/Invoke helpers for bringing another window to front ─────────────
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        private const int SW_RESTORE = 9;

        /// <summary>Finds the running MasselGUARD process (not this one) and brings it to front.</summary>
        private static bool BringExistingToFront()
        {
            var current = Process.GetCurrentProcess();
            foreach (var p in Process.GetProcessesByName(current.ProcessName))
            {
                if (p.Id == current.Id) continue;
                try
                {
                    var hwnd = p.MainWindowHandle;
                    if (hwnd == IntPtr.Zero) continue;
                    ShowWindow(hwnd, SW_RESTORE);
                    SetForegroundWindow(hwnd);
                    return true;
                }
                catch { }
            }
            return false;
        }

        private static bool RealInstanceExists()
        {
            var current = System.Diagnostics.Process.GetCurrentProcess();
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(current.ProcessName))
                if (p.Id != current.Id) return true;
            return false;
        }

        /// <summary>
        /// Closes every other MasselGUARD instance - asks politely first
        /// (CloseMainWindow), then force-kills any that don't exit in time.
        /// </summary>
        private static void KillOtherInstances()
        {
            var current = Process.GetCurrentProcess();
            var others = Process.GetProcessesByName(current.ProcessName)
                                .Where(p => p.Id != current.Id)
                                .ToList();

            foreach (var p in others)
            {
                try { p.CloseMainWindow(); } catch { }
            }

            foreach (var p in others)
            {
                try
                {
                    if (!p.WaitForExit(2500)) p.Kill(entireProcessTree: true);
                    p.WaitForExit(2000);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }

        /// <summary>Result of the "already running" dialog.</summary>
        private enum AlreadyRunningChoice { OpenExisting, ReplaceRunning }

        /// <summary>
        /// Shows a simple one-button info dialog themed to match the current dark/light palette.
        /// Must be called after ThemeManager has loaded a theme so resource colours are available.
        /// </summary>
        private static void ShowThemedInfo(string title, string message)
            => ShowThemedChoice(title, message, Lang.T("BtnOk"), null);

        /// <summary>
        /// Themed dialog with one button (<paramref name="cancelText"/> null) or two. Returns true
        /// only when the <paramref name="okText"/> button was clicked; closing it any other way
        /// (Esc, the second button) returns false.
        /// </summary>
        private static bool ShowThemedChoice(string title, string message, string okText, string? cancelText)
        {
            bool chosen = false;
            // Read colours from the already-loaded theme resources
            System.Windows.Media.Color Clr(string key, System.Windows.Media.Color fb)
            {
                var v = Application.Current?.Resources[key];
                if (v is System.Windows.Media.SolidColorBrush b) return b.Color;
                if (v is System.Windows.Media.Color c)           return c;
                return fb;
            }

            var bg      = Clr("WindowBg",    System.Windows.Media.Color.FromRgb( 28,  28,  28));
            var surface = Clr("Surface",     System.Windows.Media.Color.FromRgb( 44,  44,  44));
            var border  = Clr("BorderColor", System.Windows.Media.Color.FromRgb( 61,  61,  61));
            var accent  = Clr("Accent",      System.Windows.Media.Color.FromRgb(  0, 120, 212));
            var textC   = Clr("TextPrimary", System.Windows.Media.Color.FromRgb(238, 238, 238));
            var cardBg  = Clr("CardBg",      System.Windows.Media.Color.FromRgb( 37,  37,  37));
            var hovC    = Clr("Highlight",   System.Windows.Media.Color.FromRgb( 48,  48,  48));

            var cr = Application.Current?.Resources["Theme.CornerRadius"] is CornerRadius r ? r : new CornerRadius(0);
            var ff = Application.Current?.Resources["Theme.FontFamily"]   is System.Windows.Media.FontFamily f
                     ? f : new System.Windows.Media.FontFamily("Segoe UI");

            System.Windows.Media.Brush Br(System.Windows.Media.Color c) =>
                new System.Windows.Media.SolidColorBrush(c);

            // Title bar
            var titleBar = new System.Windows.Controls.Border
            {
                Background = Br(surface),
                Height     = 40,
                Child      = new System.Windows.Controls.TextBlock
                {
                    Text              = title,
                    FontFamily        = ff,
                    FontSize          = 12,
                    FontWeight        = FontWeights.Bold,
                    Foreground        = Br(accent),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin            = new Thickness(14, 0, 0, 0),
                },
            };

            // Message body
            var msgBlock = new System.Windows.Controls.TextBlock
            {
                Text         = message,
                FontFamily   = ff,
                FontSize     = 11,
                Foreground   = Br(textC),
                TextWrapping = System.Windows.TextWrapping.Wrap,
                Margin       = new Thickness(0, 0, 0, 20),
            };

            // OK button (themed Border + TextBlock - avoids default Button chrome)
            var okTb = new System.Windows.Controls.TextBlock
            {
                Text                = okText,
                FontFamily          = ff,
                FontSize            = 11,
                FontWeight          = FontWeights.SemiBold,
                Foreground          = Br(textC),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment   = VerticalAlignment.Center,
            };
            var okBtn = new System.Windows.Controls.Border
            {
                Background          = Br(cardBg),
                BorderBrush         = Br(border),
                BorderThickness     = new Thickness(1),
                CornerRadius        = cr,
                Padding             = new Thickness(28, 6, 28, 6),
                Cursor              = System.Windows.Input.Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Right,
                Child               = okTb,
            };
            okBtn.MouseEnter += (_, _) => okBtn.Background = Br(hovC);
            okBtn.MouseLeave += (_, _) => okBtn.Background = Br(cardBg);

            var body = new System.Windows.Controls.StackPanel
            {
                Margin = new Thickness(20, 18, 20, 18),
            };
            body.Children.Add(msgBlock);
            System.Windows.Controls.Border? cancelBtn = null;
            if (cancelText == null)
                body.Children.Add(okBtn);
            else
            {
                cancelBtn = new System.Windows.Controls.Border
                {
                    Background      = Br(cardBg),
                    BorderBrush     = Br(border),
                    BorderThickness = new Thickness(1),
                    CornerRadius    = cr,
                    Padding         = new Thickness(16, 6, 16, 6),
                    Cursor          = System.Windows.Input.Cursors.Hand,
                    Margin          = new Thickness(0, 0, 8, 0),
                    Child           = new System.Windows.Controls.TextBlock
                    {
                        Text              = cancelText,
                        FontFamily        = ff,
                        FontSize          = 11,
                        FontWeight        = FontWeights.SemiBold,
                        Foreground        = Br(textC),
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                var cb = cancelBtn;
                cb.MouseEnter += (_, _) => cb.Background = Br(hovC);
                cb.MouseLeave += (_, _) => cb.Background = Br(cardBg);
                okBtn.Padding = new Thickness(16, 6, 16, 6);
                okBtn.HorizontalAlignment = HorizontalAlignment.Left;
                var row = new System.Windows.Controls.StackPanel
                {
                    Orientation         = System.Windows.Controls.Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                };
                row.Children.Add(cancelBtn);
                row.Children.Add(okBtn);
                body.Children.Add(row);
            }

            var grid = new System.Windows.Controls.Grid();
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });
            System.Windows.Controls.Grid.SetRow(titleBar, 0);
            System.Windows.Controls.Grid.SetRow(body,     1);
            grid.Children.Add(titleBar);
            grid.Children.Add(body);

            var wrapper = new System.Windows.Controls.Border
            {
                Background      = Br(bg),
                BorderBrush     = Br(border),
                BorderThickness = new Thickness(1),
                CornerRadius    = cr,
                Child           = grid,
            };

            Window? win = null;
            win = new Window
            {
                Title                 = title,
                Width                 = 400,
                SizeToContent         = SizeToContent.Height,
                WindowStyle           = WindowStyle.None,
                AllowsTransparency    = true,
                Background            = System.Windows.Media.Brushes.Transparent,
                ResizeMode            = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content               = wrapper,
            };

            titleBar.MouseLeftButtonDown += (_, ev) =>
            {
                if (ev.LeftButton == System.Windows.Input.MouseButtonState.Pressed) win!.DragMove();
            };
            okBtn.MouseLeftButtonUp += (_, _) => { chosen = true; win!.Close(); };
            if (cancelBtn != null) cancelBtn.MouseLeftButtonUp += (_, _) => win!.Close();

            win.ShowDialog();
            return chosen;
        }

        private AlreadyRunningChoice ShowAlreadyRunning()
        {
            // The theme is loaded before the single-instance check, so
            // Application.Current.Resources already holds the correct colours.
            System.Windows.Media.Color Clr(string key, System.Windows.Media.Color fb)
            {
                var v = Application.Current?.Resources[key];
                if (v is System.Windows.Media.SolidColorBrush b) return b.Color;
                if (v is System.Windows.Media.Color c)           return c;
                return fb;
            }

            var bg      = Clr("WindowBg",    System.Windows.Media.Color.FromRgb(13,  17,  23));
            var panel   = Clr("Surface",     System.Windows.Media.Color.FromRgb(22,  27,  34));
            var border  = Clr("BorderColor", System.Windows.Media.Color.FromRgb(48,  54,  61));
            var accent  = Clr("Accent",      System.Windows.Media.Color.FromRgb(88, 166, 255));
            var textC   = Clr("TextPrimary", System.Windows.Media.Color.FromRgb(230, 237, 243));
            var subC    = Clr("TextMuted",   System.Windows.Media.Color.FromRgb(139, 148, 158));
            var warn    = Clr("Danger",      System.Windows.Media.Color.FromRgb(247, 129, 102));
            System.Windows.Media.Brush Br(System.Windows.Media.Color c) =>
                new System.Windows.Media.SolidColorBrush(c);

            // Use Border+TextBlock - WPF Button ignores Foreground via default chrome
            System.Windows.Controls.Border MakeBtn(string label,
                System.Windows.Media.Color fg, System.Windows.Media.Color bgCol,
                System.Windows.Media.Color hoverCol)
            {
                var tb = new System.Windows.Controls.TextBlock
                {
                    Text                = label,
                    FontFamily          = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize            = 11,
                    FontWeight          = FontWeights.Bold,
                    Foreground          = Br(fg),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment   = VerticalAlignment.Center,
                };
                var b = new System.Windows.Controls.Border
                {
                    Background      = Br(bgCol),
                    BorderBrush     = Br(fg),   // border matches text colour for clear contrast
                    BorderThickness = new Thickness(1),
                    CornerRadius    = new CornerRadius(4),
                    Padding         = new Thickness(20, 7, 20, 7),
                    Cursor          = System.Windows.Input.Cursors.Hand,
                    Child           = tb,
                };
                b.MouseEnter += (_, _) => b.Background = Br(hoverCol);
                b.MouseLeave += (_, _) => b.Background = Br(bgCol);
                return b;
            }

            var stack = new System.Windows.Controls.StackPanel
                { Margin = new Thickness(28, 20, 28, 24) };

            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text       = "⚠  " + Lang.T("AlreadyRunningTitle"),
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize   = 15, FontWeight = FontWeights.Bold,
                Foreground = Br(warn),
                Margin     = new Thickness(0, 0, 0, 14)
            });

            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text         = Lang.T("AlreadyRunningMessage"),
                FontFamily   = new System.Windows.Media.FontFamily("Consolas"),
                FontSize     = 11, Foreground = Br(subC),
                TextWrapping = System.Windows.TextWrapping.Wrap,
                Margin       = new Thickness(0, 0, 0, 20)
            });

            var bgExit  = Clr("CardBg",    System.Windows.Media.Color.FromRgb(36, 41, 51));
            var hovExit = Clr("Highlight", System.Windows.Media.Color.FromRgb(55, 62, 76));

            // "Open the running app" - keep the existing instance, close this one (default).
            var openBtn = MakeBtn(Lang.T("AlreadyRunningBtnOpenExisting"), textC, bgExit, hovExit);

            // "Close it & start here" - terminate the running instance and continue.
            var hovWarn = System.Windows.Media.Color.FromArgb(40, warn.R, warn.G, warn.B);
            var replaceBtn = MakeBtn(Lang.T("AlreadyRunningBtnReplace"), warn, bgExit, hovWarn);

            var btnRow = new System.Windows.Controls.StackPanel
            {
                Orientation         = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            replaceBtn.Margin = new Thickness(0, 0, 10, 0);
            btnRow.Children.Add(replaceBtn);
            btnRow.Children.Add(openBtn);
            stack.Children.Add(btnRow);

            // Title bar
            var titleBar = new System.Windows.Controls.Border
            {
                Background = Br(panel),
                Height     = 40,
                Child      = new System.Windows.Controls.TextBlock
                {
                    Text              = "MasselGUARD",
                    FontFamily        = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize          = 12, FontWeight = FontWeights.Bold,
                    Foreground        = Br(accent),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin            = new Thickness(14, 0, 0, 0)
                }
            };

            var wrapGrid = new System.Windows.Controls.Grid();
            wrapGrid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });
            wrapGrid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });
            System.Windows.Controls.Grid.SetRow(titleBar, 0);
            System.Windows.Controls.Grid.SetRow(stack, 1);
            wrapGrid.Children.Add(titleBar);
            wrapGrid.Children.Add(stack);

            var wrapper = new System.Windows.Controls.Border
            {
                Background      = Br(bg),
                BorderBrush     = Br(border),
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(6),
                Child           = wrapGrid
            };

            var win = new Window
            {
                Title                 = "MasselGUARD - " + Lang.T("AlreadyRunningTitle"),
                Width                 = 520,
                SizeToContent         = SizeToContent.Height,
                WindowStyle           = WindowStyle.None,
                AllowsTransparency    = true,
                Background            = System.Windows.Media.Brushes.Transparent,
                ResizeMode            = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content               = wrapper
            };

            titleBar.MouseLeftButtonDown += (_, mev) =>
            {
                if (mev.LeftButton == System.Windows.Input.MouseButtonState.Pressed) win.DragMove();
            };

            var choice = AlreadyRunningChoice.OpenExisting;
            openBtn.MouseLeftButtonUp    += (_, _) => { choice = AlreadyRunningChoice.OpenExisting;  win.Close(); };
            replaceBtn.MouseLeftButtonUp += (_, _) => { choice = AlreadyRunningChoice.ReplaceRunning; win.Close(); };

            win.ShowDialog();
            return choice;
        }

    internal static class TrayIconHelper
    {
        // ── Colour palette ───────────────────────────────────────────────────
        private static System.Drawing.Color C(int r, int g, int b, int a = 255)
            => System.Drawing.Color.FromArgb(a, r, g, b);

        private static readonly System.Drawing.Color ColBg      = C(14,  17,  23);       // near-black bg
        private static readonly System.Drawing.Color ColAccent  = C(88, 166, 255);        // blue accent
        private static readonly System.Drawing.Color ColGreen   = C(63, 185,  80);        // connected green
        private static readonly System.Drawing.Color ColShield  = C(28,  33,  40);        // shield fill (dark card)
        private static readonly System.Drawing.Color ColRim     = C(48,  54,  61);        // rim / border
        private static readonly System.Drawing.Color ColDnsPip  = C(167, 139, 250);       // violet - default DNS badge colour
        // Built-in DNS badge silhouette (24×24 grid) used when the theme supplies no SVG path.
        private const string DefaultDnsBadgePath =
            "M12 2 L20 5 L20 11 C20 16 16.4 19.6 12 21 C7.6 19.6 4 16 4 11 L4 5 Z";

        // ── Public entry point ───────────────────────────────────────────────
        public static System.Drawing.Icon CreateIcon(int activeCount = 0)
        {
            const int S = 256;
            using var src = RenderIcon(S, activeCount);

            // Write a proper multi-size .ico: 256, 48, 32, 16 frames
            // Windows picks the best size for taskbar, tray, alt-tab, etc.
            int[] sizes = { 256, 48, 32, 16 };
            using var ms = new System.IO.MemoryStream();
            WriteMultiSizeIco(ms, src, sizes);
            ms.Position = 0;
            return new System.Drawing.Icon(ms);
        }

        /// <summary>
        /// Return a NEW multi-size icon: the given base icon with a small violet DNS pip composited
        /// in the bottom-right corner (dark rim so it reads on any base). Works over the built-in
        /// icon or a theme's own connected/disconnected icon, so DNS indication is theme-agnostic.
        /// </summary>
        public static System.Drawing.Icon OverlayDnsPip(System.Drawing.Icon source)
        {
            const int S = 256;
            using var canvas = new System.Drawing.Bitmap(S, S, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(canvas))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode     = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);

                // Base icon scaled to the full canvas.
                using (var big = new System.Drawing.Icon(source, S, S))
                using (var baseBmp = big.ToBitmap())
                    g.DrawImage(baseBmp, 0, 0, S, S);

                // DNS badge: a SHIELD in the bottom-right, ~45% of the icon. Shape comes from the
                // theme's SVG path (24×24 space) or the built-in default; colour + opacity come from
                // the theme. Filled with the theme colour at the theme opacity (so the base icon shows
                // through when it's < 1), with a dark rim for legibility on any background.
                var themeColor = ColDnsPip;
                double opacity = 1.0;
                double sizeFrac = 0.45;
                string? pathD  = null;
                string location = "bottom-right";
                try
                {
                    var res = System.Windows.Application.Current?.Resources;
                    if (res != null)
                    {
                        if (res["Theme.DnsBadgeColor"]    is System.Drawing.Color dc) themeColor = dc;
                        if (res["Theme.DnsBadgeOpacity"]  is double op)               opacity    = op;
                        if (res["Theme.DnsBadgeSize"]     is double sz)               sizeFrac   = sz;
                        if (res["Theme.DnsBadgeLocation"] is string loc && !string.IsNullOrWhiteSpace(loc)) location = loc;
                        pathD = res["Theme.DnsBadgePath"] as string;
                    }
                }
                catch { }
                opacity  = Math.Clamp(opacity, 0.05, 1.0);
                sizeFrac = Math.Clamp(sizeFrac, 0.1, 1.0);
                int alpha = (int)Math.Round(255 * opacity);

                float bs = S * (float)sizeFrac;       // badge box size
                float sc = bs / 24f;                  // shape is authored on a 24-unit grid
                float inset = S * 0.02f;
                float free = S - bs;
                // Location → badge box top-left. Vertical: top/middle/bottom; horizontal: left/center/right.
                (float bx, float by) = LocateBadge(location, inset, free);

                var shield = SvgPathParser.Parse(string.IsNullOrWhiteSpace(pathD) ? DefaultDnsBadgePath : pathD)
                           ?? SvgPathParser.Parse(DefaultDnsBadgePath);
                if (shield != null)
                {
                    using (shield)
                    {
                        shield.Transform(new System.Drawing.Drawing2D.Matrix(sc, 0, 0, sc, bx, by));
                        int rimAlpha = (int)Math.Round(210 * opacity);
                        using (var halo = new System.Drawing.Pen(
                                   System.Drawing.Color.FromArgb(rimAlpha, ColBg.R, ColBg.G, ColBg.B), S * 0.05f)
                            { LineJoin = System.Drawing.Drawing2D.LineJoin.Round })
                            g.DrawPath(halo, shield);
                        using (var fill = new System.Drawing.SolidBrush(
                                   System.Drawing.Color.FromArgb(alpha, themeColor.R, themeColor.G, themeColor.B)))
                            g.FillPath(fill, shield);
                    }
                }
            }

            int[] sizes = { 256, 48, 32, 16 };
            using var ms = new System.IO.MemoryStream();
            WriteMultiSizeIco(ms, canvas, sizes);
            ms.Position = 0;
            return new System.Drawing.Icon(ms);
        }

        /// <summary>Map a location keyword to the badge box's top-left, given the edge inset and the
        /// free space (icon size − badge size). Horizontal: left/center/right; vertical: top/middle/bottom.
        /// "center" (no side words) centres both axes.</summary>
        private static (float bx, float by) LocateBadge(string location, float inset, float free)
        {
            location = (location ?? "").ToLowerInvariant();
            float h = location.Contains("left")  ? inset
                    : location.Contains("right") ? free - inset
                    :                              free / 2f;
            float v = location.Contains("top")    ? inset
                    : location.Contains("bottom") ? free - inset
                    :                               free / 2f;
            return (h, v);
        }

        private static void WriteMultiSizeIco(System.IO.Stream s,
            System.Drawing.Bitmap src, int[] sizes)
        {
            // Pre-render each size as PNG bytes
            var frames = new List<byte[]>();
            foreach (var sz in sizes)
            {
                using var scaled = new System.Drawing.Bitmap(sz, sz);
                using (var g = System.Drawing.Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode     = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.DrawImage(src, 0, 0, sz, sz);
                }
                using var ms2 = new System.IO.MemoryStream();
                scaled.Save(ms2, System.Drawing.Imaging.ImageFormat.Png);
                frames.Add(ms2.ToArray());
            }

            int n = sizes.Length;
            int headerSize = 6 + n * 16; // ICONDIR + n × ICONDIRENTRY

            using var w = new System.IO.BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
            // ICONDIR
            w.Write((short)0); // reserved
            w.Write((short)1); // type: icon
            w.Write((short)n); // count

            // Write ICONDIRENTRY for each frame
            int offset = headerSize;
            for (int i = 0; i < n; i++)
            {
                int sz = sizes[i];
                w.Write((byte)(sz >= 256 ? 0 : sz)); // width  (0 = 256)
                w.Write((byte)(sz >= 256 ? 0 : sz)); // height (0 = 256)
                w.Write((byte)0);                    // colour count
                w.Write((byte)0);                    // reserved
                w.Write((short)1);                   // colour planes
                w.Write((short)32);                  // bits per pixel
                w.Write(frames[i].Length);           // data size
                w.Write(offset);                     // offset
                offset += frames[i].Length;
            }

            // Write pixel data
            foreach (var frame in frames)
                w.Write(frame);
        }

        // ── Renderer - shield + chevron + optional badge ──────────────────
        private static System.Drawing.Bitmap RenderIcon(int S, int activeCount)
        {
            var bmp = new System.Drawing.Bitmap(S, S, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.SmoothingMode   = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
            g.Clear(System.Drawing.Color.Transparent);

            float sc = S / 24f;
            float X(float x) => x * sc;
            float Y(float y) => y * sc;

            // Read theme colours - Accent (idle), Success (active), TextMuted (idle rim)
            // WPF resources are Colors; convert to System.Drawing.Color
            System.Drawing.Color ToDrawing(string key, System.Drawing.Color fallback)
            {
                try
                {
                    var res = System.Windows.Application.Current?.Resources[key];
                    if (res is System.Windows.Media.Color mc)
                        return System.Drawing.Color.FromArgb(mc.A, mc.R, mc.G, mc.B);
                    if (res is System.Windows.Media.SolidColorBrush scb)
                        return System.Drawing.Color.FromArgb(
                            scb.Color.A, scb.Color.R, scb.Color.G, scb.Color.B);
                }
                catch { }
                return fallback;
            }

            bool active = activeCount > 0;

            // Always the same dark shield - chevron colour is the only thing that changes,
            // mirroring the ShieldChevronBrush logic in the main window title bar.
            var colShieldFill = ToDrawing("CardBg",      System.Drawing.Color.FromArgb( 22,  27,  34));
            var colShieldRim  = ToDrawing("BorderColor", System.Drawing.Color.FromArgb( 48,  54,  61));
            var colChevronOn  = ToDrawing("Accent",      System.Drawing.Color.FromArgb( 88, 166, 255)); // connected
            var colChevronOff = ToDrawing("TextMuted",   System.Drawing.Color.FromArgb(110, 118, 129)); // idle

            // ── Shield path ─────────────────────────────────────────────────
            var shield = new System.Drawing.Drawing2D.GraphicsPath();
            shield.AddLine   (X(12), Y(1),    X(22), Y(5));
            shield.AddLine   (X(22), Y(5),    X(22), Y(13));
            shield.AddBezier (X(22), Y(13),   X(22), Y(18.5f), X(17.5f), Y(22.5f), X(12), Y(24));
            shield.AddBezier (X(12), Y(24),   X(6.5f), Y(22.5f), X(2), Y(18.5f),  X(2),  Y(13));
            shield.AddLine   (X(2),  Y(13),   X(2),  Y(5));
            shield.CloseFigure();

            // Same dark shield in both states
            using (var fill = new System.Drawing.SolidBrush(colShieldFill))
                g.FillPath(fill, shield);
            using (var rim = new System.Drawing.Pen(colShieldRim, X(1.2f)))
                g.DrawPath(rim, shield);

            // Chevron: grey when no connection, Accent colour when connected
            using var pen = new System.Drawing.Pen(active ? colChevronOn : colChevronOff, X(2.2f))
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap   = System.Drawing.Drawing2D.LineCap.Round,
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
            };
            var chevron = new System.Drawing.PointF[]
            {
                new(X(7f),  Y(9.5f)),
                new(X(12f), Y(15f)),
                new(X(17f), Y(9.5f)),
            };
            g.DrawLines(pen, chevron);

            shield.Dispose();
            return bmp;
        }
        }
    }

    // Flat dark renderer - no gradients, no bright highlights
    internal class DarkMenuRenderer : System.Windows.Forms.ToolStripRenderer
    {
        // All colours read from Application.Resources at render time so theme hot-swap works
        private static System.Drawing.Color Res(string key, System.Drawing.Color fallback)
        {
            try
            {
                if (System.Windows.Application.Current?.Resources[key] is System.Drawing.Color c)
                    return c;
            }
            catch { }
            return fallback;
        }

        private static System.Drawing.Color Bg     => Res("Theme.TrayBgColor",          System.Drawing.Color.FromArgb(22,  27,  34));
        private static System.Drawing.Color Hov    => Res("Theme.TrayHoverColor",       System.Drawing.Color.FromArgb(48,  54,  61));
        private static System.Drawing.Color Sep    => Res("Theme.TrayBorderColor",      System.Drawing.Color.FromArgb(48,  54,  61));
        private static System.Drawing.Color ImgCol => Res("Theme.TrayImageMarginColor", System.Drawing.Color.FromArgb(16,  21,  28));
        private static System.Drawing.Color Txt    => Res("Theme.TrayTextColor",        System.Drawing.Color.FromArgb(230, 237, 243));

        protected override void OnRenderToolStripBackground(System.Windows.Forms.ToolStripRenderEventArgs e)
            => e.Graphics.Clear(Bg);

        protected override void OnRenderImageMargin(System.Windows.Forms.ToolStripRenderEventArgs e)
        {
            using var b = new System.Drawing.SolidBrush(ImgCol);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderMenuItemBackground(System.Windows.Forms.ToolStripItemRenderEventArgs e)
        {
            var color = e.Item.Selected ? Hov : Bg;
            using var b = new System.Drawing.SolidBrush(color);
            e.Graphics.FillRectangle(b, new System.Drawing.Rectangle(System.Drawing.Point.Empty, e.Item.Size));
        }

        protected override void OnRenderItemText(System.Windows.Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.ForeColor != System.Drawing.Color.Empty
                          && e.Item.ForeColor != System.Drawing.SystemColors.ControlText
                        ? e.Item.ForeColor
                        : Txt;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(System.Windows.Forms.ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new System.Drawing.Pen(Sep);
            e.Graphics.DrawLine(pen, 4, y, e.Item.Width - 4, y);
        }

        protected override void OnRenderToolStripBorder(System.Windows.Forms.ToolStripRenderEventArgs e)
        {
            using var pen = new System.Drawing.Pen(Sep);
            e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        }
    }
}
