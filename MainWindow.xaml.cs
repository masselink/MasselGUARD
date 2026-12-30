using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using MasselGUARD.Infrastructure;
using MasselGUARD.Models;
using MasselGUARD.Services;
using MasselGUARD.ViewModels;

namespace MasselGUARD
{
    public partial class MainWindow : Window
    {
        // ── Services (shared across the application lifetime) ─────────────────
        internal readonly ConfigService  ConfigSvc;
        internal readonly LogService     LogSvc;
        internal readonly WiFiService    WifiSvc;
        internal readonly TunnelService  TunnelSvc;
        internal readonly RuleEngine     RuleEngine;
        internal readonly ScriptService  ScriptSvc;
        internal readonly Services.HistoryService     HistorySvc;
        internal readonly Services.IKillSwitchOps       KillSwitchSvc;
        internal readonly Services.PrivilegedBackend    Backend;

        // ── ViewModel ─────────────────────────────────────────────────────────
        internal readonly MainViewModel _vm;

        // ── Activity-log collapse state ───────────────────────────────────────
        private bool _logPanelVisible = true;

        // Cap for the Tunnels/DNS and WiFi/log list rows so they stay compact (≈ one panel's worth)
        // rather than stretching to fill a tall window; longer lists scroll within the card.
        private const double ListRowMaxHeight = 240;
        // Width of the activity log's Time column. MUST match the Time column in the log's header
        // bar (MainWindow.xaml, LogContent) so the Event text lines up under the "Event" header.
        private double _logTimeWidth = 70;   // Time slot width - measured from the log font in RebuildLog

        // ── Content-driven window sizing ──────────────────────────────────────
        // Coalesced request to re-measure the content and set MinHeight (and optionally snap Height)
        // so the window fits its visible sections: no controls can be clipped by dragging smaller,
        // and hiding a section (charts / a panel) shrinks the window instead of leaving dead space.
        private bool _sizeSyncQueued;
        private bool _sizeSyncSnap;

        // ── Column sort state ─────────────────────────────────────────────────
        private string _tunnelSortCol = "";   // "" = natural / insertion order
        private bool   _tunnelSortAsc = true;
        private string _ruleSortCol   = "";
        private bool   _ruleSortAsc   = true;

        /// <summary>Show or hide the activity log panel. Called by the title-bar toggle and by Settings.</summary>
        public void SetLogPanelVisible(bool visible)
        {
            if (_logPanelVisible == visible) return;
            _logPanelVisible = visible;
            // Layout (which column widths collapse, whether WiFi rules widen, ☰ visibility) depends
            // on the feature flags too - the DNS panel keeps the right column even when the log hides.
            UpdateContentLayout();
        }

        // ── Window state (maximize / restore) ────────────────────────────────
        private bool _reallyClosing = false;

        private void MinimizeBtn_Click(object sender, RoutedEventArgs e)
            => WindowState = WindowState.Minimized;

        private void MaximizeBtn_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            bool maximized = WindowState == WindowState.Maximized;
            // Toggle the vector glyphs (never overwrite Content with a text character - that renders
            // small and off-baseline next to the minimize/close paths).
            if (MaxGlyph != null)     MaxGlyph.Visibility     = maximized ? Visibility.Collapsed : Visibility.Visible;
            if (RestoreGlyph != null) RestoreGlyph.Visibility = maximized ? Visibility.Visible    : Visibility.Collapsed;
            if (MaximizeBtn != null)  MaximizeBtn.ToolTip     = Lang.T(maximized ? "TooltipRestore" : "TooltipMaximize");
            if (OuterBorder != null)
            {
                OuterBorder.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
                if (maximized)
                    OuterBorder.CornerRadius = new CornerRadius(0);
                else
                    OuterBorder.SetResourceReference(Border.CornerRadiusProperty, "Theme.CornerRadius");
            }
        }

        // ── WPF Taskbar visibility ─────────────────────────────────────────────
        private const int GWL_EXSTYLE      = -20;
        private const int WS_EX_APPWINDOW  = 0x00040000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        [DllImport("user32.dll")] private static extern int  GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] private static extern int  SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);

        // ── Taskbar icon refresh ────────────────────────────────────────────────
        // Window.Icon alone updates the title bar / Alt-Tab thumbnail, but the taskbar
        // button's icon is cached from window creation and doesn't reliably re-fetch it.
        // WM_SETICON only sets the per-instance icon; Explorer's taskband re-registration
        // (triggered by the ShowInTaskbar toggle in RefreshTaskbarButtonIcon) reads the
        // WINDOW CLASS's own icon slot instead, which WM_SETICON never touches - so both
        // have to be updated for the taskbar button to actually pick up the new icon.
        private const int WM_SETICON   = 0x0080;
        private const int ICON_SMALL   = 0;
        private const int ICON_BIG     = 1;
        private const int GCLP_HICON   = -14;
        private const int GCLP_HICONSM = -34;
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SetClassLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        public MainWindow()
        {
            // ── Bootstrap services ────────────────────────────────────────────
            ConfigSvc  = new ConfigService();
            ConfigSvc.Load();

            LogSvc     = new LogService();
            LogSvc.SetLevel(ConfigSvc.Config.LogLevelSetting);
            try
            {
                var logPath = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "MasselGUARD", "masselguard.log");
                LogSvc.InitPersistence(logPath, ConfigSvc.Config.MaxLogSizeKB, ConfigSvc.Config.ClearLogOnStart);
                System.Threading.Tasks.Task.Run(() => Services.InstallFiles.CleanupOld(AppContext.BaseDirectory));   // leftovers of an install that replaced files in use
            }
            catch { /* logging must never break startup */ }

            // Feature masters: a disabled Activity-log / Charts area stops the service writing.
            LogSvc.Enabled = ConfigSvc.Config.ActivityLogEnabled;

            ScriptSvc      = new ScriptService();
            HistorySvc     = new Services.HistoryService();
            HistorySvc.CaptureEnabled = ConfigSvc.Config.ChartsEnabled;
            HistorySvc.Load();
            HistorySvc.LoadSsid();
            HistorySvc.LoadDns();
            Backend        = Services.PrivilegedBackend.Select(LogSvc);
            KillSwitchSvc  = Backend.KillSwitch;
            TunnelSvc      = new TunnelService(LogSvc, ScriptSvc, HistorySvc, Backend.KillSwitch, Backend.Tunnels);
            WifiSvc        = new WiFiService();
            RuleEngine     = new RuleEngine();

            // ── Build ViewModel ───────────────────────────────────────────────
            _vm = new MainViewModel(ConfigSvc, TunnelSvc, LogSvc, WifiSvc, RuleEngine, HistorySvc, Backend.Dns, Backend.Hold);

            // ── Wire ViewModel → View dialog requests ─────────────────────────
            _vm.AddTunnelRequested    += OnAddTunnel;
            _vm.EditTunnelRequested   += OnEditTunnel;
            _vm.DeleteTunnelRequested += OnDeleteTunnel;
            System.Threading.Tasks.Task.Run(PruneServiceStore);   // drop stored configs of tunnels that no longer exist
            StartAutomationSync();
            _vm.QuickConnectRequested += OnQuickConnect;
            _vm.OpenSettingsRequested += OnOpenSettings;
            _vm.StatusTick            += OnStatusTick;

            InitializeComponent();
            DataContext = _vm;

            // Override the lang-bound title with the real assembly version so Task Manager
            // and the taskbar always show the current version without updating lang files.
            // Kept in step with the theme's app name (see UpdateWindowTitle) for the same
            // reason as the tray tooltip - Window.Title is what Alt-Tab / taskbar hover /
            // Task Manager actually read, independent of the custom in-window title bar.
            UpdateWindowTitle();

            // ── Startup ───────────────────────────────────────────────────────
            Loaded += OnLoaded;
        }

        // ── Windows message hook - live theme / accent updates ────────────────
        private const int WM_SETTINGCHANGE = 0x001A;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)
                      ?.AddHook(WndProc);
            RefreshBypassShortcut();   // the window handle exists now: register the system-wide hotkey if configured
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == BypassHotkeyId)
            {
                handled = true;
                BypassDnsNow();   // system-wide bypass shortcut (BypassShortcutGlobal)
                return IntPtr.Zero;
            }
            if (msg == WM_SETTINGCHANGE && lParam != IntPtr.Zero)
            {
                string? change = Marshal.PtrToStringAuto(lParam);
                // "ImmersiveColorSet" fires on accent-colour change and dark/light mode switch
                if (change is "ImmersiveColorSet" && ConfigSvc.Config.ActiveTheme is "__system__" or "" or null)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        ApplyThemeFromConfig();
                        // Re-colour footer labels - Accent may have changed
                        UpdateFooterLabel();
                    });
                }
            }
            return IntPtr.Zero;
        }

        // ── Loaded ────────────────────────────────────────────────────────────
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ForceTaskbarButton();

            // Gate the tunnel UI to the feature-module flags (DNS-only hides the tunnel area).
            ApplyFeatureVisibility();
            RebuildDnsPanel();

            // Remove any stale kill-switch firewall rules left from a previous crash
            KillSwitchSvc.CleanupStaleRules();
            // Kill switch mode "Always": block traffic outside a tunnel from startup (issue #75), and follow the setting.
            ApplyStandingBlock();
            ConfigSvc.ConfigChanged += ApplyStandingBlock;

            // Log level from config
            LogSvc.SetLevel(ConfigSvc.Config.LogLevelSetting);

            LogSvc.Ok(Lang.T("LogAppStarted"));
            WriteDebugStartupBlock();

            // A local tunnel is hosted by a Windows service running as LocalSystem, which cannot
            // read files inside a per-user cloud-synced folder (OneDrive) - the tunnel then dies
            // with "Element not found". Warn if we're running from such a location. Deferred so
            // the main window paints first.
            Dispatcher.BeginInvoke(new Action(WarnIfCloudSyncedLocation),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            // Orphaned WireGuardTunnel$ services (crash / improper-shutdown debris): note them in the
            // log once at startup; they're listed + removable in Settings → Diagnostics.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var orphans = GetOrphanedServices();
                if (orphans.Count > 0)
                    LogSvc.Warn($"{orphans.Count} orphaned WireGuardTunnel$ service(s) found. " +
                                "Use Settings > Diagnostics to remove them.");
            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            // Subscribe to log service and render existing entries
            LogSvc.EntryAdded += AppendLogEntry;
            RebuildLog();

            // Restore saved log-panel visibility (default true)
            if (!ConfigSvc.Config.ShowActivityLog)
                SetLogPanelVisible(false);

            // Apply info section mode
            ApplyInfoSectionMode();

            // Restore or initialise column widths
            InitColumnWidths();
            PreviewKeyDown += MainWindow_PreviewKeyDown;   // Ctrl+Alt+D (default, configurable) = quick DNS bypass

            // Update footer
            UpdateFooterLabel();

            // Apply language-change refresh
            Lang.Instance.LanguageChanged += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                _vm.RebuildTunnelList();
                UpdateFooterLabel();
                UpdateWindowTitle();
                UpdateTunnelLabel();
                UpdateHiddenCountBadge();
                UpdateStatusBarCentre();
                RebuildLog();
            });

            // Theme change: rebuild tunnel list so colours/badges/status render correctly,
            // also rebuild group tabs for contrast recalculation
            ThemeManager.Instance.ThemeChanged += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                // Re-apply font override - Load() resets Theme.FontFamily from the theme
                // definition, so the override must be re-stamped after every theme change.
                ThemeManager.ApplyFontOverride(
                    ConfigSvc.Config.FontOverrideEnabled,
                    ConfigSvc.Config.FontOverrideFamily,
                    ConfigSvc.Config.FontOverrideSize);

                // Icons first, each step isolated: they used to run last, so any exception in the
                // heavy rebuilds below skipped them and the previous theme's icons stayed on screen
                // after switching to a theme that has none.
                void Step(Action a) { try { a(); } catch (Exception ex) { LogSvc.Debug($"[Theme] refresh step failed: {ex.Message}"); } }
                Step(RefreshThemeIcons);          // swap in / out any custom section icons
                Step(RefreshSectionToggleButtons);// re-resolve the toggle glyph colours + slash state
                Step(UpdateTaskbarIcon);
                Step(UpdateWindowTitle);

                Step(_vm.RebuildTunnelList);
                Step(RebuildTunnelGroups);
                Step(RefreshWifiRulesPanel);
                Step(UpdateStatusBarCentre);
                Step(UpdateFooterLabel);
                Step(UpdateShieldChevron);
                Step(NotifyAllBadges);
                Step(ApplyGroupFilter);
                Step(RebuildLog);   // re-resolve brush colours after accent/theme change
                Step(() => RefreshInfoSection());   // re-derive timeline colours from the new theme
            });

            // Theme: apply on startup based on UseCustomTheme + SystemThemeMode
            ApplyThemeFromConfig();
            RefreshThemeIcons();

            // Close any history entries that are still open but whose tunnel is no longer
            // running - catches crashes, force-kills, and tunnels deleted while the app was off.
            HistorySvc.CloseStaleHistoryEntries(name =>
            {
                var stored = ConfigSvc.Config.Tunnels
                    .FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                return stored != null && TunnelSvc.IsActive(stored);
            });

            // Build initial tunnel list
            _vm.RebuildTunnelList();
            RebuildTunnelGroups();
            RefreshWifiRulesPanel();
            UpdateStatusBarCentre();
            ApplyPolicyGating();

            // History follows the primary network (subscribe before the first evaluation below)
            _vm.PrimaryNetworkChanged += OnPrimaryNetworkChanged;

            // WiFi - single consolidated handler: label + rule evaluation
            WifiSvc.SsidChanged += OnWifiChanged;
            WifiSvc.Start();

            // Query initial state; retry with timer until SSID found
            TryUpdateWifi();
            // Wired + Wi-Fi: evaluate the connected networks once now (a wired-only PC has no SSID event
            // to trigger it) and keep following Windows network changes (debounced).
            _vm.EvaluateNetworkNow();
            _vm.StartNetworkWatching();
            var retryTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(800)
            };
            int retryCount = 0;
            retryTimer.Tick += (_, _) =>
            {
                retryCount++;
                if (WifiSvc.CurrentSsid != null || retryCount >= 5)
                {
                    retryTimer.Stop();
                    // Connect the "connect on start" tunnel now - AFTER the WiFi rule / default-action
                    // evaluation above has settled - so a rule or default action doesn't undo it.
                    ConnectStartupTunnels();
                }
                else
                    TryUpdateWifi();
            };
            retryTimer.Start();

            // Show badge immediately if a newer version was already known from a previous run
            RefreshUpdateBadge();

            // Background update check (frequency-based) - also refreshes the badge when done
            if (ShouldCheckForUpdates())
                _ = CheckForUpdatesAsync(silent: true);

            // Running the x64 build emulated on an ARM64 PC - offer a one-click switch to the
            // native ARM64 build (unless the user chose "Don't remind me"). Local tunnels can't
            // work under emulation, so this is worth surfacing proactively.
            if (!ConfigSvc.Config.ArmSwitchDismissed && TunnelDll.ArchSupportError() != null)
                _ = OfferArm64SwitchAsync();

            // Managed Portable + different version → offer to overwrite installed version
            if (AppRunMode == AppRunModeKind.ManagedPortable)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    var installed = GetInstalledPath();
                    if (installed == null) return;
                    string installedExe = System.IO.Path.Combine(installed, "MasselGUARD.exe");
                    if (!System.IO.File.Exists(installedExe)) return;
                    try
                    {
                        // Compare on the FULL version - base (major.minor.patch) AND build stamp.
                        // The installed exe's build stamp lives in its ProductVersion / Informational
                        // version (FileVersion is only padded "4.2.0.0"), so read that; fall back to
                        // FileVersion when it's absent (older/IDE builds).
                        var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(installedExe);
                        string installedFull = !string.IsNullOrWhiteSpace(fvi.ProductVersion)
                            ? fvi.ProductVersion
                            : (fvi.FileVersion ?? "0.0.0");
                        string currentFull = UpdateChecker.FullVersionString;

                        var (cVer, cBuild) = SplitVersion(currentFull);
                        var (iVer, iBuild) = SplitVersion(installedFull);

                        // Identical copy (same base version AND same build stamp) → nothing to do.
                        // This is what stops the prompt reappearing right after an overwrite.
                        if (NormaliseVersion(cVer) == NormaliseVersion(iVer) && cBuild == iBuild)
                            return;

                        // "Newer" is decided by the base version first; when the bases are equal,
                        // by the build stamp (a YYMMDDHHMM timestamp - parse as long, it exceeds int).
                        bool currentIsNewer;
                        if (NormaliseVersion(cVer) != NormaliseVersion(iVer))
                            currentIsNewer = IsVersionNewer(cVer, iVer);
                        else
                        {
                            long.TryParse(cBuild, out long cb);
                            long.TryParse(iBuild, out long ib);
                            currentIsNewer = cb > ib;
                        }

                        static string Fmt(string ver, string build)
                            => string.IsNullOrEmpty(build) ? $"v{ver}" : $"v{ver} (build {build})";
                        string curStr = Fmt(cVer, cBuild);
                        string insStr = Fmt(iVer, iBuild);

                        string msg = Lang.T(currentIsNewer ? "UpdateInstalledNewer" : "UpdateInstalledDiffers", curStr, insStr);

                        if (ShowThemedYesNo(msg, Lang.T("UpdateInstalledTitle")))
                            RunInstallPublic();
                    }
                    catch { }
                }));

            // Portable install prompt (shown when running standalone/portable)
            if (AppRunMode == AppRunModeKind.Standalone &&
                !ConfigSvc.Config.SuppressPortableUpdatePrompt)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
                    new Action(ShowPortableInstallPrompt));

            // Show wizard on first run OR when running a newer version than last wizard run
            bool isUpgrade = !ConfigSvc.IsFirstRun &&
                !string.IsNullOrEmpty(ConfigSvc.Config.LastRunVersion) &&
                UpdateChecker.IsNewerVersion(ConfigSvc.Config.LastRunVersion) == false &&
                IsVersionNewer(UpdateChecker.CurrentVersionString,
                    ConfigSvc.Config.LastRunVersion ?? "0.0.0");

            if (ConfigSvc.IsFirstRun || isUpgrade)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    var wiz = new Views.WizardWindow(this, isUpgrade) { Owner = this };
                    wiz.ShowDialog();
                    // Record the version that completed the wizard
                    ConfigSvc.Config.LastRunVersion = UpdateChecker.CurrentVersionString;
                    ConfigSvc.Save();
                }));
        }

        // ── Taskbar visibility ────────────────────────────────────────────────
        private void ForceTaskbarButton()
        {
            var helper = new WindowInteropHelper(this);
            int style  = GetWindowLong(helper.Handle, GWL_EXSTYLE);
            style |=  WS_EX_APPWINDOW;
            style &= ~WS_EX_TOOLWINDOW;
            SetWindowLong(helper.Handle, GWL_EXSTYLE, style);
        }

        // ── Activity log rendering ────────────────────────────────────────────
        private void AppendLogEntry(LogEntry entry)
        {
            // When called from RebuildLog() we're already on the UI thread - run synchronously
            // so that rapid successive RebuildLog() calls (language + theme change on save)
            // don't queue up stacked BeginInvoke batches that produce duplicate entries.
            void AddToDoc()
            {
                // Two-column Time | Event table - wrapped lines stay under Event (see Views.LogTable).
                Views.LogTable.Prepend(LogDocument, BuildLogRow(entry));
                LogBox.ScrollToHome();
                LogCountLabel.Text = LogSvc.Count.ToString();
            }

            if (Dispatcher.CheckAccess())
                AddToDoc();
            else
                Dispatcher.BeginInvoke(AddToDoc);
        }

        private System.Windows.Documents.Paragraph BuildLogRow(LogEntry entry)
        {
            Brush tsBrush;
            try
            {
                var col = (System.Windows.Media.Color)FindResource("Theme.LogTimestampColor");
                tsBrush = new SolidColorBrush(col);
            }
            catch { tsBrush = (Brush)FindResource("TextMuted"); }

            // Ok events (Connected, Disconnected, …) shown in Accent (Windows theme colour)
            Brush msgBrush = entry.Level switch
            {
                LogLevel.Ok    => SafeBrush("Accent"),
                LogLevel.Warn  => SafeBrush("Danger"),
                LogLevel.Info  => SafeBrush("Accent"),
                _              => SafeBrush("TextMuted"),
            };
            return Views.LogTable.BuildRow(entry, tsBrush, msgBrush, _logTimeWidth);
        }

        private Brush SafeBrush(string key)
        {
            try { return (Brush)FindResource(key); }
            catch { return System.Windows.Media.Brushes.Gray; }
        }

        private void RebuildLog()
        {
            // Time slot + header column follow the current log font (theme / font-size changes rebuild).
            _logTimeWidth = Views.LogTable.TimeWidth(LogBox);
            if (LogTimeHeaderCol != null) LogTimeHeaderCol.Width = new GridLength(_logTimeWidth);
            // One batched edit (newest first) - see LogTable.Fill.
            Views.LogTable.Fill(LogBox,
                Enumerable.Reverse(LogSvc.Entries).Select(BuildLogRow).ToList());
            LogBox.ScrollToHome();
            LogCountLabel.Text = LogSvc.Count.ToString();
        }

        // ── Tunnel group tab strip (UI-only - ViewModel owns data) ────────────
        private string _activeGroup    = "";   // empty = pick first visible on first build
        private bool   _showAllOverride = false;

        public void RebuildTunnelGroupsPublic() => RebuildTunnelGroups();

        private void RebuildTunnelGroups()
        {
            TunnelTabButtons.Children.Clear();
            var all     = _vm.TunnelList;
            if (TunnelTotalCount != null) TunnelTotalCount.Text = all.Count.ToString();
            var groups  = ConfigSvc.Config.TunnelGroups;
            var hidden  = ConfigSvc.Config.HiddenTabs;
            var defGrp  = ConfigSvc.Config.DefaultGroup ?? "";

            // On first build, select DefaultGroup if set, else first visible group
            if (string.IsNullOrEmpty(_activeGroup))
            {
                _activeGroup = !string.IsNullOrEmpty(defGrp) ? defGrp
                    : groups.FirstOrDefault(g => !hidden.Contains(g.Name))?.Name
                    ?? (hidden.Contains("Uncategorized") ? "" : "Uncategorized");
            }

            int CountFor(string tag) => tag switch
            {
                "All"           => all.Count,
                "Uncategorized" => all.Count(t =>
                    string.IsNullOrEmpty(t.Group) ||
                    !groups.Any(g => g.Name == t.Group)),
                _               => all.Count(t => t.Group == tag),
            };

            void AddTab(string label, string tag, string? colour = null)
            {
                int  count  = CountFor(tag);
                bool active = tag == _activeGroup;

                // Resolve group colour and compute contrast foreground
                System.Windows.Media.Brush? tabBg = null;
                System.Windows.Media.Brush? tabFg = null;
                if (!string.IsNullOrEmpty(colour))
                {
                    try
                    {
                        System.Windows.Media.Color? resolvedColor = null;

                        if (colour.StartsWith("#"))
                        {
                            // Hex colour string - parse directly
                            var parsed = (System.Windows.Media.Color)
                                System.Windows.Media.ColorConverter.ConvertFromString(colour);
                            tabBg         = new System.Windows.Media.SolidColorBrush(parsed);
                            resolvedColor = parsed;
                        }
                        else
                        {
                            // Theme resource key - resolve via FindResource
                            var res = TryFindResource(colour);
                            if (res is System.Windows.Media.SolidColorBrush scbRes)
                            {
                                tabBg         = scbRes;
                                resolvedColor = scbRes.Color;
                            }
                            else if (res is System.Windows.Media.Color colorRes)
                            {
                                tabBg         = new System.Windows.Media.SolidColorBrush(colorRes);
                                resolvedColor = colorRes;
                            }
                        }

                        // Compute contrast foreground from resolved colour
                        if (resolvedColor.HasValue)
                        {
                            var c = resolvedColor.Value;
                            // Relative luminance (sRGB)
                            double Linearise(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
                            double L = 0.2126 * Linearise(c.R / 255.0)
                                     + 0.7152 * Linearise(c.G / 255.0)
                                     + 0.0722 * Linearise(c.B / 255.0);
                            tabFg = L > 0.179
                                ? System.Windows.Media.Brushes.Black
                                : System.Windows.Media.Brushes.White;
                        }
                    }
                    catch { }
                }

                bool hideCount = ConfigSvc.Config.AlwaysHideTunnelCount;

                // For tabs without a custom colour, compute contrast against the window background
                // so text is always readable in both dark and light themes
                if (tabFg == null)
                {
                    try
                    {
                        var winBg = FindResource("WindowBg") as SolidColorBrush;
                        if (winBg != null)
                        {
                            var c = winBg.Color;
                            double Linearise2(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
                            double L = 0.2126 * Linearise2(c.R / 255.0)
                                     + 0.7152 * Linearise2(c.G / 255.0)
                                     + 0.0722 * Linearise2(c.B / 255.0);
                            // In light themes (L > 0.4), use dark text; in dark themes, use themed text
                            if (L > 0.4)
                                tabFg = active
                                    ? (Brush)FindResource("Accent")
                                    : new SolidColorBrush(Color.FromRgb(30, 30, 30));
                        }
                    }
                    catch { }
                }
                var btn = new Button
                {
                    Content         = hideCount ? label : $"{label}  {count}",
                    Tag             = tag,
                    Style           = (Style)FindResource("FlatBtn"),
                    BorderThickness = new Thickness(0, 0, 0, active ? 2 : 0),
                    Padding         = new Thickness(8, 2, 8, 2),
                    FontWeight      = active ? FontWeights.Bold : FontWeights.Normal,
                    Margin          = new Thickness(0, 0, 2, 0),
                };
                btn.SetResourceReference(FontSizeProperty, "Theme.FontSize.Tiny");

                // Theme-derived colours use dynamic resource references so the tabs
                // (including the selected one) restyle with theme switches and live
                // Theme Builder edits - FindResource would freeze a snapshot of the
                // brush at build time. Group-specific colours stay literal.
                if (active && tabBg != null)  btn.Background = tabBg;
                else if (active)              btn.SetResourceReference(BackgroundProperty, "Surface");
                else                          btn.Background = tabBg ?? Brushes.Transparent;

                if (!active)                  btn.BorderBrush = Brushes.Transparent;
                else if (tabBg != null)       btn.BorderBrush = tabBg;
                else                          btn.SetResourceReference(BorderBrushProperty, "Accent");

                if (tabFg != null)            btn.Foreground = tabFg;
                else                          btn.SetResourceReference(ForegroundProperty, active ? "Accent" : "TextMuted");
                btn.Click += TunnelTab_Click;
                btn.AllowDrop = true;
                btn.DragOver  += TunnelTabDragOver;
                btn.Drop      += TunnelTabDrop;
                TunnelTabButtons.Children.Add(btn);
            }

            bool hideEmpty = ConfigSvc.Config.HideEmptyGroups;

            // Custom groups - skip hidden (unless override) and empty (if toggle on)
            foreach (var g in groups)
            {
                if (!_showAllOverride && hidden.Contains(g.Name)) continue;
                if (hideEmpty && CountFor(g.Name) == 0) continue;
                AddTab(g.Name, g.Name, string.IsNullOrEmpty(g.Color) ? null : g.Color);
            }

            // Uncategorized - skip if hidden (unless override) or empty (if toggle on)
            bool uncatHidden = !_showAllOverride && hidden.Contains("Uncategorized");
            bool uncatEmpty  = hideEmpty && CountFor("Uncategorized") == 0;
            if (!uncatHidden && !uncatEmpty)
                AddTab(Lang.T("TabUncategorized"), "Uncategorized");

            // If active group is no longer visible (hidden or empty), fall to first visible
            bool IsTabVisible(string tag) {
                if (tag == "Uncategorized")
                    return (_showAllOverride || !hidden.Contains("Uncategorized"))
                        && (!hideEmpty || CountFor("Uncategorized") > 0);
                var g2 = groups.FirstOrDefault(g => g.Name == tag);
                if (g2 == null) return false;
                return (_showAllOverride || !hidden.Contains(tag))
                    && (!hideEmpty || CountFor(tag) > 0);
            }

            if (!IsTabVisible(_activeGroup))
            {
                var first = groups.FirstOrDefault(g => IsTabVisible(g.Name));
                _activeGroup = first?.Name
                    ?? (IsTabVisible("Uncategorized") ? "Uncategorized" : "");
            }

            ApplyGroupFilter();
            UpdateHiddenCountBadge();
        }

        private void TunnelTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag)
            {
                _activeGroup = tag;
                RebuildTunnelGroups();
            }
        }

        private void HiddenCountBtn_Click(object sender, RoutedEventArgs e)
        {
            _showAllOverride = !_showAllOverride;
            if (!_showAllOverride)
            {
                var hidden    = ConfigSvc.Config.HiddenTabs;
                var groups    = ConfigSvc.Config.TunnelGroups;
                bool hideEmpty = ConfigSvc.Config.HideEmptyGroups;
                // If active group is now invisible, pick first visible
                bool stillVisible = _activeGroup == "Uncategorized"
                    ? !hidden.Contains("Uncategorized") && (!hideEmpty || _vm.TunnelList.Any(t => string.IsNullOrEmpty(t.Group) || !groups.Any(g=>g.Name==t.Group)))
                    : !hidden.Contains(_activeGroup) && (!hideEmpty || _vm.TunnelList.Any(t=>t.Group==_activeGroup));
                if (!stillVisible)
                {
                    var first = groups.FirstOrDefault(g => !hidden.Contains(g.Name) && (!hideEmpty || _vm.TunnelList.Any(t=>t.Group==g.Name)));
                    _activeGroup = first?.Name
                        ?? (!hidden.Contains("Uncategorized") ? "Uncategorized" : "");
                }
            }
            RebuildTunnelGroups();
        }

        private void UpdateHiddenCountBadge()
        {
            // Never show when toggle is on
            if (ConfigSvc.Config.AlwaysHideTunnelCount)
            {
                HiddenCountBadge.Visibility = Visibility.Collapsed;
                return;
            }

            var hidden = ConfigSvc.Config.HiddenTabs;
            var all    = _vm.TunnelList;

            int total       = all.Count;
            int hiddenCount = all.Count(t =>
                string.IsNullOrEmpty(t.Group)
                    ? hidden.Contains("Uncategorized")
                    : hidden.Contains(t.Group));
            int visible = total - hiddenCount;

            if (hiddenCount == 0 && !_showAllOverride)
            {
                // All tunnels visible, no override - hide the badge
                HiddenCountBadge.Visibility = Visibility.Collapsed;
                return;
            }

            HiddenCountBadge.Visibility = Visibility.Visible;
            HiddenCountBtn.IsEnabled    = hiddenCount > 0;

            // SetResourceReference, not FindResource - this method only re-runs when the
            // hidden-tunnel count itself changes, not on every theme change, so a
            // FindResource snapshot here would go stale (ThemeManager replaces each brush
            // resource with a new object rather than mutating it in place).
            if (_showAllOverride)
            {
                // Override active - show plain total in accent with border
                HiddenCountBtn.Content      = total.ToString();
                HiddenCountBtn.SetResourceReference(ForegroundProperty, "Accent");
                HiddenCountBadge.SetResourceReference(Border.BackgroundProperty, "BorderColor");
                HiddenCountBadge.BorderThickness = new Thickness(1);
                HiddenCountBadge.SetResourceReference(Border.BorderBrushProperty, "Accent");
                HiddenCountBadge.CornerRadius    = new System.Windows.CornerRadius(8);
                HiddenCountBtn.ToolTip = Lang.T("HiddenCountOverrideTip");
            }
            else
            {
                // Hidden tunnels exist - show x/y, no border
                HiddenCountBtn.Content      = $"{visible}/{total}";
                HiddenCountBtn.SetResourceReference(ForegroundProperty, "TextMuted");
                HiddenCountBadge.SetResourceReference(Border.BackgroundProperty, "BorderColor");
                HiddenCountBadge.BorderThickness = new Thickness(0);
                HiddenCountBadge.BorderBrush     = Brushes.Transparent;
                HiddenCountBadge.CornerRadius    = new System.Windows.CornerRadius(8);
                HiddenCountBtn.ToolTip = Lang.T("HiddenCountHiddenTip");
            }
        }

        private void ApplyGroupFilter()
        {
            QueueWindowSizeSync(false);   // entry count changed - re-fit the list rows (ApplyRowCaps)
            var all    = _vm.TunnelList;
            var groups = ConfigSvc.Config.TunnelGroups;

            IEnumerable<TunnelEntryViewModel> filtered;
            if (_activeGroup == "Uncategorized")
                filtered = all.Where(t => string.IsNullOrEmpty(t.Group) ||
                                          !groups.Any(g => g.Name == t.Group));
            else
                filtered = all.Where(t => t.Group == _activeGroup);

            TunnelsListView.ItemsSource = SortTunnels(filtered).ToList();
        }

        private IEnumerable<TunnelEntryViewModel> SortTunnels(IEnumerable<TunnelEntryViewModel> src)
            => _tunnelSortCol switch
            {
                "Name"   => _tunnelSortAsc ? src.OrderBy(t => t.Name)      : src.OrderByDescending(t => t.Name),
                "Type"   => _tunnelSortAsc ? src.OrderBy(t => t.TypeLabel) : src.OrderByDescending(t => t.TypeLabel),
                "Status" => _tunnelSortAsc
                    ? src.OrderByDescending(t => t.IsActive).ThenByDescending(t => t.IsAvailable).ThenBy(t => t.Name)
                    : src.OrderBy(t => t.IsActive).ThenBy(t => t.IsAvailable).ThenBy(t => t.Name),
                "Rules"  => _tunnelSortAsc ? src.OrderBy(t => t.RuleCount) : src.OrderByDescending(t => t.RuleCount),
                _        => src,
            };

        // ── Tunnel sort click handlers ────────────────────────────────────────
        private void TunSort_Name  (object s, RoutedEventArgs e) => TunnelSort("Name");
        private void TunSort_Status(object s, RoutedEventArgs e) => TunnelSort("Status");
        private void TunSort_Rules (object s, RoutedEventArgs e) => TunnelSort("Rules");
        private void TunSort_Action(object s, RoutedEventArgs e) => TunnelSort("Action");

        private void TunnelSort(string col)
        {
            if (_tunnelSortCol == col) _tunnelSortAsc = !_tunnelSortAsc;
            else { _tunnelSortCol = col; _tunnelSortAsc = true; }
            ApplyGroupFilter();
            UpdateTunnelSortArrows();
        }

        private void UpdateTunnelSortArrows()
        {
            string asc = "▲", desc = "▼";
            TunArrowName.Text   = _tunnelSortCol == "Name"   ? (_tunnelSortAsc ? asc : desc) : "";
            TunArrowStatus.Text = _tunnelSortCol == "Status" ? (_tunnelSortAsc ? asc : desc) : "";
            TunArrowRules.Text  = _tunnelSortCol == "Rules"  ? (_tunnelSortAsc ? asc : desc) : "";
        }

        private void TunnelTabDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent("TunnelEntry")
                ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        private void TunnelTabDrop(object sender, DragEventArgs e)
        {
            if (sender is not Button btn) return;
            if (e.Data.GetData("TunnelEntry") is not TunnelEntryViewModel vm) return;
            var tag = btn.Tag as string ?? "";

            var stored = ConfigSvc.Config.Tunnels
                .FirstOrDefault(t => t.Name == vm.Name);
            if (stored == null) return;

            stored.Group = tag == "Uncategorized" ? "" : tag;
            ConfigSvc.Save();
            LogSvc.Ok($"Tunnel \"{stored.Name}\" moved to group \"{(string.IsNullOrEmpty(stored.Group) ? "Uncategorized" : stored.Group)}\"");
            _vm.RebuildTunnelList();
            RebuildTunnelGroups();
        }

        // ── Tunnel drag-to-reorder ────────────────────────────────────────────
        private TunnelEntryViewModel? _dragItem;
        private System.Windows.Point  _dragStart;
        private DropLineAdorner?      _dropAdorner;

        private void TunnelItem_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is System.Windows.Controls.ListViewItem item &&
                item.DataContext is TunnelEntryViewModel vm)
            {
                _dragItem  = vm;
                _dragStart = e.GetPosition(null);
            }
        }

        private void TunnelList_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null) return;
            var pos  = e.GetPosition(null);
            var diff = _dragStart - pos;
            if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            // Dim the source row
            SetItemOpacity(_dragItem, 0.4);

            DragDrop.DoDragDrop(TunnelsListView,
                new DataObject("TunnelEntry", _dragItem), DragDropEffects.Move);

            // Cleanup after DoDragDrop returns
            SetItemOpacity(_dragItem, 1.0);
            RemoveDropLine();
            _dragItem = null;
        }

        private void TunnelList_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("TunnelEntry"))
            { e.Effects = DragDropEffects.None; e.Handled = true; return; }
            e.Effects = DragDropEffects.Move;
            e.Handled = true;

            var target = GetItemUnderCursor<TunnelEntryViewModel>(
                TunnelsListView, e.GetPosition(TunnelsListView));
            if (target == null || target == _dragItem) { RemoveDropLine(); return; }

            var container = TunnelsListView.ItemContainerGenerator
                .ContainerFromItem(target) as System.Windows.Controls.ListViewItem;
            if (container == null) return;

            var posInItem = e.GetPosition(container);
            bool above    = posInItem.Y < container.ActualHeight / 2;
            var  linePos  = container.TranslatePoint(
                above ? new System.Windows.Point(0, 0)
                      : new System.Windows.Point(0, container.ActualHeight),
                TunnelsListView).Y - 1;

            if (_dropAdorner == null)
            {
                var layer = System.Windows.Documents.AdornerLayer
                    .GetAdornerLayer(TunnelsListView);
                if (layer != null)
                {
                    _dropAdorner = new DropLineAdorner(TunnelsListView);
                    layer.Add(_dropAdorner);
                }
            }
            _dropAdorner?.SetY(linePos);
        }

        private void TunnelList_Drop(object sender, DragEventArgs e)
        {
            RemoveDropLine();
            if (!e.Data.GetDataPresent("TunnelEntry")) return;
            if (e.Data.GetData("TunnelEntry") is not TunnelEntryViewModel dragged) return;

            var target = GetItemUnderCursor<TunnelEntryViewModel>(
                TunnelsListView, e.GetPosition(TunnelsListView));
            if (target == null || target == dragged) return;

            var tunnels = ConfigSvc.Config.Tunnels;
            int fromIdx = tunnels.FindIndex(t => t.Name == dragged.Name);
            int toIdx   = tunnels.FindIndex(t => t.Name == target.Name);
            // Land exactly where the drop line was drawn (above/below the target), like DNS/Automation.
            if (!MoveToDropLine(tunnels, fromIdx, toIdx, TunnelsListView, target, e)) return;
            ConfigSvc.Save();
            _vm.RebuildTunnelList();
            RebuildTunnelGroups();
        }

        private void RemoveDropLine()
        {
            if (_dropAdorner == null) return;
            var layer = System.Windows.Documents.AdornerLayer
                .GetAdornerLayer(TunnelsListView);
            layer?.Remove(_dropAdorner);
            _dropAdorner = null;
        }

        // ── Generic drop-line for the DNS profiles + Automation lists ─────────
        // Same visual as the tunnel list: a line above/below the row under the cursor. Only one list
        // is dragged at a time, so a single adorner is tracked with the list that hosts it.
        private DropLineAdorner?                _listDropAdorner;
        private System.Windows.Controls.ListView? _listDropHost;

        /// <summary>Draw (or move) the drop line on <paramref name="list"/> for the row under the
        /// cursor. Hidden over the dragged row itself or empty space.</summary>
        private void ShowListDropLine<T>(System.Windows.Controls.ListView list, DragEventArgs e, T? dragged)
            where T : class
        {
            var target = GetItemUnderCursor<T>(list, e.GetPosition(list));
            if (target == null || ReferenceEquals(target, dragged)) { RemoveListDropLine(); return; }
            if (list.ItemContainerGenerator.ContainerFromItem(target) is not System.Windows.Controls.ListViewItem c) return;

            bool above = e.GetPosition(c).Y < c.ActualHeight / 2;
            double y   = c.TranslatePoint(new System.Windows.Point(0, above ? 0 : c.ActualHeight), list).Y - 1;

            if (_listDropAdorner == null || !ReferenceEquals(_listDropHost, list))
            {
                RemoveListDropLine();
                var layer = System.Windows.Documents.AdornerLayer.GetAdornerLayer(list);
                if (layer != null)
                {
                    _listDropAdorner = new DropLineAdorner(list);
                    layer.Add(_listDropAdorner);
                    _listDropHost = list;
                }
            }
            _listDropAdorner?.SetY(y);
        }

        /// <summary>DragLeave bubbles up from every child the cursor crosses, so only drop the line
        /// when the cursor has really left the list (avoids flicker between cells).</summary>
        private void RemoveListDropLineIfOutside(System.Windows.Controls.ListView list, DragEventArgs e)
        {
            var p = e.GetPosition(list);
            if (p.X < 0 || p.Y < 0 || p.X >= list.ActualWidth || p.Y >= list.ActualHeight)
                RemoveListDropLine();
        }

        private void RemoveListDropLine()
        {
            if (_listDropAdorner != null && _listDropHost != null)
                System.Windows.Documents.AdornerLayer.GetAdornerLayer(_listDropHost)?.Remove(_listDropAdorner);
            _listDropAdorner = null;
            _listDropHost    = null;
        }

        /// <summary>Move <paramref name="from"/> to where the drop line was drawn (above or below
        /// <paramref name="target"/>). Returns false when the position doesn't change.</summary>
        private static bool MoveToDropLine<TItem>(List<TItem> items, int from, int targetIdx,
            System.Windows.Controls.ListView list, object targetRow, DragEventArgs e)
        {
            if (from < 0 || targetIdx < 0) return false;
            bool above = true;
            if (list.ItemContainerGenerator.ContainerFromItem(targetRow) is System.Windows.Controls.ListViewItem c)
                above = e.GetPosition(c).Y < c.ActualHeight / 2;
            int insert = above ? targetIdx : targetIdx + 1;
            if (from < insert) insert--;              // removing the source shifts later indexes up
            if (insert == from) return false;
            var moved = items[from];
            items.RemoveAt(from);
            items.Insert(insert, moved);
            return true;
        }

        private void SetItemOpacity(TunnelEntryViewModel vm, double opacity)
        {
            var container = TunnelsListView.ItemContainerGenerator
                .ContainerFromItem(vm) as System.Windows.Controls.ListViewItem;
            if (container != null) container.Opacity = opacity;
        }

        private static T? GetItemUnderCursor<T>(System.Windows.Controls.ListView lv,
            System.Windows.Point pos) where T : class
        {
            var hit = VisualTreeHelper.HitTest(lv, pos);
            if (hit == null) return null;
            var dep = hit.VisualHit as DependencyObject;
            while (dep != null)
            {
                if (dep is System.Windows.Controls.ListViewItem li) return li.DataContext as T;
                dep = VisualTreeHelper.GetParent(dep);
            }
            return null;
        }

        /// <summary>
        /// Disables the main-window Add buttons a managed preset forbids. Edit/Delete/Toggle
        /// (selection-driven) are gated in their SelectionChanged handlers.
        /// </summary>
        private void ApplyPolicyGating()
        {
            if (AddTunnelBtn  != null && ConfigSvc.TunnelsLocked)  AddTunnelBtn.IsEnabled  = false;
            if (WifiRuleAddBtn != null && ConfigSvc.IsLocked("Rules")) WifiRuleAddBtn.IsEnabled = false;
            if (WifiRuleAddMenuBtn != null && ConfigSvc.IsLocked("Rules")) WifiRuleAddMenuBtn.IsEnabled = false;
        }

        private void TunnelsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _vm.SelectedTunnel = TunnelsListView.SelectedItem as TunnelEntryViewModel;
            bool tunnelsLocked = ConfigSvc.TunnelsLocked;
            EditTunnelBtn.IsEnabled   = _vm.SelectedTunnel != null && !tunnelsLocked;
            DeleteTunnelBtn.IsEnabled = _vm.SelectedTunnel != null && !tunnelsLocked;
            // Export exposes the config (incl. private key), so a managed lock on
            // Tunnels disables it too - a locked/kiosk install must not exfiltrate.
            if (ExportTunnelBtn != null)
                ExportTunnelBtn.IsEnabled = _vm.SelectedTunnel != null && !tunnelsLocked;
            DeleteTunnelBtn.Visibility = _vm.SelectedTunnel != null
                ? Visibility.Visible : Visibility.Collapsed;
            if (_vm.SelectedTunnel != null)
                DeleteTunnelBtn.Content = GetDeleteButtonLabel(_vm.SelectedTunnel.StoredTunnel);
        }

        private static string GetDeleteButtonLabel(StoredTunnel t) =>
            t.Source == "local"
                ? Lang.T("BtnDeleteTunnel")
                : Lang.T("BtnUnlinkTunnel");

        private void TunnelToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn &&
                btn.DataContext is TunnelEntryViewModel entry)
            {
                _vm.CancelAutomationRetry();   // a choice by hand wins over a pending automatic retry
                if (entry.IsActive)
                {
                    entry.DisconnectCommand.Execute(null);
                }
                else
                {
                    // Manual connect over a "kill at cap" limit → ask before ignoring it.
                    var kill = _vm.CapKillState(entry);
                    if (kill != null)
                    {
                        var msg = Lang.T("CapConnectConfirmMsg", entry.Name,
                            ViewModels.MainViewModel.FmtBytes(kill.UsedBytes),
                            ViewModels.MainViewModel.FmtBytes(kill.CapBytes));
                        if (!ShowThemedYesNo(msg, Lang.T("CapConnectConfirmTitle"))) return;
                        _vm.OverrideCap(entry);
                    }
                    entry.ConnectCommand.Execute(null);
                }

                _vm.RefreshTunnelStatus();
                UpdateTunnelLabel();
            }
        }

        /// <summary>Shows a tunnel's config as a QR code (tunnel right-click menu).</summary>
        private void ShowQrFor(TunnelEntryViewModel vm)
        {
            // Same rule as Export: a managed lock on Tunnels forbids exposing private keys.
            if (ConfigSvc.TunnelsLocked) return;
            var stored = vm.StoredTunnel;

            // Only local tunnels have a config stored in MasselGUARD to encode.
            if (stored.Source != "local")
            {
                MessageBox.Show(Lang.T("QrExportUnavailable"),
                    Lang.T("QrExportTitle", stored.Name),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string config;
            try { config = Services.TunnelService.DecryptConfig(stored); }
            catch (Exception ex)
            {
                LogSvc.Warn($"QR export failed: {ex.Message}");
                return;
            }
            if (string.IsNullOrWhiteSpace(config))
            {
                MessageBox.Show(Lang.T("QrExportUnavailable"),
                    Lang.T("QrExportTitle", stored.Name),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            new Views.QrExportWindow(stored.Name, config) { Owner = this }.ShowDialog();
        }

        // ── Export selected tunnel (plain / encrypted / QR) ───────────────────
        private void ExportTunnel_Click(object sender, RoutedEventArgs e)
        {
            // Managed lock on Tunnels forbids exporting configs (private keys).
            if (ConfigSvc.TunnelsLocked) return;

            var stored = _vm.SelectedTunnel?.StoredTunnel;
            if (stored == null) return;

            // Only local tunnels carry a config MasselGUARD can export; companion
            // tunnels are managed by the WireGuard app and have nothing stored here.
            if (stored.Source != "local")
            {
                MessageBox.Show(Lang.T("QrExportUnavailable"),
                    Lang.T("ExportTunnelTitle", stored.Name),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string config;
            try { config = Services.TunnelService.DecryptConfig(stored); }
            catch (Exception ex)
            {
                LogSvc.Warn($"Tunnel export failed: {ex.Message}");
                return;
            }
            if (string.IsNullOrWhiteSpace(config))
            {
                MessageBox.Show(Lang.T("QrExportUnavailable"),
                    Lang.T("ExportTunnelTitle", stored.Name),
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            new Views.TunnelExportWindow(stored, config) { Owner = this }.ShowDialog();
        }

        // ── Dialog dispatchers (called by ViewModel events) ───────────────────
        private void OnAddTunnel()
        {
            var groupNames    = ConfigSvc.Config.TunnelGroups.Select(g => g.Name).ToList();
            bool isGlobalAlways = ConfigSvc.Config.KillSwitchMode == "always";
            var arMode = ConfigSvc.Config.AutoReconnectMode;
            var dlg = new Views.TunnelConfigDialog(
                groupNames: groupNames,
                isGlobalAlways: isGlobalAlways,
                autoReconnectMode: arMode) { Owner = this };
            dlg.OtherTunnelNames = ConfigSvc.Config.Tunnels.Select(t => t.Name).ToList();
            if (dlg.ShowDialog() != true) return;
            var stored = new StoredTunnel
            {
                Name                = dlg.ResultName ?? "",
                Path                = Services.TunnelService.SaveConfigToFile(dlg.ResultName ?? "", dlg.ResultConfig ?? ""),
                Source              = "local",
                Group               = dlg.ResultGroup,
                PreConnectScript    = dlg.ResultPreConnectScript,
                PostConnectScript   = dlg.ResultPostConnectScript,
                PreDisconnectScript = dlg.ResultPreDisconnectScript,
                PostDisconnectScript= dlg.ResultPostDisconnectScript,
                KillSwitch          = dlg.ResultKillSwitch,
                AutoReconnect       = arMode != "always" && dlg.ResultAutoReconnect,
                DailyCapMB          = dlg.ResultDailyCapMB,
                WeeklyCapMB         = dlg.ResultWeeklyCapMB,
                MonthlyCapMB        = dlg.ResultMonthlyCapMB,
                DailyCapKill        = dlg.ResultDailyCapKill,
                WeeklyCapKill       = dlg.ResultWeeklyCapKill,
                MonthlyCapKill      = dlg.ResultMonthlyCapKill,
                DailyCapHideRing    = dlg.ResultDailyCapHideRing,
                WeeklyCapHideRing   = dlg.ResultWeeklyCapHideRing,
                MonthlyCapHideRing  = dlg.ResultMonthlyCapHideRing,
                DailyCapUseHistory   = dlg.ResultDailyCapUseHistory,
                WeeklyCapUseHistory  = dlg.ResultWeeklyCapUseHistory,
                MonthlyCapUseHistory = dlg.ResultMonthlyCapUseHistory,
                SplitMode           = dlg.ResultSplitMode,
                SplitRanges         = dlg.ResultSplitRanges,
                EndpointIpVersion   = dlg.ResultEndpointIpVersion,
            };
            ConfigSvc.Config.Tunnels.Add(stored);
            ConfigSvc.Save();
            ApproveScripts(stored, null);
            LogSvc.Ok($"Tunnel added: {stored.Name}");
            _vm.RebuildTunnelList();
            RebuildTunnelGroups();
        }

        /// <summary>Period-to-date usage (bytes) for a tunnel: history for the calendar
        /// day / week / month + the live session if it's currently active. Shown in the
        /// tunnel editor's data-usage section.</summary>
        private (long day, long week, long month) PeriodUsedBytes(string name)
        {
            var now        = DateTime.UtcNow;
            var dayStart   = now.Date;
            var weekStart  = dayStart.AddDays(-(((int)dayStart.DayOfWeek + 6) % 7));
            var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var (drx, dtx) = HistorySvc.GetUsageInRange(name, dayStart,   dayStart.AddDays(1));
            var (wrx, wtx) = HistorySvc.GetUsageInRange(name, weekStart,  weekStart.AddDays(7));
            var (mrx, mtx) = HistorySvc.GetUsageInRange(name, monthStart, monthStart.AddMonths(1));
            var vm = _vm.TunnelList.FirstOrDefault(t =>
                t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            long live = vm?.IsActive == true ? vm.SessionBytes : 0;
            return (drx + dtx + live, wrx + wtx + live, mrx + mtx + live);
        }

        private void OnEditTunnel(StoredTunnel stored)
        {
            // The scripts as they were before this edit: only the ones the user changes here are approved by the save.
            var scriptsBefore = ScriptValues(stored);
            bool isDefault = ConfigSvc.Config.DefaultTunnel    == stored.Name
                          && ConfigSvc.Config.DefaultAction == "activate";
            bool isOpen    = ConfigSvc.Config.OpenWifiTunnel   == stored.Name;
            bool isGlobalAlways = ConfigSvc.Config.KillSwitchMode == "always";
            var  arMode         = ConfigSvc.Config.AutoReconnectMode;
            bool arAlways       = arMode == "always";

            var groupNames = ConfigSvc.Config.TunnelGroups.Select(g => g.Name).ToList();
            var (usedDay, usedWeek, usedMonth) = PeriodUsedBytes(stored.Name);
            var historyMB = _vm.HistoricalReferenceMB(stored.Name);   // typical usage for the greyed "Use history" boxes
            var dlg = stored.Source == "local"
                ? (Window)new Views.TunnelConfigDialog(
                    stored.Name, Services.TunnelService.DecryptConfig(stored), stored.Group,
                    stored.PreConnectScript, stored.PostConnectScript,
                    stored.PreDisconnectScript, stored.PostDisconnectScript,
                    isDefault, isOpen, groupNames,
                    isKillSwitch: stored.KillSwitch || isGlobalAlways,
                    isGlobalAlways: isGlobalAlways,
                    isAutoReconnect: stored.AutoReconnect || arAlways,
                    autoReconnectMode: arMode,
                    existingMonthlyCapMB: stored.MonthlyCapMB,
                    existingDailyCapMB: stored.DailyCapMB,
                    existingWeeklyCapMB: stored.WeeklyCapMB,
                    existingDailyCapKill: stored.DailyCapKill,
                    existingWeeklyCapKill: stored.WeeklyCapKill,
                    existingMonthlyCapKill: stored.MonthlyCapKill,
                    existingDailyCapHideRing: stored.DailyCapHideRing,
                    existingWeeklyCapHideRing: stored.WeeklyCapHideRing,
                    existingMonthlyCapHideRing: stored.MonthlyCapHideRing,
                    existingSplitMode: stored.SplitMode,
                    existingSplitRanges: stored.SplitRanges,
                    existingSplitApps: stored.SplitApps,
                    existingDailyUsedBytes: usedDay,
                    existingWeeklyUsedBytes: usedWeek,
                    existingMonthlyUsedBytes: usedMonth,
                    dailyUsesHistory: stored.DailyUsesHistory,
                    weeklyUsesHistory: stored.WeeklyUsesHistory,
                    monthlyUsesHistory: stored.MonthlyUsesHistory,
                    historyMB: historyMB,
                    existingEndpointIpVersion: stored.EndpointIpVersion)
                    { Owner = this }
                : new Views.TunnelMetadataDialog(
                    stored.Name, stored.Group, stored.Notes,
                    ConfigSvc.Config.TunnelGroups.Select(g=>g.Name).ToList(),
                    stored.PreConnectScript, stored.PostConnectScript,
                    stored.PreDisconnectScript, stored.PostDisconnectScript,
                    isDefault, isOpen,
                    isKillSwitch: stored.KillSwitch || isGlobalAlways,
                    isGlobalAlways: isGlobalAlways,
                    isAutoReconnect: stored.AutoReconnect || arAlways,
                    autoReconnectMode: arMode,
                    existingMonthlyCapMB: stored.MonthlyCapMB,
                    existingDailyCapMB: stored.DailyCapMB,
                    existingWeeklyCapMB: stored.WeeklyCapMB,
                    existingDailyCapKill: stored.DailyCapKill,
                    existingWeeklyCapKill: stored.WeeklyCapKill,
                    existingMonthlyCapKill: stored.MonthlyCapKill,
                    existingDailyCapHideRing: stored.DailyCapHideRing,
                    existingWeeklyCapHideRing: stored.WeeklyCapHideRing,
                    existingMonthlyCapHideRing: stored.MonthlyCapHideRing,
                    existingDailyUsedBytes: usedDay,
                    existingWeeklyUsedBytes: usedWeek,
                    existingMonthlyUsedBytes: usedMonth,
                    dailyUsesHistory: stored.DailyUsesHistory,
                    weeklyUsesHistory: stored.WeeklyUsesHistory,
                    monthlyUsesHistory: stored.MonthlyUsesHistory,
                    historyMB: historyMB)
                    { Owner = this };

            if (dlg is Views.TunnelConfigDialog configDlg)
            {
                configDlg.OtherTunnelNames = ConfigSvc.Config.Tunnels.Where(t => !ReferenceEquals(t, stored)).Select(t => t.Name).ToList();
                // The service is found by the tunnel's name: no renaming while it is connected.
                if (_vm.TunnelList.Any(t => ReferenceEquals(t.StoredTunnel, stored) && (t.IsActive || t.IsConnecting || t.IsDisconnecting)))
                    configDlg.LockName();
            }
            if (dlg.ShowDialog() != true) return;

            bool newDefault, newOpen;
            var oldName = stored.Name;

            if (dlg is Views.TunnelConfigDialog tcd)
            {
                var newName    = tcd.ResultName ?? stored.Name;
                var newConfig  = tcd.ResultConfig ?? Services.TunnelService.DecryptConfig(stored);
                var oldPath    = stored.Path;
                stored.Path    = Services.TunnelService.SaveConfigToFile(newName, newConfig);
                stored.Config  = null;
                // Delete old file if the name changed (new file already written above).
                if (!string.IsNullOrEmpty(oldPath) && oldPath != stored.Path &&
                    System.IO.File.Exists(oldPath))
                    try { System.IO.File.Delete(oldPath); } catch { }
                stored.Name    = newName;
                stored.Group                = tcd.ResultGroup;
                stored.PreConnectScript     = tcd.ResultPreConnectScript;
                stored.PostConnectScript    = tcd.ResultPostConnectScript;
                stored.PreDisconnectScript  = tcd.ResultPreDisconnectScript;
                stored.PostDisconnectScript = tcd.ResultPostDisconnectScript;
                newDefault = tcd.ResultIsDefault;
                newOpen    = tcd.ResultIsOpenProtection;
                if (!isGlobalAlways) stored.KillSwitch    = tcd.ResultKillSwitch;
                if (!arAlways)      stored.AutoReconnect = tcd.ResultAutoReconnect;
                stored.DailyCapMB     = tcd.ResultDailyCapMB;
                stored.WeeklyCapMB    = tcd.ResultWeeklyCapMB;
                stored.MonthlyCapMB   = tcd.ResultMonthlyCapMB;
                stored.DailyCapKill   = tcd.ResultDailyCapKill;
                stored.WeeklyCapKill  = tcd.ResultWeeklyCapKill;
                stored.MonthlyCapKill = tcd.ResultMonthlyCapKill;
                stored.DailyCapHideRing   = tcd.ResultDailyCapHideRing;
                stored.WeeklyCapHideRing  = tcd.ResultWeeklyCapHideRing;
                stored.MonthlyCapHideRing = tcd.ResultMonthlyCapHideRing;
                stored.DailyCapUseHistory   = tcd.ResultDailyCapUseHistory;
                stored.WeeklyCapUseHistory  = tcd.ResultWeeklyCapUseHistory;
                stored.MonthlyCapUseHistory = tcd.ResultMonthlyCapUseHistory;
                stored.SplitMode      = tcd.ResultSplitMode;
                stored.SplitRanges    = tcd.ResultSplitRanges;
                stored.EndpointIpVersion = tcd.ResultEndpointIpVersion;
            }
            else if (dlg is Views.TunnelMetadataDialog tmd)
            {
                stored.Group                = tmd.ResultGroup;
                stored.Notes                = tmd.ResultNotes;
                stored.PreConnectScript     = tmd.ResultPreConnectScript;
                stored.PostConnectScript    = tmd.ResultPostConnectScript;
                stored.PreDisconnectScript  = tmd.ResultPreDisconnectScript;
                stored.PostDisconnectScript = tmd.ResultPostDisconnectScript;
                newDefault = tmd.ResultIsDefault;
                newOpen    = tmd.ResultIsOpenProtection;
                if (!isGlobalAlways) stored.KillSwitch    = tmd.ResultKillSwitch;
                if (!arAlways)      stored.AutoReconnect = tmd.ResultAutoReconnect;
                stored.DailyCapMB     = tmd.ResultDailyCapMB;
                stored.WeeklyCapMB    = tmd.ResultWeeklyCapMB;
                stored.MonthlyCapMB   = tmd.ResultMonthlyCapMB;
                stored.DailyCapKill   = tmd.ResultDailyCapKill;
                stored.WeeklyCapKill  = tmd.ResultWeeklyCapKill;
                stored.MonthlyCapKill = tmd.ResultMonthlyCapKill;
                stored.DailyCapHideRing   = tmd.ResultDailyCapHideRing;
                stored.WeeklyCapHideRing  = tmd.ResultWeeklyCapHideRing;
                stored.MonthlyCapHideRing = tmd.ResultMonthlyCapHideRing;
                stored.DailyCapUseHistory   = tmd.ResultDailyCapUseHistory;
                stored.WeeklyCapUseHistory  = tmd.ResultWeeklyCapUseHistory;
                stored.MonthlyCapUseHistory = tmd.ResultMonthlyCapUseHistory;
            }
            else return;

            // A renamed tunnel keeps everything that pointed at it.
            if (stored.Name != oldName)
            {
                var c = ConfigSvc.Config;
                if (c.DefaultTunnel        == oldName) c.DefaultTunnel        = stored.Name;
                if (c.OpenWifiTunnel       == oldName) c.OpenWifiTunnel       = stored.Name;
                if (c.ConnectOnStartTunnel == oldName) c.ConnectOnStartTunnel = stored.Name;
                foreach (var rule in c.Rules.Where(r => r.Tunnel == oldName)) rule.Tunnel = stored.Name;
            }

            // Apply default action
            if (newDefault)
            {
                ConfigSvc.Config.DefaultAction = "activate";
                ConfigSvc.Config.DefaultTunnel = stored.Name;
            }
            else if (isDefault) // was default, now unchecked → clear
            {
                ConfigSvc.Config.DefaultAction = "none";
                ConfigSvc.Config.DefaultTunnel = "";
            }

            // Apply open network protection
            if (newOpen)
                ConfigSvc.Config.OpenWifiTunnel = stored.Name;
            else if (isOpen)
                ConfigSvc.Config.OpenWifiTunnel = "";

            // Editing the caps re-arms enforcement: forget any "ignore this period" override
            // or stop marker so the new limits take effect from a clean slate.
            _vm.ResetCapEnforcement(stored.Name);

            ConfigSvc.Save();
            ApproveScripts(stored, scriptsBefore);
            _vm.RebuildTunnelList();
            RebuildTunnelGroups();
            NotifyAllBadges();
            UpdateStatusBarCentre();
            LogSvc.Ok($"Tunnel updated: {stored.Name}");
        }

        private static string?[] ScriptValues(StoredTunnel t) =>
            new[] { t.PreConnectScript, t.PostConnectScript, t.PreDisconnectScript, t.PostDisconnectScript };

        /// <summary>Issue #70: scripts run with administrator rights (direct mode, CLI) only once approved. A save in the
        /// editor approves the scripts the user typed or changed in that edit. A script that was already on the tunnel and
        /// is not approved (put into config.json by another program, imported, or a script file that changed) is never
        /// approved by a save alone: it is shown and the user is asked. Unelevated (service mode) scripts run with the
        /// user's own rights and nothing is approved or asked.</summary>
        private void ApproveScripts(StoredTunnel stored, string?[]? before)
        {
            var after = ScriptValues(stored);
            if (after.All(string.IsNullOrWhiteSpace) || !Services.ServiceInstaller.IsElevated()) return;
            var plan = Services.ScriptApproval.Plan(before, after, Services.ScriptApproval.IsApproved);
            var hashes = new List<string>();
            foreach (var p in plan)
            {
                if (!p.Ask) { hashes.Add(p.Script.Hash); continue; }
                var preview = Services.ScriptApproval.Preview(p.Value, p.Script);
                if (ShowThemedYesNo(Lang.T("ScriptApproveAsk", stored.Name, p.Hook, preview), Lang.T("ScriptApproveTitle")))
                    hashes.Add(p.Script.Hash);
                else
                    LogSvc.Warn($"Script '{p.Hook}' of '{stored.Name}' was not approved; it will not run with administrator rights.");
            }
            if (hashes.Count == 0) return;
            var err = Services.ScriptApproval.ApproveHashes(hashes);
            if (err != null) LogSvc.Warn($"Scripts of '{stored.Name}' could not be approved: {err}");
            else LogSvc.Info($"Scripts of '{stored.Name}' approved to run with administrator rights ({hashes.Count}).");
        }

        // ── Snapshot handover (service mode): the window owns the config, the service may run the rules when it is closed ──

        private System.Threading.Timer? _leaseTimer;
        private System.Windows.Threading.DispatcherTimer? _pushDebounce;
        private readonly Dictionary<string, string> _pushedTunnelHashes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>True when closing the window should leave tunnels and the kill switch in place because the
        /// service continues the automation.</summary>
        public bool ServiceKeepsAutomation => Backend.IsService && Backend.Automation != null && ConfigSvc.Config.HeadlessAutomation;

        private bool? _standingBlock;   // what ApplyStandingBlock last asked the firewall for (null = nothing yet)

        /// <summary>Kill switch mode "Always" (issue #75): keeps the firewall block in place while no tunnel is
        /// connected, so a failed connect or the time before the first one never leaves traffic open. Follows the
        /// settings (mode, tunnels on, a local tunnel to connect); the exit path lifts it with everything else.</summary>
        private void ApplyStandingBlock()
        {
            bool want = Services.KillSwitchService.WantsHold(ConfigSvc.Config);
            if (_standingBlock == want) return;
            _standingBlock = want;
            var ks = KillSwitchSvc;
            // A firewall (or service) call: keep it off the UI thread.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (want) ks.Hold();
                    else ks.ReleaseHold();   // also at startup: a block left by an earlier run in mode Always
                }
                catch (Exception ex) { LogSvc.Warn($"[KillSwitch] {ex.Message}"); }
            });
        }

        private void StartAutomationSync()
        {
            var auto = Backend.Automation;
            if (auto == null) return;
            int misses = 0;
            _leaseTimer = new System.Threading.Timer(_ =>
            {
                bool ok = false;
                try { ok = auto.RenewLease(); } catch { }
                if (ok) { if (misses >= 3) LogSvc.Info("MasselGUARD service reachable again."); misses = 0; }
                else if (++misses == 3)
                    LogSvc.Warn("The MasselGUARD service does not answer. Tunnel, DNS and kill-switch actions will fail until it runs again " +
                                "(start the service, or restart MasselGUARD to fall back to direct mode).");
            }, null, 0, 5000);
            ConfigSvc.ConfigChanged += () =>
            {
                _pushDebounce ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                _pushDebounce.Tick -= PushDebounceTick; _pushDebounce.Tick += PushDebounceTick;
                _pushDebounce.Stop(); _pushDebounce.Start();
            };
            PushAutomationNow();
        }

        private void PushDebounceTick(object? s, EventArgs e) { _pushDebounce?.Stop(); PushAutomationNow(); }

        /// <summary>Serialises the config and (when the feature is on) the tunnel configs on the UI thread, sends them in the background.</summary>
        public void PushAutomationNow()
        {
            var auto = Backend.Automation;
            if (auto == null) return;
            try
            {
                var cfg = ConfigSvc.Config;
                string json = Services.AutomationSnapshot.Serialize(cfg);
                var tunnels = new List<(string name, string conf, string hash)>();
                if (cfg.HeadlessAutomation)
                    foreach (var t in cfg.Tunnels.Where(t => string.IsNullOrEmpty(t.Source) || t.Source == "local"))
                    {
                        var conf = TunnelService.DecryptConfig(t);
                        if (string.IsNullOrEmpty(conf)) continue;
                        var h = Services.FileTunnelStore.HashOf(conf);
                        if (_pushedTunnelHashes.TryGetValue(t.Name, out var old) && old == h) continue;
                        tunnels.Add((t.Name, conf, h));
                    }
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        foreach (var (name, conf, hash) in tunnels)
                            if (auto.PushTunnel(name, conf)) lock (_pushedTunnelHashes) _pushedTunnelHashes[name] = hash;
                        auto.PushSnapshot(json);
                    }
                    catch { /* the next change pushes again */ }
                });
            }
            catch (Exception ex) { LogSvc.Debug($"Automation push failed: {ex.Message}"); }
        }

        /// <summary>Called at exit: lets the service take over at once.</summary>
        public void ReleaseAutomationLease()
        {
            try { _leaseTimer?.Dispose(); Backend.Automation?.ReleaseLease(); } catch { }
        }

        /// <summary>Service mode: keeps the service's encrypted tunnel store in step with the tunnel list.</summary>
        private void PruneServiceStore()
        {
            try
            {
                if (Backend.Tunnels is Services.IStoredConnectOps store)
                    store.PruneStored(ConfigSvc.Config.Tunnels.Where(t => string.IsNullOrEmpty(t.Source) || t.Source == "local").Select(t => t.Name).ToList());
            }
            catch { /* best effort */ }
        }

        private void OnDeleteTunnel(StoredTunnel stored)
        {
            var msg   = stored.Source == "local"
                ? Lang.T("ConfirmDeleteTunnel", stored.Name)
                : Lang.T("ConfirmUnlinkTunnel", stored.Name);
            var title = stored.Source == "local"
                ? Lang.T("BtnDeleteTunnel")
                : Lang.T("BtnUnlinkTunnel");

            if (!ShowThemedYesNo(msg, title))
                return;

            // Close any open history entry so the tunnel doesn't appear permanently active.
            HistorySvc.RecordDisconnect(stored.Name);
            ConfigSvc.Config.Tunnels.Remove(stored);
            ConfigSvc.Save();
            LogSvc.Ok($"Tunnel removed: {stored.Name}");
            System.Threading.Tasks.Task.Run(PruneServiceStore);
            _vm.RebuildTunnelList();
            RebuildTunnelGroups();
        }

        private void OnQuickConnect() => QuickConnect_Click(this, new RoutedEventArgs());

        private void OnOpenSettings() => OpenSettings("General");

        private void UpdateAvailableBtn_Click(object sender, RoutedEventArgs e) => OpenSettings("About");

        /// <summary>Opens Settings on the given tab and refreshes app state once it closes.
        /// Public so other windows (e.g. the Theme Manager) can return focus here.</summary>
        public void OpenSettings(string initialTab)
        {
            var win = new Views.SettingsWindow(this) { Owner = this, InitialTab = initialTab };
            win.ShowDialog();
            // Refresh after settings close
            LogSvc.SetLevel(ConfigSvc.Config.LogLevelSetting);
            _vm.RebuildTunnelList();
            RebuildTunnelGroups();
            UpdateFooterLabel();
            UpdateStatusBarCentre();  // footer ⚡/🔓 labels can change via Settings → Default action / Open network
            NotifyAllBadges();        // and the ⚡/🔓 badges behind tunnel names
            RefreshUpdateBadge();
            RebuildDnsPanel();        // DNS profiles / rule counts may have changed in Settings
        }

        // ── DNS profiles panel (main window, right column) ──────────────────────
        /// <summary>One row of the main-window DNS panel: name, auto-detected type, the
        /// server/connection, and how many WiFi rules reference the profile.</summary>
        public sealed class DnsProfileRow
        {
            public string Id     { get; init; } = "";   // hidden - used by Edit/Delete/Enable to resolve the profile
            public string Name   { get; init; } = "";
            public string Type   { get; init; } = "";
            public string Server { get; init; } = "";
            public string Rules  { get; init; } = "";
            public bool   Enabled { get; init; }         // this profile is the manually-enabled one
            public bool   IsBypass { get; init; }        // marked as the bypass profile
            public Visibility BypassBadgeVis => IsBypass ? Visibility.Visible : Visibility.Collapsed;
            public string EnableLabel { get; init; } = "";   // per-row button: Enable / Disable
            public Visibility EnabledDot => Enabled ? Visibility.Visible : Visibility.Collapsed;
            public int    RulesCount { get; init; }      // numeric, for sorting
            public int    Hits { get; init; }            // how many times the profile was put in use (the hit counter)
            public string HitsText => Hits.ToString();
        }

        private string _dnsSortCol = "";   // "", Name, Type, Server, Rules
        private bool   _dnsSortAsc  = true;

        /// <summary>Rebuild the DNS-profiles panel rows from config (profiles + rule usage counts).</summary>
        public void RebuildDnsPanel()
        {
            QueueWindowSizeSync(false);   // entry count changed - re-fit the list rows (ApplyRowCaps)
            if (DnsProfilesPanelList == null) return;
            // Preserve the selection across the ItemsSource swap (new row objects would otherwise
            // clear it, disabling Edit/Delete).
            var prevId = (DnsProfilesPanelList.SelectedItem as DnsProfileRow)?.Id;
            var rules = ConfigSvc.Config.Rules;
            // Mark the profile that's actually applied - manual override OR automation-applied.
            var activeId = _vm.ActiveDnsProfileId;
            var rows = ConfigSvc.Config.DnsProfiles.Select(p =>
            {
                bool on = p.Id == activeId;
                int cnt = rules.Count(r => string.Equals(r.DnsProfileId, p.Id, StringComparison.Ordinal));
                return new DnsProfileRow
                {
                    Id     = p.Id,
                    Name   = p.Name,
                    Type   = p.TypeDisplay,
                    Server = p.ConnectionDisplay,
                    Rules  = cnt.ToString(),
                    RulesCount = cnt,
                    Hits = p.ActivationCount,
                    Enabled = on,
                    IsBypass = p.Id == ConfigSvc.Config.BypassDnsProfileId,
                    EnableLabel = Lang.T(on ? "BtnDnsDisable" : "BtnDnsEnable"),
                };
            });
            var sorted = SortDnsRows(rows).ToList();
            DnsProfilesPanelList.ItemsSource = sorted;
            if (prevId != null)
                DnsProfilesPanelList.SelectedItem = sorted.FirstOrDefault(r => r.Id == prevId);
            if (DnsPanelCount != null) DnsPanelCount.Text = sorted.Count.ToString();
        }

        /// <summary>Double-clicking a DNS row opens Settings on the DNS tab to manage profiles.</summary>
        private void DnsPanelRow_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
            => OpenSettings("Dns");

        // ── DNS profile drag-to-reorder ───────────────────────────────────────
        private DnsProfileRow? _dragDnsRow;
        private System.Windows.Point _dnsDragStart;

        private void DnsRow_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _dnsDragStart = e.GetPosition(null);
            _dragDnsRow   = (e.OriginalSource as FrameworkElement)?.DataContext as DnsProfileRow;
        }

        private void DnsRow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_dragDnsRow == null || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
            var delta = e.GetPosition(null) - _dnsDragStart;
            if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
            DragDrop.DoDragDrop(DnsProfilesPanelList, _dragDnsRow, DragDropEffects.Move);
            RemoveListDropLine();   // drag finished or cancelled
            _dragDnsRow = null;
        }

        private void DnsRow_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(typeof(DnsProfileRow)))
            { e.Effects = DragDropEffects.None; e.Handled = true; return; }
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            ShowListDropLine(DnsProfilesPanelList, e, e.Data.GetData(typeof(DnsProfileRow)) as DnsProfileRow);
        }

        private void DnsRow_DragLeave(object sender, DragEventArgs e)
            => RemoveListDropLineIfOutside(DnsProfilesPanelList, e);

        private void DnsRow_Drop(object sender, DragEventArgs e)
        {
            RemoveListDropLine();
            if (e.Data.GetData(typeof(DnsProfileRow)) is not DnsProfileRow dragged) return;
            var target = GetItemUnderCursor<DnsProfileRow>(DnsProfilesPanelList, e.GetPosition(DnsProfilesPanelList));
            if (target == null || target.Id == dragged.Id) return;

            var profiles = ConfigSvc.Config.DnsProfiles;
            int si = profiles.FindIndex(p => p.Id == dragged.Id);
            int ti = profiles.FindIndex(p => p.Id == target.Id);
            // Land exactly where the drop line was drawn (above / below the target row).
            if (!MoveToDropLine(profiles, si, ti, DnsProfilesPanelList, target, e)) return;

            // Manual reorder implies the manual order, so clear any active column sort and show it.
            _dnsSortCol = ""; _dnsSortAsc = true;
            if (DnsArrowName   != null) DnsArrowName.Text   = "";
            if (DnsArrowType   != null) DnsArrowType.Text   = "";
            if (DnsArrowServer != null) DnsArrowServer.Text = "";
            if (DnsArrowRules  != null) DnsArrowRules.Text  = "";

            ConfigSvc.Save();
            RebuildDnsPanel();
        }

        /// <summary>Clicking a DNS profile's "Rules #" selects and scrolls to the first WiFi rule that
        /// uses that profile, highlighting it.</summary>
        private void DnsRulesCell_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is DnsProfileRow row)
                HighlightWifiRulesForDnsProfile(row.Id);
            e.Handled = true;
        }

        /// <summary>Select + scroll to the first WiFi rule referencing the given DNS profile.</summary>
        private void HighlightWifiRulesForDnsProfile(string profileId)
        {
            if (string.IsNullOrEmpty(profileId) || WifiRulesListView == null) return;
            var match = WifiRulesListView.Items.OfType<WifiRuleRow>()
                .FirstOrDefault(r => string.Equals(r.Rule.DnsProfileId, profileId, StringComparison.Ordinal));
            if (match == null) return;
            WifiRulesListView.SelectedItem = match;
            WifiRulesListView.ScrollIntoView(match);
            (WifiRulesListView.ItemContainerGenerator.ContainerFromItem(match)
                as System.Windows.Controls.ListViewItem)?.Focus();
        }

        // ── DNS profile column sort ───────────────────────────────────────────
        private IEnumerable<DnsProfileRow> SortDnsRows(IEnumerable<DnsProfileRow> src)
            => _dnsSortCol switch
            {
                "Name"   => _dnsSortAsc ? src.OrderBy(r => r.Name,   StringComparer.OrdinalIgnoreCase) : src.OrderByDescending(r => r.Name,   StringComparer.OrdinalIgnoreCase),
                "Type"   => _dnsSortAsc ? src.OrderBy(r => r.Type,   StringComparer.OrdinalIgnoreCase) : src.OrderByDescending(r => r.Type,   StringComparer.OrdinalIgnoreCase),
                "Server" => _dnsSortAsc ? src.OrderBy(r => r.Server, StringComparer.OrdinalIgnoreCase) : src.OrderByDescending(r => r.Server, StringComparer.OrdinalIgnoreCase),
                "Rules"  => _dnsSortAsc ? src.OrderBy(r => r.RulesCount) : src.OrderByDescending(r => r.RulesCount),
                "Hits"   => _dnsSortAsc ? src.OrderBy(r => r.Hits) : src.OrderByDescending(r => r.Hits),
                _        => src,
            };

        private void DnsSort_Name  (object s, RoutedEventArgs e) => DnsSort("Name");
        private void DnsSort_Type  (object s, RoutedEventArgs e) => DnsSort("Type");
        private void DnsSort_Server(object s, RoutedEventArgs e) => DnsSort("Server");
        private void DnsSort_Rules (object s, RoutedEventArgs e) => DnsSort("Rules");
        private void DnsSort_Hits  (object s, RoutedEventArgs e) => DnsSort("Hits");

        private void DnsSort(string col)
        {
            if (_dnsSortCol == col) _dnsSortAsc = !_dnsSortAsc;
            else { _dnsSortCol = col; _dnsSortAsc = true; }
            UpdateDnsSortArrows();
            RebuildDnsPanel();
        }

        private void UpdateDnsSortArrows()
        {
            string asc = "▲", desc = "▼";
            if (DnsArrowName   != null) DnsArrowName.Text   = _dnsSortCol == "Name"   ? (_dnsSortAsc ? asc : desc) : "";
            if (DnsArrowType   != null) DnsArrowType.Text   = _dnsSortCol == "Type"   ? (_dnsSortAsc ? asc : desc) : "";
            if (DnsArrowServer != null) DnsArrowServer.Text = _dnsSortCol == "Server" ? (_dnsSortAsc ? asc : desc) : "";
            if (DnsArrowRules  != null) DnsArrowRules.Text  = _dnsSortCol == "Rules"  ? (_dnsSortAsc ? asc : desc) : "";
            if (DnsArrowHits   != null) DnsArrowHits.Text   = _dnsSortCol == "Hits"   ? (_dnsSortAsc ? asc : desc) : "";
        }

        // ── Timed DNS override (optional: Settings > DNS) ─────────────────────
        /// <summary>The length of the quick bypass when none is chosen (Settings > DNS > Default bypass length).</summary>
        private int DefaultBypassSeconds => ConfigSvc.Config.BypassDefaultSeconds;

        /// <summary>Right-click a DNS profile: use it for 10 s / 1 / 5 / 15 minutes, then back to automatic.</summary>
        private void DnsList_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!ConfigSvc.Config.DnsTempOverrideEnabled || !ConfigSvc.Config.EnableDns) return;
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not DnsProfileRow row) return;
            DnsProfilesPanelList.SelectedItem = row;
            e.Handled = true;

            var entries = new List<Views.FetchEntry> { Views.FetchEntry.Header(row.Name) };
            foreach (var s in Models.TempOverride.PresetSeconds)
                entries.Add(Views.FetchEntry.Item(Lang.T(Models.TempOverride.LabelKey(s)), s.ToString()));
            if (_vm.DnsTempActive)
            {
                entries.Add(Views.FetchEntry.Separator());
                entries.Add(Views.FetchEntry.Item(Lang.T("DnsTempStop"), "stop"));
            }
            entries.Add(Views.FetchEntry.Separator());
            bool isBypass = ConfigSvc.Config.BypassDnsProfileId == row.Id;
            entries.Add(Views.FetchEntry.Item(Lang.T(isBypass ? "DnsBypassClear" : "DnsBypassMark"), "bypassmark"));
            Views.FetchMenu.Show(DnsProfilesPanelList, entries, v =>
            {
                if (v == "bypassmark")
                {
                    ConfigSvc.Config.BypassDnsProfileId = isBypass ? "" : row.Id;
                    ConfigSvc.Save();
                }
                else if (v == "stop") _vm.ManualDisable();
                else if (int.TryParse(v, out int sec)) UseDnsTemporarily(row.Id, sec);
                RebuildDnsPanel();
            }, atMouse: true);
        }

        /// <summary>Shift+Enter on the selected DNS profile repeats the last timed override.</summary>
        private void DnsList_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.Enter
                || (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) == 0) return;
            if (!ConfigSvc.Config.DnsTempOverrideEnabled) return;
            e.Handled = true;
            if (DnsProfilesPanelList.SelectedItem is DnsProfileRow row) UseDnsTemporarily(row.Id, DefaultBypassSeconds);
            else BypassDnsNow();   // nothing selected: the marked bypass profile
            RebuildDnsPanel();
        }

        /// <summary>Handles a bypass request that arrived through the command pipe (Explorer right-click ->
        /// CLI). Runs on the UI thread; returns the one-line reply for the CLI.</summary>
        public string RunBypassCommand(string action, int seconds)
        {
            var cfg = ConfigSvc.Config;
            if (!cfg.EnableDns) return "error: the DNS feature is switched off.";
            if (!cfg.DnsTempOverrideEnabled) return "error: the timed DNS override is switched off in Settings > DNS.";

            if (action == "toggle") action = _vm.DnsTempActive ? "stop" : "start";
            if (action == "stop")
            {
                if (!_vm.DnsTempActive) return "ok: no DNS bypass is running.";
                _vm.ManualDisable();
                RebuildDnsPanel();
                return "ok: DNS bypass stopped, back to automatic.";
            }

            var p = cfg.DnsProfiles.FirstOrDefault(x => x.Id == cfg.BypassDnsProfileId);
            if (p == null) return "error: no bypass profile is marked (right-click a DNS profile > Mark as bypass profile).";
            int secs = seconds > 0 ? seconds : DefaultBypassSeconds;
            if (!_vm.UseDnsTemporarily(p, TimeSpan.FromSeconds(secs))) return "error: could not switch DNS.";
            RebuildDnsPanel();
            return $"ok: using '{p.Name}' for {secs} seconds, then back to automatic.";
        }

        /// <summary>Writes or removes the Explorer right-click entries to match Settings. Called at startup (so a
        /// moved install or a changed language is picked up) and when the Settings toggle changes.</summary>
        public void RefreshShellMenu()
        {
            try
            {
                if (!ConfigSvc.Config.ShellBypassMenuEnabled) { Services.ShellMenuService.Unregister(); return; }
                var exe = Environment.ProcessPath ?? "";
                if (!System.IO.File.Exists(exe)) { LogSvc.Warn("Explorer menu: MasselGUARD.exe not found, entries not added."); return; }
                Services.ShellMenuService.Register(exe, exe, k => Lang.T(k));   // the entries run "MasselGUARD.exe --bypass ..." (no console window)
            }
            catch (Exception ex) { LogSvc.Warn($"Explorer menu: {ex.Message}"); }
        }

        /// <summary>Quick bypass: the profile marked as bypass profile, for the last chosen length. Used again
        /// while it is running it stops the override (so one key press toggles it).</summary>
        public void BypassDnsNow(int? seconds = null)
        {
            var cfg = ConfigSvc.Config;
            if (!cfg.DnsTempOverrideEnabled || !cfg.EnableDns) return;
            if (_vm.DnsTempActive && seconds == null) { _vm.ManualDisable(); RebuildDnsPanel(); return; }
            if (string.IsNullOrEmpty(cfg.BypassDnsProfileId)) { ShowThemedInfo(Lang.T("DnsBypassNoneSet"), Lang.T("DnsBypassBadgeTip"), this); return; }
            UseDnsTemporarily(cfg.BypassDnsProfileId, seconds ?? DefaultBypassSeconds);
            RebuildDnsPanel();
        }

        // â”€â”€ Quick-bypass shortcut (AppConfig.BypassShortcut, default Ctrl+Alt+D) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        private Models.Shortcut _bypassShortcut;
        private bool _bypassHotkeyRegistered;
        private const int BypassHotkeyId = 0x4D47;   // "MG"
        private const int WM_HOTKEY = 0x0312;

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);
        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        /// <summary>The configured shortcut as text ("Ctrl+Alt+D"), "" when none; for tooltips and the tray menu.</summary>
        public string BypassShortcutText => _bypassShortcut.ToString();

        /// <summary>Reads <c>BypassShortcut</c> / <c>BypassShortcutGlobal</c> from the config and applies them: the in-window
        /// key handler uses the parsed shortcut, and with the global option it is also registered system-wide. An
        /// unusable text falls back to the default and says so in the log. Called at startup and from Settings.</summary>
        public void RefreshBypassShortcut()
        {
            var cfg = ConfigSvc.Config;
            if (!Models.Shortcut.TryParse(cfg.BypassShortcut, out var parsed))
            {
                LogSvc.Warn($"Bypass shortcut '{cfg.BypassShortcut}' is not usable (needs Ctrl, Alt or Win plus one key); using {Models.Shortcut.DefaultText}.");
                parsed = Models.Shortcut.ParseOrDefault(null);
            }
            _bypassShortcut = parsed;

            // (Re)register the system-wide hotkey.
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;   // before the window exists: OnSourceInitialized calls this again
            if (_bypassHotkeyRegistered) { UnregisterHotKey(hwnd, BypassHotkeyId); _bypassHotkeyRegistered = false; }
            if (cfg.BypassShortcutGlobal && !parsed.IsEmpty)
            {
                int vk = Views.ShortcutKeys.ToVirtualKey(parsed);
                _bypassHotkeyRegistered = vk != 0 && RegisterHotKey(hwnd, BypassHotkeyId,
                    Views.ShortcutKeys.ToModifiers(parsed) | Views.ShortcutKeys.ModNoRepeat, vk);
                if (!_bypassHotkeyRegistered)
                    LogSvc.Warn($"Bypass shortcut {parsed} could not be registered system-wide (another program may already use it); it still works while MasselGUARD has focus.");
            }
            UpdateStatusBarCentre();   // the footer tooltip names the shortcut
        }

        /// <summary>The bypass shortcut pressed while the MasselGUARD window has focus: quick bypass (again = stop).</summary>
        private void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (Views.ShortcutKeys.Matches(_bypassShortcut, e))
            {
                e.Handled = true;
                BypassDnsNow();
            }
        }

        public void UseDnsTemporarily(string profileId, int seconds)
        {
            var p = ConfigSvc.Config.DnsProfiles.FirstOrDefault(x => x.Id == profileId);
            if (p == null) return;
            _vm.UseDnsTemporarily(p, TimeSpan.FromSeconds(seconds));
        }

        /// <summary>Clicking the footer "DNS Bypass: X" item runs the quick bypass (again = stop).</summary>
        private void DnsBypassFooter_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => BypassDnsNow();

        /// <summary>Clicking the footer countdown ends the timed override at once.</summary>
        private void DnsTempFooter_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _vm.ManualDisable();
            RebuildDnsPanel();
        }

        /// <summary>Per-row Enable/Disable button: enable this profile (only one at a time - enabling
        /// one replaces any other) or disable it if it's the active one. Mirrors the current network's
        /// WiFi-rule DNS action, then rebuilds the panel.</summary>
        private void DnsRowEnable_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.DataContext is not DnsProfileRow row) return;
            var p = ConfigSvc.Config.DnsProfiles.FirstOrDefault(x => x.Id == row.Id);
            if (p == null) return;
            // Manual enable/disable is a runtime override only - it never creates or edits a WiFi rule.
            if (string.Equals(p.Id, _vm.ActiveDnsProfileId, StringComparison.Ordinal))
            {
                // It's the active one → turn it off. If it was a manual override, just clear it
                // (fall back to automation); if it was applied by automation, revert to default.
                if (string.Equals(p.Id, _vm.ManualDnsProfileId, StringComparison.Ordinal))
                    _vm.ManualDisable();
                else
                    _vm.ManualRevertToDefault();
            }
            else
                _vm.ManualApplyDns(p);     // enable this profile now (replaces any other; sticky)
            RebuildDnsPanel();             // refresh the ● marker + button labels
        }

        // ── Top-bar section show/hide toggles ─────────────────────────────────
        private void ToggleTunnelsBtn_Click(object s, RoutedEventArgs e)
        {
            var cfg = ConfigSvc.Config;
            bool shown  = cfg.EnableTunnels && cfg.TunnelsSectionVisible;
            bool target = !shown;
            if (cfg.TunnelToggleDisables) { cfg.EnableTunnels = target; cfg.TunnelsSectionVisible = true; }
            else                          { cfg.TunnelsSectionVisible = target; }
            ConfigSvc.Save();
            ApplyFeatureVisibility();
            QueueWindowSizeSync(true);   // shrink/grow the window to fit the new section set
        }

        private void ToggleDnsBtn_Click(object s, RoutedEventArgs e)
        {
            var cfg = ConfigSvc.Config;
            bool shown  = cfg.EnableDns && cfg.DnsSectionVisible;
            bool target = !shown;
            if (cfg.DnsToggleDisables) { cfg.EnableDns = target; cfg.DnsSectionVisible = true; }
            else                       { cfg.DnsSectionVisible = target; }
            ConfigSvc.Save();
            ApplyFeatureVisibility();
            QueueWindowSizeSync(true);
        }

        private void ToggleChartsBtn_Click(object s, RoutedEventArgs e)
        {
            var cfg = ConfigSvc.Config;
            bool shown  = cfg.ChartsEnabled && cfg.ChartsSectionVisible;
            bool target = !shown;
            // Behaviour: disable stops recording history (ChartsEnabled); hide keeps recording.
            if (cfg.ChartsToggleDisables) { cfg.ChartsEnabled = target; cfg.ChartsSectionVisible = true; }
            else                          { cfg.ChartsSectionVisible = target; }
            HistorySvc.CaptureEnabled = cfg.ChartsEnabled;
            // Showing with no chart layers selected → show them all; otherwise the previously
            // selected layers (which persist) are restored as-is.
            if (target && !cfg.ShowTimelinePane && !cfg.ShowUsagePane && !cfg.ShowDnsPane)
            {
                cfg.ShowTimelinePane = true;
                cfg.ShowUsagePane    = true;
                cfg.ShowDnsPane      = true;
            }
            ConfigSvc.Save();
            ApplyInfoSectionMode();
            RefreshSectionToggleButtons();
            QueueWindowSizeSync(true);
        }

        private void ToggleWifiBtn_Click(object s, RoutedEventArgs e)
        {
            var cfg = ConfigSvc.Config;
            bool shown  = !cfg.ManualMode && cfg.ShowWifiRulesOnMainWindow;
            bool target = !shown;
            if (cfg.WifiToggleDisables) { cfg.ManualMode = !target; cfg.ShowWifiRulesOnMainWindow = true; }
            else                        { cfg.ShowWifiRulesOnMainWindow = target; }
            ConfigSvc.Save();
            RefreshWifiRulesPanel();
            _vm.NotifyRulesColumnChanged();
            ApplyFeatureVisibility();
            QueueWindowSizeSync(true);
        }

        private void ToggleLogBtn_Click(object s, RoutedEventArgs e)
        {
            var cfg = ConfigSvc.Config;
            bool shown  = cfg.ActivityLogEnabled && _logPanelVisible;
            bool target = !shown;
            // Behaviour: disable stops writing the log (ActivityLogEnabled); hide keeps writing.
            if (cfg.LogToggleDisables) { cfg.ActivityLogEnabled = target; _logPanelVisible = true; cfg.ShowActivityLog = true; }
            else                       { _logPanelVisible = target;       cfg.ShowActivityLog = target; }
            LogSvc.Enabled = cfg.ActivityLogEnabled;
            ConfigSvc.Save();
            UpdateContentLayout();   // reflect the enabled/panel change (also refreshes toggle buttons)
            RefreshSectionToggleButtons();
            QueueWindowSizeSync(true);
        }

        /// <summary>Sync the top-bar section toggle buttons: their visibility (per config) and their
        /// glyph colour (Accent when the section is shown, muted when hidden).</summary>
        /// <summary>Swap the built-in section icons for a theme's custom ones (a Geometry set on the
        /// Theme.Icon.* resource) when the active theme supplies them, for both the title-bar toggle
        /// and the dim panel header. No custom icon → the built-in default stays.</summary>
        public void RefreshThemeIcons()
        {
            if (ToggleTunnelsBtn == null) return;   // before InitializeComponent
            void Pair(string key, FrameworkElement? def, FrameworkElement? ovr)
            {
                bool custom = TryFindResource(key) is System.Windows.Media.Geometry;
                if (def != null) def.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
                if (ovr != null) ovr.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
            }
            Pair("Theme.Icon.Tunnels",    IconTunnelsDef,       IconTunnelsOvr);
            Pair("Theme.Icon.Tunnels",    IconTunnelsHdrDef,    IconTunnelsHdrOvr);
            Pair("Theme.Icon.Dns",        IconDnsDef,           IconDnsOvr);
            Pair("Theme.Icon.Dns",        IconDnsHdrDef,        IconDnsHdrOvr);
            Pair("Theme.Icon.Automation", IconAutomationDef,    IconAutomationOvr);
            Pair("Theme.Icon.Automation", IconAutomationHdrDef, IconAutomationHdrOvr);
            Pair("Theme.Icon.Charts",     IconChartsDef,        IconChartsOvr);
            Pair("Theme.Icon.Log",        IconLogDef,           IconLogOvr);
            Pair("Theme.Icon.Log",        IconLogHdrDef,        IconLogHdrOvr);
        }

        public void RefreshSectionToggleButtons()
        {
            var cfg = ConfigSvc.Config;
            if (ToggleTunnelsBtn == null) return;   // called before InitializeComponent finished

            ToggleTunnelsBtn.Visibility = cfg.ShowTunnelToggleButton ? Visibility.Visible : Visibility.Collapsed;
            ToggleDnsBtn.Visibility     = cfg.ShowDnsToggleButton    ? Visibility.Visible : Visibility.Collapsed;
            ToggleWifiBtn.Visibility    = cfg.ShowWifiToggleButton   ? Visibility.Visible : Visibility.Collapsed;
            ToggleChartsBtn.Visibility  = cfg.ShowChartsToggleButton ? Visibility.Visible : Visibility.Collapsed;
            ToggleLogBtn.Visibility     = cfg.ShowLogToggleButton    ? Visibility.Visible : Visibility.Collapsed;
            if (ToggleSectionsSep != null)
                ToggleSectionsSep.Visibility =
                    (cfg.ShowTunnelToggleButton || cfg.ShowDnsToggleButton || cfg.ShowWifiToggleButton
                     || cfg.ShowChartsToggleButton || cfg.ShowLogToggleButton)
                    ? Visibility.Visible : Visibility.Collapsed;

            var accent = (System.Windows.Media.Brush)FindResource("Accent");
            var dim    = (System.Windows.Media.Brush)FindResource("TextMuted");

            // Accent = shown, dim = hidden (feature active), dim + slash overlay = feature disabled.
            void Sync(System.Windows.Controls.Button btn, System.Windows.Shapes.Path? slash, bool enabled, bool shown)
            {
                btn.Foreground = shown ? accent : dim;
                if (slash != null) slash.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            }
            Sync(ToggleTunnelsBtn, ToggleTunnelsSlash, cfg.EnableTunnels,
                 cfg.EnableTunnels && cfg.TunnelsSectionVisible);
            Sync(ToggleDnsBtn, ToggleDnsSlash, cfg.EnableDns,
                 cfg.EnableDns && cfg.DnsSectionVisible);
            Sync(ToggleWifiBtn, ToggleWifiSlash, !cfg.ManualMode,
                 !cfg.ManualMode && cfg.ShowWifiRulesOnMainWindow);
            Sync(ToggleLogBtn, ToggleLogSlash, cfg.ActivityLogEnabled,
                 cfg.ActivityLogEnabled && _logPanelVisible);
            Sync(ToggleChartsBtn, ToggleChartsSlash, cfg.ChartsEnabled,
                 cfg.ChartsEnabled && cfg.ChartsSectionVisible);
        }

        // ── Button click handlers (thin - delegate to VM or OnXxx) ────────────
        private void AddTunnel_Click(object s, RoutedEventArgs e)     => _vm.AddTunnelCommand.Execute(null);
        private void EditTunnel_Click(object s, RoutedEventArgs e)    => _vm.EditTunnelCommand.Execute(null);
        private void DeleteTunnel_Click(object s, RoutedEventArgs e)  => _vm.DeleteTunnelCommand.Execute(null);
        private void SettingsBtn_Click(object s, RoutedEventArgs e)   => _vm.OpenSettingsCommand.Execute(null);
        private void ExportLog_Click(object s, RoutedEventArgs e)     => _vm.ExportLogCommand.Execute(null);

        // The pop-out log window (one at a time; reused/activated if already open).
        private Views.LogWindow? _logWindow;
        private void ExpandLog_Click(object s, RoutedEventArgs e)
        {
            if (_logWindow != null)
            {
                if (_logWindow.WindowState == WindowState.Minimized) _logWindow.WindowState = WindowState.Normal;
                _logWindow.Activate();
                return;
            }
            _logWindow = new Views.LogWindow(LogSvc, this);
            _logWindow.Closed += (_, _) => _logWindow = null;
            _logWindow.Show();
        }

        private void ClearLog_Click(object s, RoutedEventArgs e)
        {
            LogSvc.Clear();
            LogDocument.Blocks.Clear();
            LogCountLabel.Text = "0";
            LogSvc.Ok(Lang.T("LogCleared"));   // first entry after the clear
        }

        private void ImportTunnel_Click(object s, RoutedEventArgs e)
        {
            var alreadyImported = new System.Collections.Generic.HashSet<string>(
                ConfigSvc.Config.Tunnels.Select(t=>t.Name), StringComparer.OrdinalIgnoreCase);
            var dlg = new Views.ImportTunnelDialog(alreadyImported)
                { Owner = this };
            string? lastImported = null;
            dlg.TunnelImported += (name, cfg2, src, path, settings) =>
            {
                var st = new StoredTunnel { Name=name, Source=src, Path=path };
                // Restore any MasselGUARD settings that travelled with the import.
                settings?.ApplyTo(st);
                // A global "always" kill-switch/auto-reconnect owns those flags -
                // don't let an imported per-tunnel value fight the global policy.
                if (ConfigSvc.Config.KillSwitchMode == "always")    st.KillSwitch    = false;
                if (ConfigSvc.Config.AutoReconnectMode == "always") st.AutoReconnect = false;

                // Replace an existing tunnel with the same name (import "overwrite");
                // otherwise add. The import dialog only reuses a name when the user
                // chose Overwrite, so a name match here means replace-in-place.
                var existing = ConfigSvc.Config.Tunnels
                    .FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (!string.IsNullOrEmpty(existing.Path) && existing.Path != st.Path
                        && System.IO.File.Exists(existing.Path))
                        try { System.IO.File.Delete(existing.Path); } catch { }
                    ConfigSvc.Config.Tunnels[ConfigSvc.Config.Tunnels.IndexOf(existing)] = st;
                }
                else
                {
                    ConfigSvc.Config.Tunnels.Add(st);
                }
                lastImported = name;
            };
            dlg.ShowDialog();
            if (lastImported != null)
            {
                ConfigSvc.Save();
                LogSvc.Ok($"Tunnel imported: {lastImported}");
                _vm.RebuildTunnelList();
                RebuildTunnelGroups();
            }
        }

        // ── Quick Connect ─────────────────────────────────────────────────────
        private async void QuickConnect_Click(object sender, RoutedEventArgs e)
        {
            var ofd = new Microsoft.Win32.OpenFileDialog
            {
                Title  = Lang.T("QuickConnectTitle"),
                Filter = "WireGuard config (*.conf;*.conf.dpapi)|*.conf;*.conf.dpapi",
            };
            if (ofd.ShowDialog() != true) return;

            var stored = new StoredTunnel
            {
                Name   = Models.TunnelName.Sanitize(System.IO.Path.GetFileNameWithoutExtension(ofd.FileName)
                              .Replace(".conf", "")),
                Source = "local",
                Path   = ofd.FileName,
            };

            await Task.Run(() => TunnelSvc.Connect(stored, ConfigSvc.Config));
            _vm.RebuildTunnelList();
            _vm.RefreshTunnelStatus();
            UpdateTunnelLabel();
        }

        private int _lastTrayActiveCount = -1; // -1 forces initial update

        private void OnStatusTick()
        {
            string? serviceSsid = WifiSvc.CurrentSsid;
            UpdateWifiLabel(serviceSsid);
            UpdateTunnelLabel();
            RefreshInfoSection(force: false);

            // Only redraw tray icon when active tunnel count actually changes
            int activeCount = _vm.TunnelList.Count(t => t.IsActive);
            if (activeCount != _lastTrayActiveCount)
            {
                _lastTrayActiveCount = activeCount;
                var activeEntry = _vm.TunnelList.FirstOrDefault(t => t.IsActive);
                ((App)Application.Current).UpdateTrayStatus(
                    activeEntry?.Name ?? "", activeCount);
            }
        }

        // ── Status bar ────────────────────────────────────────────────────────
        /// <summary>The history follows the PRIMARY network (Wi-Fi or wired), one segment at a time, so the
        /// chart band never overlaps. Raised by the view-model when the primary network really changes.</summary>
        private void OnPrimaryNetworkChanged(NetworkIdentity? primary)
        {
            if (!ConfigSvc.Config.StoreWifiHistory) return;
            if (primary == null) HistorySvc.RecordSsidDisconnect();
            else                 HistorySvc.RecordNetworkConnect(primary);
        }

        private void OnWifiChanged(string? ssid, bool isOpen)
        {
            Dispatcher.BeginInvoke(() =>
            {
                ApplyWifiState(ssid, isOpen);
                // Give tunnel service a moment to connect, then refresh tunnel label
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        _vm.RefreshTunnelStatus();
                        UpdateTunnelLabel();
                    }));
            });
        }

        /// <summary>
        /// Central handler for any WiFi state update - from notification or startup query.
        /// Records SSID history and updates all UI.
        /// </summary>
        private void ApplyWifiState(string? ssid, bool isOpen)
        {
            // (History is recorded from the primary-network event, not here: see OnPrimaryNetworkChanged.)
            UpdateWifiLabel(ssid);
            _vm.ApplyWifiState(ssid, isOpen);
        }

        private void TryUpdateWifi()
        {
            var (ssid, isOpen) = WifiSvc.QueryCurrentSsid();
            ApplyWifiState(ssid, isOpen);
        }

        /// <summary>The network the footer shows: the PRIMARY network (a wired or mobile broadband network shows
        /// its DNS suffix or adapter name), else the associated Wi-Fi SSID. Null when neither exists.</summary>
        private (string kind, string label)? FooterNetwork()
        {
            var primary = _vm.CurrentNetwork.Primary;
            if (primary is { IsWired: true } or { IsMobile: true })
                return (primary.Kind, NetworkMatcher.HistoryLabel(primary));
            var ssid = WifiSvc.CurrentSsid;
            return string.IsNullOrEmpty(ssid) ? null : (NetworkIdentity.KindWifi, ssid);
        }

        private void UpdateWifiLabel(string? ssid)
        {
            var net = FooterNetwork();
            WifiLabel.Text = net?.label ?? Lang.T("StatusNoWifi");
            if (WifiLabelPrefix != null)
            {
                var kind = net?.kind;
                WifiLabelPrefix.Text    = Lang.T(kind == NetworkIdentity.KindWired ? "StatusWired"
                                               : kind == NetworkIdentity.KindMobile ? "StatusMobile" : "StatusWifi");
                WifiLabelPrefix.ToolTip = Lang.T(kind == NetworkIdentity.KindWired ? "MainWiredTip"
                                               : kind == NetworkIdentity.KindMobile ? "MainMobileTip" : "MainWifiTip");
            }
            UpdateStatusBarCentre(); // keeps footer WiFi label in sync
        }

        private void UpdateTunnelLabel()
        {
            var active = _vm.TunnelList.FirstOrDefault(t => t.IsActive);
            TunnelLabel.Text = active?.Name ?? Lang.T("StatusNone");
            TunnelLabel.Foreground = active != null
                ? (Brush)FindResource("Success")
                : (Brush)FindResource("TextMuted");

            // Dynamic tooltip: show status text (includes uptime) when active
            TunnelLabel.ToolTip = active != null
                ? $"{active.Name}\n{active.StatusText}\n{Lang.T("MainTunnelType", active.TypeLabel)}"
                : Lang.T("MainNoActiveTunnel");

            UpdateShieldChevron();
        }

        private void UpdateShieldChevron()
        {
            bool anyActive = _vm.TunnelList.Any(t => t.IsActive);
            Application.Current.Resources["ShieldChevronBrush"] =
                anyActive ? FindResource("Accent") : FindResource("TextMuted");
        }

        // ── Taskbar icon (Window.Icon - taskbar button + Alt-Tab) ──────────────
        // Mirrors the tray icon: a theme's appIcon drives both (ThemeManager.ApplyAppIcon
        // sets Theme.AppIcon for this and Theme.TrayIcon for the tray). Window.Icon alone
        // updates the title bar / Alt-Tab thumbnail fine, but the taskbar button's icon is
        // cached from window creation and doesn't reliably re-fetch a live Icon change -
        // an explicit WM_SETICON is needed to force that specific refresh (see
        // RefreshTaskbarButtonIcon). Falls back to the compiled exe icon when unset.
        private ImageSource? _defaultTaskbarIcon;
        private System.Drawing.Icon? _defaultTaskbarWinIcon;

        // WM_SETICON / SetClassLongPtr hand Windows a raw HICON with no notion of .NET
        // object lifetime. Each theme (re-)apply creates fresh Icon objects - once the old
        // ones are no longer referenced anywhere, GC can finalize them, which destroys the
        // native handle Windows' taskbar/window-class icon slot is still holding, leaving a
        // blank icon. Keeping every icon ever assigned to the window alive for the app's
        // lifetime (a handful of small GDI objects at most) avoids that entirely.
        private readonly List<System.Drawing.Icon> _liveTaskbarIcons = new();

        private void UpdateTaskbarIcon()
        {
            BitmapSource? bmp;
            System.Drawing.Icon? smallIcon, bigIcon;
            string source;

            if (Application.Current.Resources["Theme.AppIcon"] is BitmapSource themedBmp)
            {
                bmp        = themedBmp;
                smallIcon  = Application.Current.Resources["Theme.TrayIcon"]      as System.Drawing.Icon;
                bigIcon    = Application.Current.Resources["Theme.TaskbarBigIcon"] as System.Drawing.Icon ?? smallIcon;
                source     = "themed";
            }
            else
            {
                if (_defaultTaskbarIcon == null)
                    (_defaultTaskbarIcon, _defaultTaskbarWinIcon) = LoadDefaultExeIcon();
                bmp       = _defaultTaskbarIcon as BitmapSource;
                smallIcon = _defaultTaskbarWinIcon;
                bigIcon   = _defaultTaskbarWinIcon;
                source    = "default-exe";
            }

            LogSvc.Debug($"[Icon] UpdateTaskbarIcon: source={source} bmp={(bmp != null)} " +
                         $"small={(smallIcon != null ? smallIcon.Handle.ToString() : "null")} " +
                         $"big={(bigIcon != null ? bigIcon.Handle.ToString() : "null")} " +
                         $"runMode={AppRunMode}");

            Icon = bmp;
            RefreshTaskbarButtonIcon(smallIcon, bigIcon);
        }

        /// <summary>Forces the OS taskbar button to re-fetch the window icon - Window.Icon
        /// alone updates the title bar / Alt-Tab thumbnail but doesn't reliably reach the
        /// taskbar button once it already exists (its icon is cached at registration); an
        /// explicit WM_SETICON plus the window class's own icon slot (GCLP_HICON/HICONSM -
        /// some shell code paths read the class icon rather than the per-instance one) is
        /// needed to force that refresh. Small/big are set separately - reusing one
        /// undersized icon for both made the taskbar button look tiny/blurry.</summary>
        private void RefreshTaskbarButtonIcon(System.Drawing.Icon? smallIcon, System.Drawing.Icon? bigIcon)
        {
            if (smallIcon == null && bigIcon == null) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            LogSvc.Debug($"[Icon] RefreshTaskbarButtonIcon: hwnd={hwnd}");
            if (hwnd == IntPtr.Zero) return;

            if (bigIcon != null)
            {
                _liveTaskbarIcons.Add(bigIcon);
                var r1 = SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, bigIcon.Handle);
                var r2 = SetClassLongPtr(hwnd, GCLP_HICON, bigIcon.Handle);
                LogSvc.Debug($"[Icon] big: WM_SETICON prev={r1} SetClassLongPtr prev={r2}");
            }
            if (smallIcon != null)
            {
                _liveTaskbarIcons.Add(smallIcon);
                var r1 = SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, smallIcon.Handle);
                var r2 = SetClassLongPtr(hwnd, GCLP_HICONSM, smallIcon.Handle);
                LogSvc.Debug($"[Icon] small: WM_SETICON prev={r1} SetClassLongPtr prev={r2}");
            }
        }

        /// <summary>Window.Title - what Alt-Tab, the taskbar hover tooltip, and Task
        /// Manager actually read, independent of the custom in-window title bar text.
        /// Kept in step with the theme's app name, same pattern as the tray tooltip.</summary>
        private void UpdateWindowTitle()
        {
            var appName = ThemeManager.Instance.Current.AppName;
            Title = $"{appName} {UpdateChecker.CurrentVersionString} - {Lang.T("TrayIdleSubtitle")}";
            if (TitleVersionTag != null) TitleVersionTag.Text = UpdateChecker.CurrentVersionString;
        }

        private static (ImageSource?, System.Drawing.Icon?) LoadDefaultExeIcon()
        {
            try
            {
                var path = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrEmpty(path)) return (null, null);
                // Not disposed - its Handle is reused by RefreshTaskbarButtonIcon for the
                // lifetime of the app, same as the theme-derived Theme.TrayIcon resource.
                var ico = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (ico == null) return (null, null);
                var src = Imaging.CreateBitmapSourceFromHIcon(
                    ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return (src, ico);
            }
            catch { return (null, null); }
        }

        private void UpdateFooterLabel()
        {
            string modeText = AppRunMode switch
            {
                AppRunModeKind.Managed         => Lang.T("InstallStatusManaged"),
                AppRunModeKind.ManagedPortable => Lang.T("FooterModeManagedPortable"),
                _                              => Lang.T("InstallStatusNotInstalled"),
            };
            FooterLabel.Text = $"{Lang.T("FooterMode")}: {modeText}";
            FooterLabel.SetResourceReference(ForegroundProperty, "TextMuted");  // always grey
        }

        // ── Theme application ─────────────────────────────────────────────────
        /// <summary>
        /// Applies the active theme based on ActiveTheme + SystemThemeMode from config.
        /// Called on startup and after settings are saved.
        /// </summary>
        internal void ApplyThemeFromConfig()
        {
            var cfg = ConfigSvc.Config;
            bool isDark = cfg.SystemThemeMode switch
            {
                "light" => false,
                "dark"  => true,
                _       => ThemeManager.GetSystemIsDark()   // "auto"
            };

            var theme = cfg.ActiveTheme;

            // A managed preset can force a theme that isn't installed in this build. Fetch it from
            // the shared-themes repo in the background and fall back to system colours until it
            // lands (permanently, if the download fails).
            if (!string.IsNullOrEmpty(theme) && theme != "__system__"
                && ConfigSvc.HasManagedPreset && ConfigSvc.IsLocked("ActiveTheme")
                && !ThemeManager.ThemeExists(theme))
            {
                _ = TryInstallPresetThemeAsync(theme);
                theme = "__system__";
            }

            if (string.IsNullOrEmpty(theme) || theme == "__system__")
                ThemeManager.Instance.LoadSystem(isDark);
            else
                ThemeManager.Instance.Load(theme, isDark);

            // Font override: applied after theme so it wins over the theme's own font.
            ThemeManager.ApplyFontOverride(cfg.FontOverrideEnabled, cfg.FontOverrideFamily, cfg.FontOverrideSize);
        }

        /// <summary>
        /// Downloads shared themes from the repo so a preset-forced theme becomes available, then
        /// re-applies the real theme. Best-effort - on failure the app stays on system colours.
        /// </summary>
        private async System.Threading.Tasks.Task TryInstallPresetThemeAsync(string themeName)
        {
            try
            {
                var url = (ConfigSvc.Config.SharedThemesRepoUrl ?? "").Trim();
                if (string.IsNullOrWhiteSpace(url)) url = Models.AppConfig.DefaultSharedThemesRepoUrl;
                await ThemeDownloadService.DownloadAsync(url, ThemeManager.SharedThemeRoot);
                if (ThemeManager.ThemeExists(themeName))
                    Dispatcher.Invoke(ApplyThemeFromConfig);
                else
                    LogSvc.Warn($"Preset theme '{themeName}' not found in the shared-themes repo - using system colours.");
            }
            catch (Exception ex)
            {
                LogSvc.Warn($"Could not fetch preset theme '{themeName}': {ex.Message} - using system colours.");
            }
        }

        internal void ApplyManualMode()
        {
            UpdateFooterLabel();
            RefreshWifiRulesPanel();
            _vm.NotifyRulesColumnChanged();
        }

        // ── Window chrome ─────────────────────────────────────────────────────
        // Standard Windows title-bar behaviour for our custom chrome: double-click toggles maximize,
        // and dragging a maximized window restores it under the cursor (only once the mouse moves).
        private Point? _maxDragStart;

        private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (e.ClickCount == 2)
            {
                _maxDragStart = null;
                MaximizeBtn_Click(sender, e);
                e.Handled = true;
                return;
            }
            if (WindowState == WindowState.Maximized) { _maxDragStart = e.GetPosition(this); return; }
            DragMove();
        }

        private void TitleBar_MouseMove(object sender, MouseEventArgs e)
        {
            if (_maxDragStart is not Point start) return;
            if (e.LeftButton != MouseButtonState.Pressed) { _maxDragStart = null; return; }
            var pos = e.GetPosition(this);
            if (Math.Abs(pos.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _maxDragStart = null;

            // Keep the cursor over the same relative spot of the (narrower) restored title bar.
            double ratio  = ActualWidth > 0 ? pos.X / ActualWidth : 0.5;
            var screenDip = PresentationSource.FromVisual(this)?.CompositionTarget is { } ct
                ? ct.TransformFromDevice.Transform(PointToScreen(pos))
                : PointToScreen(pos);
            WindowState = WindowState.Normal;
            double w = RestoreBounds.Width > 0 ? RestoreBounds.Width : Width;
            Left = screenDip.X - w * ratio;
            Top  = screenDip.Y - pos.Y;
            DragMove();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_reallyClosing) return;   // allow Application.Current.Shutdown()

            // Shift+close (e.g. Alt+F4 while holding Shift) → clean exit
            if ((System.Windows.Input.Keyboard.Modifiers &
                 System.Windows.Input.ModifierKeys.Shift) != 0)
            {
                e.Cancel = true;   // cancel this close; TryExit → ShutdownApp will handle it
                ((App)Application.Current).TryExit();
                return;
            }

            e.Cancel = true;
            Hide();
            TrimMemoryIfEnabled();
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

        /// <summary>When the window goes to the tray: compact the managed heap and hand the freed pages
        /// back to Windows (Task Manager then shows the real footprint). Opt-out: TrimMemoryInTray.
        /// Runs at idle priority; the cost is a slightly slower first redraw after reopening.</summary>
        private void TrimMemoryIfEnabled()
        {
            if (!ConfigSvc.Config.TrimMemoryInTray) return;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                if (IsVisible) return;   // reopened in the meantime
                try
                {
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                        System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
                }
                catch { }
            }));
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e)
        {
            // Shift+X → clean exit (same as tray Exit)
            if ((System.Windows.Input.Keyboard.Modifiers &
                 System.Windows.Input.ModifierKeys.Shift) != 0)
                ((App)Application.Current).TryExit();
            else
            {
                Hide();
                TrimMemoryIfEnabled();
            }
        }

        private void DismissBanner_Click(object sender, RoutedEventArgs e)
            => ErrorBanner.Visibility = Visibility.Collapsed;

        // ── Public API used by Settings/Wizard ───────────────────────────────
        public AppConfig    GetConfig()             => ConfigSvc.Config;
        public static AppConfig? GetConfigStatic()  => null; // removed - use DI
        public void         SaveConfigPublic()      { ConfigSvc.Save(); }
        public void         SaveConfigPublic(string desc)
        {
            ConfigSvc.Save();
            LogSvc.Ok($"Saved: {desc}");
        }
        public void         LogInfoPublic(string msg) => LogSvc.Info(msg);
        public List<string> GetTunnelNames()
        {
            return ConfigSvc.Config.Tunnels
                .Select(t => t.Name)
                .ToList();
        }
        public System.Collections.ObjectModel.ObservableCollection<TunnelRule> GetRules()
        {
            var col = new System.Collections.ObjectModel.ObservableCollection<TunnelRule>(
                ConfigSvc.Config.Rules);
            return col;
        }
        public void AddRulePublic()
        {
            var dlg = new Views.RuleDialog(GetCurrentSsid(), tunnels: GetAvailableTunnels())
                { Owner = this };
            if (dlg.ShowDialog() != true) return;
            var rule = new TunnelRule { Tunnel = dlg.ResultTunnel };
            rule.SetConditions(dlg.ResultConditions);
            ConfigSvc.Config.Rules.Add(rule);
            OnRulesChanged();
        }
        public void EditRulePublic(TunnelRule rule)
        {
            var oldCount = rule.ExecutionCount;
            var dlg = new Views.RuleDialog(GetCurrentSsid(),
                existingName:   rule.Name,
                existingSsid:   rule.Ssid,
                existingTunnel: rule.Tunnel,
                executionCount: rule.ExecutionCount,
                tunnels:        GetAvailableTunnels(),
                existingConditions: rule.EffectiveConditions.Select(c => c.Clone()).ToList(),
                existingDisconnectGroup: rule.DisconnectGroup,
                publicIpEnabled: ConfigSvc.Config.PublicIpEnabled) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            rule.Name   = dlg.ResultName;
            rule.SetConditions(dlg.ResultConditions);
            rule.Tunnel = dlg.ResultTunnel;
            if (dlg.ResultNewCounterValue >= 0) rule.ExecutionCount = dlg.ResultNewCounterValue;
            if (dlg.ResultNewCounterValue >= 0)
                LogSvc.Info($"  Counter: {oldCount} → {dlg.ResultNewCounterValue}");
            OnRulesChanged();
        }
        public void DeleteRulePublic(TunnelRule rule)
        {
            ConfigSvc.Config.Rules.Remove(rule);
            OnRulesChanged();
        }

        private string? GetCurrentSsid() => WifiSvc.CurrentSsid;
        private List<string> GetAvailableTunnels() => GetTunnelNames();

        // ── Orphaned service detection (Settings → Diagnostics) ───────────────
        public record OrphanedService(string ServiceName, string TunnelName);

        /// <summary>Service names queued for deletion - hidden from the orphan list immediately so the
        /// user doesn't see them again while removal is in progress. Pruned once SCM confirms they're gone.</summary>
        private readonly HashSet<string> _pendingOrphanDeletion = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Leftover <c>WireGuardTunnel$</c> services that no active tunnel is using. Both the
        /// WireGuard app and MasselGUARD delete the SCM entry when a tunnel is deactivated, so a
        /// stopped service is debris from a crash / improper shutdown.</summary>
        public List<OrphanedService> GetOrphanedServices()
        {
            var result = new List<OrphanedService>();
            try
            {
                var presentInScm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                const string prefix = "WireGuardTunnel$";
                foreach (var svc in System.ServiceProcess.ServiceController.GetServices())
                {
                    if (!svc.ServiceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    presentInScm.Add(svc.ServiceName);

                    // Running/starting services are in use - not orphans.
                    if (svc.Status is System.ServiceProcess.ServiceControllerStatus.Running
                                   or System.ServiceProcess.ServiceControllerStatus.StartPending)
                        continue;
                    // Already queued for deletion - hide until SCM confirms it is gone.
                    if (_pendingOrphanDeletion.Contains(svc.ServiceName)) continue;

                    var name = svc.ServiceName[prefix.Length..];
                    // A tunnel MasselGUARD is mid-connect on (service created, not yet started), active
                    // or mid-disconnect is not an orphan - otherwise the startup scan races an
                    // auto-connect and flags the brand-new service in its brief Stopped window.
                    // The service name has "_" where the tunnel name may have spaces.
                    if (_vm.TunnelList.Any(t => Models.TunnelName.Clashes(t.Name, name)
                                             && (t.IsConnecting || t.IsActive || t.IsDisconnecting))) continue;

                    result.Add(new OrphanedService(svc.ServiceName, name));
                }
                _pendingOrphanDeletion.RemoveWhere(s => !presentInScm.Contains(s));
            }
            catch { /* SCM enumeration can fail on locked-down hosts - report nothing */ }
            return result;
        }

        public void RemoveOrphan(OrphanedService orphan)
        {
            if (!EnsureElevated()) return;
            _pendingOrphanDeletion.Add(orphan.ServiceName);   // hide from the next scan immediately
            try
            {
                // Stops (if needed) and deletes the SCM entry.
                TunnelDll.ForceRemoveService(orphan.ServiceName);
                LogSvc.Ok($"Orphan removed: {orphan.TunnelName}");
            }
            catch (Exception ex)
            {
                _pendingOrphanDeletion.Remove(orphan.ServiceName);   // failed - let it reappear
                LogSvc.Warn($"Remove orphan failed ({orphan.TunnelName}): {ex.Message}");
            }
        }

        /// <summary>Normalises a version string for equality comparison - strips a leading "v", a
        /// "+git-hash" suffix, and any trailing zero components, so "4.2.0", "v4.2.0" and "4.2.0.0"
        /// all compare equal. (The PE FileVersion resource is always padded to 4 parts - "4.2.0.0" -
        /// while the managed version string is "4.2.0"; without trimming the pad they never matched
        /// and the "overwrite installed version" prompt reappeared even right after an overwrite.)</summary>
        private static string NormaliseVersion(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return "";
            var nums = v.Trim().TrimStart('v', 'V').Split('+')[0].Split('.')
                        .Select(p => int.TryParse(p, out int n) ? n : 0)
                        .ToList();
            while (nums.Count > 1 && nums[^1] == 0) nums.RemoveAt(nums.Count - 1);
            return string.Join('.', nums);
        }

        /// <summary>Splits a full version string into its "major.minor.patch" base and its build
        /// stamp (the 4th component - a YYMMDDHHMM timestamp). A "0" or missing 4th part (the padded
        /// FileVersion resource) yields an empty build stamp, not "0".</summary>
        private static (string ver, string build) SplitVersion(string full)
        {
            return UpdateChecker.SplitFullVersion(full);
        }

        private static bool IsVersionNewer(string current, string previous)
        {
            static int[] Parse(string v)
            {
                var parts = v.TrimStart('v','V').Split('.');
                return parts.Select(p => int.TryParse(p, out int n) ? n : 0).ToArray();
            }
            var c = Parse(current);
            var p = Parse(previous);
            int len = Math.Max(c.Length, p.Length);
            for (int i = 0; i < len; i++)
            {
                int cv = i < c.Length ? c[i] : 0;
                int pv = i < p.Length ? p[i] : 0;
                if (cv != pv) return cv > pv;
            }
            return false;
        }

        /// <summary>Collapses (or restores) the Rules column of the tunnel and DNS lists: the header,
        /// the cells AND the column width, so the freed space goes to the other columns.</summary>
        private void ApplyRulesColumnLayout()
        {
            _rulesColShown = _vm.RulesColumnVisibility == Visibility.Visible;
            // Resize handles: the splitters need the Rules column beside them, the thumb works without it.
            if (TunSplitStatus != null) TunSplitStatus.Visibility = _rulesColShown ? Visibility.Visible : Visibility.Collapsed;
            if (TunSplitAction != null) TunSplitAction.Visibility = _rulesColShown ? Visibility.Visible : Visibility.Collapsed;
            if (TunActionThumb != null) TunActionThumb.Visibility = _rulesColShown ? Visibility.Collapsed : Visibility.Visible;
            if (DnsRulesThumb  != null) DnsRulesThumb.Visibility  = _rulesColShown ? Visibility.Visible : Visibility.Collapsed;
            if (!_colInitDone) return;
            if (!_rulesColShown)
            {
                TunColDef2.MinWidth = 0; TunColDef2.MaxWidth = 0; TunColDef2.Width = new GridLength(0); _vm.TunCol2W = 0;
                DnsColDef3.MinWidth = 0; DnsColDef3.MaxWidth = 0; DnsColDef3.Width = new GridLength(0); _vm.DnsCol3W = 0;
            }
            else
            {
                TunColDef2.MaxWidth = double.PositiveInfinity; TunColDef2.MinWidth = 30; TunColDef2.Width = new GridLength(50);
                DnsColDef3.MaxWidth = double.PositiveInfinity; DnsColDef3.MinWidth = 40; DnsColDef3.Width = new GridLength(52);
            }
            ApplyColumnLayouts();
        }

        public void UpdateRulesColumnVisibility()
        {
            ApplyRulesColumnLayout();
            bool show = ConfigSvc.Config.ShowTunnelRulesColumn;
            var vis   = show ? Visibility.Visible : Visibility.Collapsed;

            // Header column
            if (RulesColHeader != null) RulesColHeader.Visibility = vis;

            // Collapse the column width so it takes no space when hidden
            // The header bar and DataTemplate both use a 5-column Grid.
            // We can't easily set ColumnDefinition.Width from code-behind on a DataTemplate,
            // but setting the header TextBlock to Collapsed shrinks visually;
            // the row cells are also bound to Visibility via the converter-free approach below.
            // Best approach: tag the ListView with a resource key and update all rendered rows.
            foreach (var item in TunnelsListView.Items)
            {
                var container = TunnelsListView.ItemContainerGenerator
                    .ContainerFromItem(item) as System.Windows.Controls.ListViewItem;
                if (container == null) continue;
                var cell = FindChild<System.Windows.Controls.TextBlock>(container,
                    tb => tb.GetValue(System.Windows.FrameworkElement.NameProperty) as string == "RulesCountCell"
                          || (tb.Text != null && tb.DataContext is TunnelEntryViewModel));
                if (cell != null) cell.Visibility = vis;
            }
        }

        private static T? FindChild<T>(DependencyObject parent, Func<T, bool>? predicate = null)
            where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t && (predicate == null || predicate(t))) return t;
                var found = FindChild<T>(child, predicate);
                if (found != null) return found;
            }
            return null;
        }

        private void TunnelItem_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is not System.Windows.Controls.ListViewItem item) return;
            var entry = item.DataContext as TunnelEntryViewModel;
            if (entry == null) return;
            e.Handled = true;

            ShowTunnelPopup(entry, e);
        }

        private Window? _tunnelPopup;

        private void ShowTunnelPopup(TunnelEntryViewModel entry,
            System.Windows.Input.MouseButtonEventArgs mouseEvent)
        {
            _tunnelPopup?.Close();

            var surface   = (Brush)FindResource("Surface");
            var textPri   = (Brush)FindResource("TextPrimary");
            var textMuted = (Brush)FindResource("TextMuted");
            var accent    = (Brush)FindResource("Accent");
            var success   = (Brush)FindResource("Success");
            var border    = (Brush)FindResource("BorderColor");
            var hover     = (Brush)FindResource("ListHover");
            var fontFam   = (System.Windows.Media.FontFamily)FindResource("Theme.FontFamily");
            var corner    = (CornerRadius)FindResource("Theme.CornerRadius");

            // ── Build menu items ──────────────────────────────────────────────
            var items = new List<(string label, Brush icon, Action action)>();

            if (entry.IsDefaultTunnel)
                items.Add((Lang.T("CtxClearDefault"), textMuted,
                    () => { ConfigSvc.Config.DefaultAction = "none";
                            ConfigSvc.Config.DefaultTunnel = "";
                            ApplyDefaultTunnelChange(); }));
            else
                items.Add(("⚡  " + Lang.T("CtxSetDefault"), accent,
                    () => { ConfigSvc.Config.DefaultAction = "activate";
                            ConfigSvc.Config.DefaultTunnel = entry.Name;
                            ApplyDefaultTunnelChange(); }));

            if (entry.IsOpenProtection)
                items.Add((Lang.T("CtxClearOpen"), textMuted,
                    () => { ConfigSvc.Config.OpenWifiTunnel = "";
                            ApplyDefaultTunnelChange(); }));
            else
                items.Add(("🔓  " + Lang.T("CtxSetOpen"), success,
                    () => { ConfigSvc.Config.OpenWifiTunnel = entry.Name;
                            ApplyDefaultTunnelChange(); }));

            if (entry.IsConnectOnStart)
                items.Add((Lang.T("CtxClearStart"), textMuted,
                    () => { ConfigSvc.Config.ConnectOnStartTunnel = "";
                            ApplyDefaultTunnelChange(); }));
            else
                items.Add(("🚀  " + Lang.T("CtxSetStart"), accent,
                    () => { ConfigSvc.Config.ConnectOnStartTunnel = entry.Name;
                            ApplyDefaultTunnelChange(); }));

            // QR export - not offered when a managed policy locks Tunnels (private keys).
            if (!ConfigSvc.TunnelsLocked)
                items.Add(("▦  " + Lang.T("MenuShowQr"), textPri, () => ShowQrFor(entry)));

            // ── Build the popup window ────────────────────────────────────────
            var popup = new Window
            {
                WindowStyle         = WindowStyle.None,
                AllowsTransparency  = true,
                Background          = System.Windows.Media.Brushes.Transparent,
                ResizeMode          = ResizeMode.NoResize,
                ShowInTaskbar       = false,
                SizeToContent       = SizeToContent.WidthAndHeight,
                Topmost             = true,
                Owner               = this,
            };

            var stack = new System.Windows.Controls.StackPanel { Background = surface };

            foreach (var (label, iconBrush, action) in items)
            {
                var row = new System.Windows.Controls.Border
                {
                    Background    = System.Windows.Media.Brushes.Transparent,
                    Padding       = new Thickness(14, 9, 14, 9),
                };
                var tb = new System.Windows.Controls.TextBlock
                {
                    Text       = label,
                    Foreground = iconBrush,
                    FontFamily = fontFam,
                };
                tb.SetResourceReference(FontSizeProperty, "Theme.FontSize");
                row.Child = tb;

                var capturedAction = action;
                row.MouseEnter += (_, _) => row.Background = hover;
                row.MouseLeave += (_, _) => row.Background = System.Windows.Media.Brushes.Transparent;
                row.MouseLeftButtonUp += (_, _) =>
                {
                    try { if (popup.IsLoaded) popup.Close(); } catch { }
                    _tunnelPopup = null;
                    capturedAction();
                };
                row.Cursor = System.Windows.Input.Cursors.Hand;
                stack.Children.Add(row);

                // Separator between items
                if (label != items[^1].label)
                    stack.Children.Add(new System.Windows.Controls.Border
                    {
                        Height     = 1,
                        Background = border,
                        Margin     = new Thickness(0),
                    });
            }

            popup.Content = new System.Windows.Controls.Border
            {
                Background      = surface,
                BorderBrush     = border,
                BorderThickness = new Thickness(1),
                CornerRadius    = corner,
                Child           = stack,
                Effect          = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color     = System.Windows.Media.Colors.Black,
                    Opacity   = 0.4,
                    BlurRadius= 12,
                    ShadowDepth = 3,
                    Direction = 270,
                },
            };

            // Position at the exact mouse click point (DPI-aware)
            var mousePos   = mouseEvent.GetPosition(this);
            var screenPt   = PointToScreen(mousePos);
            // Convert from physical pixels to WPF DIPs
            var source     = PresentationSource.FromVisual(this);
            double dpiX    = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiY    = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            popup.Left     = screenPt.X / dpiX;
            popup.Top      = screenPt.Y / dpiY;

            popup.Deactivated += (_, _) =>
            {
                try { if (popup.IsLoaded) popup.Close(); } catch { }
                _tunnelPopup = null;
            };
            popup.KeyDown += (_, ke) =>
            {
                if (ke.Key == System.Windows.Input.Key.Escape)
                {
                    try { if (popup.IsLoaded) popup.Close(); } catch { }
                    _tunnelPopup = null;
                }
            };

            _tunnelPopup = popup;
            popup.Show();
        }

        // ── WiFi rule drag-to-reorder ─────────────────────────────────────────
        private WifiRuleRow? _dragRule;
        private System.Windows.Point _rulesDragStart;

        private void WifiRule_PreviewMouseDown(object sender,
            System.Windows.Input.MouseButtonEventArgs e)
        {
            _rulesDragStart = e.GetPosition(null);
            _dragRule       = (e.OriginalSource as FrameworkElement)
                              ?.DataContext as WifiRuleRow;
        }

        private void WifiRule_PreviewMouseMove(object sender,
            System.Windows.Input.MouseEventArgs e)
        {
            if (_dragRule == null || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
            var delta = e.GetPosition(null) - _rulesDragStart;
            if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
            DragDrop.DoDragDrop(WifiRulesListView, _dragRule,
                DragDropEffects.Move);
            RemoveListDropLine();   // drag finished or cancelled
            _dragRule = null;
        }

        private void WifiRule_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(typeof(WifiRuleRow)))
            { e.Effects = DragDropEffects.None; e.Handled = true; return; }
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            ShowListDropLine(WifiRulesListView, e, e.Data.GetData(typeof(WifiRuleRow)) as WifiRuleRow);
        }

        private void WifiRule_DragLeave(object sender, DragEventArgs e)
            => RemoveListDropLineIfOutside(WifiRulesListView, e);

        private void WifiRule_Drop(object sender, DragEventArgs e)
        {
            RemoveListDropLine();
            if (e.Data.GetData(typeof(WifiRuleRow)) is not WifiRuleRow draggedRow) return;
            var target = GetItemUnderCursor<WifiRuleRow>(WifiRulesListView, e.GetPosition(WifiRulesListView));
            if (target == null || ReferenceEquals(target, draggedRow)) return;

            // Resolve by the row's own rule instance - matching on SSID text picked the wrong rule
            // when several rules share a display value (e.g. two "Untrusted networks" rules).
            var rules = ConfigSvc.Config.Rules;
            int si = rules.IndexOf(draggedRow.Rule);
            int ti = rules.IndexOf(target.Rule);
            // Land exactly where the drop line was drawn (above / below the target row).
            if (!MoveToDropLine(rules, si, ti, WifiRulesListView, target, e)) return;
            ConfigSvc.Save();
            RefreshWifiRulesPanel();
        }

        // ── WiFi rule edit buttons ────────────────────────────────────────────
        private void WifiRulesListView_SelectionChanged(object sender,
            System.Windows.Controls.SelectionChangedEventArgs e)
        {
            bool hasSelection = WifiRulesListView.SelectedItem != null;
            bool rulesLocked  = ConfigSvc.IsLocked("Rules");
            if (WifiRuleEditBtn   != null) WifiRuleEditBtn.IsEnabled   = hasSelection && !rulesLocked;
            if (WifiRuleDeleteBtn != null) WifiRuleDeleteBtn.IsEnabled = hasSelection && !rulesLocked;
            if (WifiRuleTestBtn   != null) WifiRuleTestBtn.IsEnabled   = hasSelection;   // read-only, allowed under a locked policy
            if (WifiRuleToggleBtn != null)
            {
                WifiRuleToggleBtn.IsEnabled = hasSelection && !rulesLocked;
                // Label reflects what the button will DO to the selected rule.
                bool enabled = (WifiRulesListView.SelectedItem as WifiRuleRow)?.Rule.Enabled ?? true;
                WifiRuleToggleBtn.Content = Lang.T(enabled ? "BtnDisableRule" : "BtnEnableRule");
            }
        }

        /// <summary>
        /// Call after ANY change to <c>ConfigSvc.Config.Rules</c>. Persists the change,
        /// refreshes the WiFi rules panel, and rebuilds BOTH the tunnel VMs and the
        /// grouped list view so the per-tunnel rule-count column reflects it.
        /// <c>RebuildTunnelList</c> alone is not enough: <c>TunnelsListView</c> is bound to
        /// a <c>.ToList()</c> snapshot produced by <c>ApplyGroupFilter</c> (via
        /// <c>RebuildTunnelGroups</c>), not to the live <c>_vm.TunnelList</c> collection, so
        /// without the group rebuild the column keeps showing the pre-change VMs.
        /// </summary>
        public void OnRulesChanged()
        {
            ConfigSvc.Save();
            RefreshWifiRulesPanel();
            _vm.RebuildTunnelList();
            RebuildTunnelGroups();
            RebuildDnsPanel();   // rule DNS-usage counts may have changed
        }

        /// <summary>(id, name) pairs of the configured DNS profiles, for the rule dialog's picker.</summary>
        private System.Collections.Generic.List<(string id, string name)> DnsProfileChoices()
            => ConfigSvc.Config.DnsProfiles.Select(p => (p.Id, p.Name)).ToList();

        /// <summary>Apply the feature-module flags to the main-window UI. Thin wrapper over the
        /// central <see cref="UpdateContentLayout"/> (which also handles the log-collapse layout).</summary>
        public void ApplyFeatureVisibility() => UpdateContentLayout();

        /// <summary>
        /// Single source of truth for the two-column content layout, from the feature flags
        /// (<c>EnableTunnels</c>/<c>EnableDns</c>) and the log-collapse state (<c>_logPanelVisible</c>).
        /// Left column = Tunnels (rows 0-2) over WiFi rules (rows 3-5); right column = DNS profiles
        /// (rows 0-2, aligned row-for-row with Tunnels) over the Activity log (rows 3-5). See
        /// docs/dev/Reference.md section 47.
        /// </summary>
        private void UpdateContentLayout()
        {
            // Pure geometry first (rows/columns/spans/heights + log placement) - no side effects, so
            // RefreshWifiRulesPanel can reuse it without re-running DNS rebuilds.
            ApplyContentGeometry();

            bool tunnelsOn = ConfigSvc.Config.EnableTunnels;
            bool dnsOn     = ConfigSvc.Config.EnableDns;

            // ── Info panel: the Data-usage pane is per-tunnel - hide its toggle in DNS-only. ──
            if (ModeUsageBtn != null) ModeUsageBtn.Visibility = tunnelsOn ? Visibility.Visible : Visibility.Collapsed;
            if (!tunnelsOn && ModeUsageBtn?.IsChecked == true) ModeUsageBtn.IsChecked = false;

            if (dnsOn) RebuildDnsPanel(); else _vm.RestoreDnsOverrides();
            RefreshSectionToggleButtons();
            ApplyWifiColVisibility();   // drop the Tunnel/DNS columns when their feature is off
            ApplyColumnLayouts();       // the panels may now share (or no longer share) a row: pick that mode's widths
        }

        /// <summary>
        /// Side-effect-free layout geometry for the two-column content grid: which sections are
        /// visible, the row heights, and where the Activity log sits. Called by
        /// <see cref="UpdateContentLayout"/> and by <see cref="RefreshWifiRulesPanel"/> so the log
        /// placement stays correct no matter which one runs last.
        /// <para>Left column = Tunnels (rows 0-2) over WiFi rules (rows 3-5). Right column = DNS
        /// profiles (rows 0-2) over the Activity log (rows 3-5). When the WiFi rules are hidden the
        /// log takes the whole bottom width (stretched horizontally) rather than pushing DNS down,
        /// and it never collapses just because the WiFi rules are hidden.</para>
        /// </summary>
        private void ApplyContentGeometry()
        {
            var cfg = ConfigSvc.Config;
            // Module enabled (feature runs) vs. section shown (top-bar toggle hides the UI only).
            bool tunnelsOn  = cfg.EnableTunnels;
            bool dnsOn      = cfg.EnableDns;
            bool tunnels    = tunnelsOn && cfg.TunnelsSectionVisible;
            bool dns        = dnsOn && cfg.DnsSectionVisible;
            bool logVisible = cfg.ActivityLogEnabled && _logPanelVisible;   // disabled log = hidden too
            bool wifiShown  = !cfg.ManualMode && cfg.ShowWifiRulesOnMainWindow;
            // ── Consistent 2x2 placement ─────────────────────────────────────────
            // Top row (grid rows 0-2): WireGuard (left) + DNS (right).
            // Bottom row (grid rows 3-5): Automation (left) + Activity log (right).
            // A right column exists only when a panel actually occupies it (WireGuard&&DNS, or
            // Automation&&log); otherwise the lone panel in that row spans full width. Applying the
            // same rule to every row makes the behaviour identical no matter which panels are on.
            bool topPresent     = tunnels || dns;
            bool bottomPresent  = wifiShown || logVisible;
            bool bothRegions    = topPresent && bottomPresent;
            bool rightColNeeded = (tunnels && dns) || (wifiShown && logVisible);
            var  auto = GridLength.Auto;
            var  zero = new GridLength(0);
            // WireGuard (tunnels) - left, rows 0-2. Spans full width when DNS is hidden.
            var tv = tunnels ? Visibility.Visible : Visibility.Collapsed;
            int tunnelSpan = dns ? 1 : 3;
            foreach (var el in new FrameworkElement?[] { TunnelsHeaderGrid, TunnelBoxBorder, TunnelButtonsPanel })
            {
                if (el == null) continue;
                el.Visibility = tv;
                Grid.SetColumn(el, 0);
                Grid.SetColumnSpan(el, tunnelSpan);
            }
            // The header row carries a MinHeight for a stable WireGuard/DNS header strip; release it
            // when neither top panel is shown, otherwise it leaves an empty band above Automation/log.
            if (TopHeaderRow != null) TopHeaderRow.MinHeight = topPresent ? 30 : 0;
            if (TunnelsListRow != null)
                TunnelsListRow.Height = topPresent ? new GridLength(5, GridUnitType.Star) : new GridLength(0);

            // DNS - top-right when WireGuard is shown, else it takes the left column full width.
            var dv = dns ? Visibility.Visible : Visibility.Collapsed;
            int dnsCol  = tunnels ? 2 : 0;
            int dnsSpan = tunnels ? 1 : 3;
            foreach (var el in new FrameworkElement?[] { DnsHeaderPanel, DnsPanelBox, DnsButtonsPanel })
            {
                if (el == null) continue;
                el.Visibility = dv;
                Grid.SetColumn(el, dnsCol);
                Grid.SetColumnSpan(el, dnsSpan);
            }

            // Bottom rows (3-5): the Automation header/button rows exist only when Automation is
            // shown; the panel row carries the star height whenever anything sits in the bottom.
            if (WifiRulesHeaderRow != null) WifiRulesHeaderRow.Height = wifiShown ? auto : zero;
            if (WifiRulesBtnsRow   != null) WifiRulesBtnsRow.Height   = wifiShown ? auto : zero;
            if (WifiRulesPanelRow  != null)
                WifiRulesPanelRow.Height = bottomPresent ? new GridLength(2, GridUnitType.Star) : zero;
            ApplyRowCaps();   // row heights follow the WireGuard / Automation lists (see ApplyRowCaps)

            // Automation (WiFi rules) - left, rows 3-5. Spans full width when the log is hidden.
            int autoSpan = logVisible ? 1 : 3;
            foreach (var el in new FrameworkElement?[] { WifiRulesHeader, WifiRulesPanel, WifiRuleButtonsPanel })
            {
                if (el == null) continue;
                Grid.SetColumn(el, 0);
                Grid.SetColumnSpan(el, autoSpan);
            }

            // Activity log - bottom-right beside Automation, else full width. Always in the bottom
            // rows; the empty top rows collapse on their own so a lone log fills the whole area.
            if (LogPanelGrid != null)
            {
                Grid.SetRow(LogPanelGrid, 3);
                Grid.SetRowSpan(LogPanelGrid, 3);
                Grid.SetColumn(LogPanelGrid, wifiShown ? 2 : 0);
                Grid.SetColumnSpan(LogPanelGrid, wifiShown ? 1 : 3);
                LogPanelGrid.Visibility = logVisible ? Visibility.Visible : Visibility.Collapsed;
            }

            // The Automation header (row 3) and the log's own header row both carry MinHeight=24 and
            // the SAME margin, so the two list column-headers line up without a shared-size group
            // (shared size + star sizing can crash WPF's arrange on some themes). The 12px top gap
            // only exists to separate them from a top panel; with no top panel they sit at the top.
            var bottomHeaderMargin = new Thickness(0, topPresent ? 12 : 0, 0, 6);
            if (WifiRulesHeader != null) WifiRulesHeader.Margin = bottomHeaderMargin;
            if (LogHeaderGrid   != null) LogHeaderGrid.Margin   = bottomHeaderMargin;

            // Right column exists only when a panel actually occupies it.
            MainContentGrid.ColumnDefinitions[1].Width = rightColNeeded ? new GridLength(10) : new GridLength(0);
            MainContentGrid.ColumnDefinitions[2].Width = rightColNeeded ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

            // Empty state: when every section is hidden/disabled, show the centred "not using
            // MasselGUARD to its full potential" placeholder instead of a blank window.
            // Charts count as shown only when the panel is ACTUALLY visible - mirror the exact
            // condition ApplyInfoSectionMode uses (a hidden-because-no-data panel must not suppress
            // the empty state even though ChartsSectionVisible is still true).
            bool chartsChartable = (cfg.ShowTimeline   && cfg.StoreConnectionHistory)
                                || (cfg.ShowWifiInChart && cfg.StoreWifiHistory)
                                || cfg.StoreConnectionHistory;
            bool chartsShown = chartsChartable && cfg.ChartsEnabled && cfg.ChartsSectionVisible;
            bool anythingVisible = tunnels || dns || wifiShown || logVisible || chartsShown;
            if (EmptyStateOverlay != null)
                EmptyStateOverlay.Visibility = anythingVisible ? Visibility.Collapsed : Visibility.Visible;

            // Keep MinHeight in step with the content (grow-only here - never yanks the window
            // smaller while the user is just editing). Section toggles request a snap separately.
            QueueWindowSizeSync(false);
        }

        /// <summary>Log level Debug: one block with the facts a bug report needs (version, system, account, how MasselGUARD runs).
        /// Written once at start; nothing is collected or sent anywhere. English like the rest of the log.</summary>
        private void WriteDebugStartupBlock()
        {
            if (!LogSvc.IsDebug) return;
            string Safe(Func<string> f) { try { return f(); } catch (Exception ex) { return "? (" + ex.Message + ")"; } }
            var cfg = ConfigSvc.Config;
            bool elevated = Safe(() => new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator).ToString()) == "True";
            var lines = new (string Label, string Value)[]
            {
                ("Version",      Safe(() => $"{UpdateChecker.VersionWithCodename} (build {UpdateChecker.BuildStamp})")),
                ("Started from", Environment.ProcessPath ?? AppContext.BaseDirectory),
                ("OS",           Safe(() => $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}), Windows {Environment.OSVersion.Version}")),
                (".NET",         Safe(() => $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, process {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}")),
                ("User",         $"{Environment.UserDomainName}\\{Environment.UserName}, {(elevated ? "elevated" : "not elevated")}"),
                ("Run mode",     AppRunMode.ToString()),
                ("Back-end",     Backend.IsService ? "MasselGUARD service" : "direct (in-process)"),
                ("Service",      Safe(() => Services.ServiceInstaller.Status()?.ToString() ?? "not installed")),
                ("Language",     $"{cfg.Language} (culture {Lang.Culture.Name})"),
                ("Theme",        cfg.ActiveTheme),
                ("Features",     $"tunnels {(cfg.EnableTunnels ? "on" : "off")}, DNS {(cfg.EnableDns ? "on" : "off")}, automation {(cfg.ManualMode ? "off (manual mode)" : "on")}, headless {(cfg.HeadlessAutomation ? "on" : "off")}"),
                ("Counts",       $"{cfg.Tunnels.Count} tunnel(s), {cfg.Rules.Count} rule(s), {cfg.DnsProfiles.Count} DNS profile(s)"),
                ("Config",       Safe(() => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MasselGUARD", "config.json"))),
            };
            foreach (var (label, value) in lines) LogSvc.Debug($"Startup: {label,-12} {value}");
        }

        // ── List-row heights ───────────────────────────────────────────────────
        // When both the top (WireGuard | DNS) and bottom (Automation | Activity log) regions are shown,
        // each row is sized by its LEFT list - the tunnels and the automation rules - to fit its entries
        // (at least MinVisibleRows, at most ListRowMaxHeight). The DNS profiles and the log beside them
        // don't grow the row; they scroll. A lone region still fills the content area (no cap), so a
        // single panel stretches down to the history panel.
        private const int MinVisibleRows = 4;
        private const int MinVisibleRowsBottom = 6;   // the Automation list (and the log beside it) start taller than the tunnel list
        private double _topRowCap = ListRowMaxHeight;
        private bool   _rowsBothShown;
        private double _bottomRowCap = ListRowMaxHeight;
        private readonly Dictionary<System.Windows.Controls.ListView, double> _rowHeightCache = new();

        private void ApplyRowCaps()
        {
            var cfg = ConfigSvc.Config;
            bool tunnels = cfg.EnableTunnels && cfg.TunnelsSectionVisible;
            bool dns     = cfg.EnableDns && cfg.DnsSectionVisible;
            bool log     = cfg.ActivityLogEnabled && _logPanelVisible;
            bool wifi    = !cfg.ManualMode && cfg.ShowWifiRulesOnMainWindow;
            bool top = tunnels || dns, bottom = wifi || log, both = top && bottom;

            double topCap = !both ? double.PositiveInfinity
                          : tunnels ? FitListRows(TunnelBoxBorder, TunnelsListView)
                          :           FitListRows(DnsPanelBox, DnsProfilesPanelList);
            double botCap = !both ? double.PositiveInfinity
                          : wifi    ? FitListRows(WifiRulesPanel, WifiRulesListView, MinVisibleRowsBottom)
                          :           ListRowMaxHeight;   // log only: keep the standard cap
            _bottomRowCap = double.IsPositiveInfinity(botCap) ? ListRowMaxHeight : botCap;
            _topRowCap = double.IsPositiveInfinity(topCap) ? ListRowMaxHeight : topCap;
            _rowsBothShown = both;

            // With both regions shown the caps are the MINIMUM (everything fits without scrolling) and the rows
            // are star-weighted by those minimums, so when the window is dragged taller every box grows by the
            // same ratio instead of leaving empty space. (SyncWindowToContent bounds them while it measures.)
            if (TunnelsListRow != null)
            {
                TunnelsListRow.MaxHeight = double.PositiveInfinity;
                TunnelsListRow.MinHeight = !top ? 0 : both ? topCap : 165;
                TunnelsListRow.Height = both ? new GridLength(topCap, GridUnitType.Star) : new GridLength(5, GridUnitType.Star);
            }
            if (WifiRulesPanelRow != null)
            {
                WifiRulesPanelRow.MaxHeight = double.PositiveInfinity;
                WifiRulesPanelRow.MinHeight = !bottom ? 0 : both ? botCap : (wifi ? 152 : 90);
                WifiRulesPanelRow.Height = both ? new GridLength(botCap, GridUnitType.Star) : new GridLength(2, GridUnitType.Star);
            }
        }

        /// <summary>Height of the list card <paramref name="box"/> that shows <paramref name="lv"/>'s entries
        /// without scrolling - at least MinVisibleRows rows, at most ListRowMaxHeight. Chrome (column
        /// header, borders, margins) = card height minus the list's own height; the row height is measured
        /// from a realized row (remembered for when the list is empty).</summary>
        private double FitListRows(FrameworkElement? box, System.Windows.Controls.ListView? lv, int minRows = MinVisibleRows)
        {
            if (box == null || lv == null || box.ActualHeight <= 0 || lv.ActualHeight <= 0) return ListRowMaxHeight;
            double chrome = box.ActualHeight - lv.ActualHeight + box.Margin.Top + box.Margin.Bottom;

            if (lv.Items.Count > 0 &&
                lv.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement row && row.ActualHeight > 0)
                _rowHeightCache[lv] = row.ActualHeight;
            if (!_rowHeightCache.TryGetValue(lv, out var rowH)) return ListRowMaxHeight;   // not measured yet

            int rows = Math.Max(minRows, lv.Items.Count);
            return Math.Min(ListRowMaxHeight, Math.Ceiling(chrome + rows * rowH + 4));   // +4: list border slack
        }

        /// <summary>Coalesce a content-driven window-size pass to the next layout tick. <paramref
        /// name="snap"/> sets the window Height to the content minimum (shrink-to-fit on a section
        /// toggle); otherwise MinHeight is refreshed and Height only grows if it would clip.</summary>
        private void QueueWindowSizeSync(bool snap)
        {
            _sizeSyncSnap |= snap;
            if (_sizeSyncQueued) return;
            _sizeSyncQueued = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                _sizeSyncQueued = false;
                bool snapNow = _sizeSyncSnap;
                _sizeSyncSnap = false;
                SyncWindowToContent(snapNow);
            }));
        }

        /// <summary>
        /// Size the window to its visible content. The content grid is measured with unbounded height;
        /// the capped star rows (tunnel / WiFi / DNS lists) then contribute at most ListRowMaxHeight
        /// and the Auto rows (headers, button strips, charts) their real height - the sum is the height
        /// at which nothing clips and there is no dead space between the content and the charts.
        ///
        /// The activity log SPANS its rows, and WPF does not reliably clamp a spanning element to the
        /// spanned rows' MaxHeight during measure - a long log would otherwise report its full content
        /// height and over-measure the window (leaving a gap above the charts). So the log's list is
        /// temporarily bounded for the probe; the real layout is unaffected (the star row bounds it).
        /// The result is the window Height (both directions) and MinHeight.
        /// </summary>
        private void SyncWindowToContent(bool snapHeight)
        {
            if (RootContentGrid == null || WindowState == WindowState.Maximized) return;

            // Bound the probe only. With Automation shown, the log's header and button strip line up
            // with Automation's own (Auto) header/button rows, so the list alone gets the row cap.
            // Without Automation those rows are collapsed and the log's header + buttons sit inside
            // the capped row too - subtract them, or the probe over-measures by that much and leaves
            // an empty band above the history panel.
            ApplyRowCaps();   // row heights follow the current tunnel / rule counts
            var cfgNow = ConfigSvc.Config;
            bool automationShown = !cfgNow.ManualMode && cfgNow.ShowWifiRulesOnMainWindow;
            double logProbeCap = automationShown ? _bottomRowCap : ListRowMaxHeight;
            if (!automationShown && LogHeaderGrid != null && LogExportRow != null)
                logProbeCap = Math.Max(40, ListRowMaxHeight
                    - LogHeaderGrid.DesiredSize.Height - LogExportRow.DesiredSize.Height);   // DesiredSize includes margins
            double savedLogMax = LogContent?.MaxHeight ?? double.PositiveInfinity;
            if (LogContent != null) LogContent.MaxHeight = logProbeCap;

            // The rows may grow (see ApplyRowCaps); for the probe they are bounded to their fitted height.
            if (_rowsBothShown && TunnelsListRow != null && WifiRulesPanelRow != null)
            {
                TunnelsListRow.MaxHeight = _topRowCap;
                WifiRulesPanelRow.MaxHeight = _bottomRowCap;
            }
            double w = ActualWidth > 0 ? ActualWidth : Width;
            RootContentGrid.Measure(new Size(w, double.PositiveInfinity));
            double natural = RootContentGrid.DesiredSize.Height + 2;   // + OuterBorder top/bottom (1px each)
            if (TunnelsListRow != null) TunnelsListRow.MaxHeight = double.PositiveInfinity;
            if (WifiRulesPanelRow != null) WifiRulesPanelRow.MaxHeight = double.PositiveInfinity;
            RootContentGrid.InvalidateMeasure();                       // drop the probe; real pass re-measures

            if (LogContent != null) LogContent.MaxHeight = savedLogMax;  // restore for the real layout

            double maxH = SystemParameters.WorkArea.Height;
            natural = Math.Max(360, Math.Min(natural, maxH));

            MinHeight = natural;
            // Snap Height to the measured content in BOTH directions: shorter would clip, taller would
            // leave dead space between the content and the charts. (snapHeight kept for callers; we fit
            // either way.)
            _ = snapHeight;
            if (Math.Abs(Height - natural) > 0.5) Height = natural;
        }

        // ── DNS profiles panel buttons (main window) ────────────────────────────
        private Models.DnsProfile? SelectedDnsPanelProfile()
            => DnsProfilesPanelList?.SelectedItem is DnsProfileRow row
                 ? ConfigSvc.Config.DnsProfiles.FirstOrDefault(p => p.Id == row.Id)
                 : null;

        private void DnsPanelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            bool sel = DnsProfilesPanelList?.SelectedItem != null;
            if (DnsPanelEditBtn   != null) DnsPanelEditBtn.IsEnabled   = sel;
            if (DnsPanelDeleteBtn != null) DnsPanelDeleteBtn.IsEnabled = sel;
        }

        private void DnsPanelRevertDefault_Click(object sender, RoutedEventArgs e)
        {
            _vm.ManualRevertToDefault();
            RebuildDnsPanel();
        }

        /// <summary>Open the More… dropdown (presets / import / export) under the button.</summary>
        private void DnsPanelMore_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button b && b.ContextMenu != null)
            {
                b.ContextMenu.PlacementTarget = b;
                b.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                b.ContextMenu.IsOpen = true;
            }
        }

        private void DnsPanelAdd_Click(object sender, RoutedEventArgs e)
        {
            var created = Views.DnsProfileEditor.Show(this, null, ConfigSvc.Config);
            if (created == null) return;
            ConfigSvc.Config.DnsProfiles.Add(created);
            ConfigSvc.Save();
            LogSvc.Ok($"DNS profile added: {created.Name}");
            RebuildDnsPanel();
        }

        private void DnsPanelEdit_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedDnsPanelProfile();
            if (sel == null) return;
            var edited = Views.DnsProfileEditor.Show(this, sel, ConfigSvc.Config);
            if (edited == null) return;
            int i = ConfigSvc.Config.DnsProfiles.FindIndex(p => p.Id == sel.Id);
            if (i >= 0) ConfigSvc.Config.DnsProfiles[i] = edited;
            ConfigSvc.Save();
            LogSvc.Ok($"DNS profile updated: {edited.Name}");
            RebuildDnsPanel();
        }

        private void DnsPanelDelete_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedDnsPanelProfile();
            if (sel == null) return;
            if (!ShowThemedYesNo(Lang.T("ConfirmDeleteDnsProfile", sel.Name), Lang.T("BtnDnsRemoveProfile")))
                return;
            var cfg = ConfigSvc.Config;
            cfg.DnsProfiles.RemoveAll(p => p.Id == sel.Id);
            if (cfg.DefaultDnsProfileId  == sel.Id) cfg.DefaultDnsProfileId  = "";
            if (cfg.OpenWifiDnsProfileId == sel.Id) cfg.OpenWifiDnsProfileId = "";
            if (cfg.BypassDnsProfileId   == sel.Id) cfg.BypassDnsProfileId   = "";
            foreach (var r in cfg.Rules) if (r.DnsProfileId == sel.Id) r.DnsProfileId = "";
            ConfigSvc.Save();
            LogSvc.Ok($"DNS profile removed: {sel.Name}");
            RefreshWifiRulesPanel();   // rule DNS labels may have changed
            RebuildDnsPanel();
        }

        private void DnsPanelPresets_Click(object sender, RoutedEventArgs e)
        {
            var (added, removed) = Views.DnsServerPickerWindow.PickAndAdd(this, ConfigSvc.Config);
            ConfigSvc.Save();
            if (added + removed == 0) return;
            LogSvc.Ok($"DNS servers from the list: {added} added, {removed} removed");
            if (removed > 0) RefreshWifiRulesPanel();   // rule DNS labels may have changed
            RebuildDnsPanel();
        }

        private void DnsPanelExport_Click(object sender, RoutedEventArgs e)
        {
            if (ConfigSvc.Config.DnsProfiles.Count == 0) return;
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "DNS profiles (*.json)|*.json",
                FileName = "dns-profiles.json",
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var json = System.Text.Json.JsonSerializer.Serialize(
                    ConfigSvc.Config.DnsProfiles,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                System.IO.File.WriteAllText(dlg.FileName, json);
                LogSvc.Ok($"Exported {ConfigSvc.Config.DnsProfiles.Count} DNS profile(s).");
            }
            catch (Exception ex) { LogSvc.Warn($"DNS export failed: {ex.Message}"); }
        }

        private void DnsPanelImport_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "DNS profiles (*.json)|*.json|All files (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var imported = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<Models.DnsProfile>>(
                    System.IO.File.ReadAllText(dlg.FileName));
                if (imported == null) return;
                var existing = ConfigSvc.Config.DnsProfiles.Select(p => p.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                int added = 0;
                foreach (var p in imported)
                {
                    if (string.IsNullOrWhiteSpace(p.Name) || !existing.Add(p.Name)) continue;  // skip blanks / dup names
                    p.Id = Guid.NewGuid().ToString("N");   // fresh id to avoid collisions
                    ConfigSvc.Config.DnsProfiles.Add(p);
                    added++;
                }
                if (added > 0) { ConfigSvc.Save(); RebuildDnsPanel(); }
                LogSvc.Ok($"Imported {added} DNS profile(s).");
            }
            catch (Exception ex) { LogSvc.Warn($"DNS import failed: {ex.Message}"); }
        }

        private void WifiRuleAdd_Click(object sender, RoutedEventArgs e) => AddRuleFromDialog();

        // ── Create a rule from this network ───────────────────────────────────
        /// <summary>Opens the rule dialog for a NEW rule. With <paramref name="source"/> the dialog starts with the
        /// conditions that identify that network (<see cref="NetworkMatcher.SuggestConditions"/>); afterwards a note
        /// says when an earlier rule also matches that network and so wins (first match wins, top-down).</summary>
        private void AddRuleFromDialog(NetworkIdentity? source = null)
        {
            var prefill = source != null ? NetworkMatcher.SuggestConditions(source, ConfigSvc.Config.SimpleWifiMode) : null;
            var label   = source != null ? NetworkMatcher.HistoryLabel(source) : null;
            var dlg = new Views.RuleDialog(
                WifiSvc.CurrentSsid,
                tunnels: GetTunnelNames(),
                dnsProfiles: DnsProfileChoices(),
                dnsEnabled: ConfigSvc.Config.EnableDns,
                tunnelsEnabled: ConfigSvc.Config.EnableTunnels,
                captureNetwork: CaptureNetworkSnapshot,
                listAdapters:   NetworkMonitor.ListPhysicalAdapters,
                recentNetworks: () => HistorySvc.SsidEntries,
                simpleMode:     ConfigSvc.Config.SimpleWifiMode,
                prefillConditions: prefill,
                prefillNetworkLabel: label,
                scanNearby: NearbyScanFunc(),
                disconnectGroups: ScopeGroupChoices(),
                publicIpEnabled: ConfigSvc.Config.PublicIpEnabled)
                { Owner = this };
            if (dlg.ShowDialog() != true) return;
            var rule = new Models.TunnelRule
            {
                Kind         = dlg.ResultKind,
                Name         = dlg.ResultName,
                Tunnel       = dlg.ResultTunnel,
                StartTime    = dlg.ResultStartTime,
                EndTime      = dlg.ResultEndTime,
                Days         = dlg.ResultDays,
                TrustedWhen  = dlg.ResultTrustedWhen,
                DnsProfileId = dlg.ResultDnsProfileId,
                DisconnectGroup = dlg.ResultDisconnectGroup,
            };
            rule.SetConditions(dlg.ResultConditions);   // network rules: the AND-ed conditions (empty for other kinds)
            ConfigSvc.Config.Rules.Add(rule);
            LogSvc.Ok($"Rule added: {rule.RuleName}");
            OnRulesChanged();

            if (source != null && rule.IsNetworkKind)
            {
                var cfg = ConfigSvc.Config;
                var hits = NetworkMatcher.MatchingRules(cfg.Rules, source, r => NetworkMatcher.IsRuleUsed(cfg, r));
                if (hits.Count > 0 && !ReferenceEquals(hits[0], rule) && hits.Contains(rule))
                    ShowThemedInfo(Lang.T("RuleShadowNote", hits[0].RuleName), Lang.T("RuleShadowTitle"), this);
            }
        }

        /// <summary>Right-click menu on the footer network label and the "▾" next to Add: create a rule from a
        /// connected network, or - when a rule already matches it - edit that rule (or create another anyway).</summary>
        private void ShowNetworkRuleMenu(FrameworkElement target, bool atMouse = false)
        {
            var cfg = ConfigSvc.Config;
            if (ConfigSvc.IsLocked("Rules")) return;   // a managed policy owns the rules
            var nets = _vm.CurrentNetwork.Adapters.OrderByDescending(a => a.IsPrimary).ToList();
            var entries = new List<Views.FetchEntry>();
            var actions = new Dictionary<string, Action>();

            if (nets.Count == 0)
                entries.Add(Views.FetchEntry.Header(Lang.T("RuleNetMenuNone")));

            int n = 0;
            foreach (var net in nets)
            {
                var id = net;
                entries.Add(Views.FetchEntry.Header(NetworkIdentity.KindIcon(id.Kind) + " " + NetworkMatcher.HistoryLabel(id)));
                if (NetworkMatcher.SuggestConditions(id, cfg.SimpleWifiMode).Count == 0)
                {
                    entries.Add(Views.FetchEntry.Section(Lang.T(cfg.SimpleWifiMode && !id.IsWifi ? "RuleNetMenuSimpleWired" : "RuleNetMenuNoDetails")));
                    continue;
                }
                var hits = NetworkMatcher.MatchingRules(cfg.Rules, id, r => NetworkMatcher.IsRuleUsed(cfg, r));
                string createKey = $"new{n}";
                if (hits.Count > 0)
                {
                    var first = hits[0];
                    string editKey = $"edit{n}";
                    entries.Add(Views.FetchEntry.Item(Lang.T("RuleNetMenuEdit", first.RuleName, cfg.Rules.IndexOf(first) + 1), editKey));
                    actions[editKey] = () => EditRuleFromMenu(first);
                    entries.Add(Views.FetchEntry.Item(Lang.T("RuleNetMenuAnother"), createKey));
                }
                else
                    entries.Add(Views.FetchEntry.Item(Lang.T("RuleNetMenuCreate"), createKey));
                actions[createKey] = () => _ = CreateRuleFromNetworkAsync(id);
                n++;
            }
            Views.FetchMenu.Show(target, entries, v => { if (actions.TryGetValue(v, out var a)) a(); }, atMouse);
        }

        /// <summary>Re-reads the network with the gateway MAC resolved (an ARP lookup, off the UI thread), so a wired
        /// network without a DNS suffix can still be identified by its router, then opens the pre-filled dialog.</summary>
        private async System.Threading.Tasks.Task CreateRuleFromNetworkAsync(NetworkIdentity id)
        {
            NetworkIdentity fresh = id;
            try
            {
                var snap = await System.Threading.Tasks.Task.Run(CaptureNetworkSnapshot);
                fresh = snap.Adapters.FirstOrDefault(a => string.Equals(a.AdapterId, id.AdapterId, StringComparison.OrdinalIgnoreCase)) ?? id;
            }
            catch { }
            AddRuleFromDialog(fresh);
        }

        private void EditRuleFromMenu(TunnelRule rule)
        {
            var row = WifiRulesListView?.Items.OfType<WifiRuleRow>().FirstOrDefault(r => ReferenceEquals(r.Rule, rule));
            if (row != null) { WifiRulesListView!.SelectedItem = row; WifiRuleEdit_Click(this, new RoutedEventArgs()); }
            else EditRulePublic(rule);   // Automation panel hidden: the simple editor
        }

        private void WifiFooter_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            e.Handled = true;
            ShowNetworkRuleMenu(WifiFooterLabel, atMouse: true);
        }

        private void WifiRuleAddMenu_Click(object sender, RoutedEventArgs e)
            => ShowNetworkRuleMenu((FrameworkElement)sender);

        private void WifiRuleEdit_Click(object sender, RoutedEventArgs e)
        {
            if (WifiRulesListView.SelectedItem is not WifiRuleRow row) return;
            // Operate on the exact rule instance - matching by SSID breaks for trusted /
            // schedule rules, whose SSID is empty.
            var rule = row.Rule;

            var oldCount = rule.ExecutionCount;
            var dlg = new Views.RuleDialog(
                WifiSvc.CurrentSsid,
                existingName:   rule.Name,
                existingSsid:   rule.Ssid,
                existingTunnel: rule.Tunnel,
                executionCount: rule.ExecutionCount,
                tunnels:        GetTunnelNames(),
                existingKind:   rule.Kind,
                existingStart:  rule.StartTime,
                existingEnd:    rule.EndTime,
                existingDays:   rule.Days,
                existingTrustedWhen: rule.TrustedWhen,
                dnsProfiles:    DnsProfileChoices(),
                existingDnsProfileId: rule.DnsProfileId,
                dnsEnabled:     ConfigSvc.Config.EnableDns,
                tunnelsEnabled: ConfigSvc.Config.EnableTunnels,
                existingConditions: rule.EffectiveConditions.Select(c => c.Clone()).ToList(),
                captureNetwork: CaptureNetworkSnapshot,
                listAdapters:   NetworkMonitor.ListPhysicalAdapters,
                recentNetworks: () => HistorySvc.SsidEntries,
                simpleMode:     ConfigSvc.Config.SimpleWifiMode,
                scanNearby:     NearbyScanFunc(),
                disconnectGroups: ScopeGroupChoices(),
                existingDisconnectGroup: rule.DisconnectGroup,
                publicIpEnabled: ConfigSvc.Config.PublicIpEnabled)
                { Owner = this };
            if (dlg.ShowDialog() != true) return;
            rule.Kind        = dlg.ResultKind;
            rule.Name        = dlg.ResultName;
            rule.SetConditions(dlg.ResultConditions);
            rule.Tunnel      = dlg.ResultTunnel;
            rule.StartTime   = dlg.ResultStartTime;
            rule.EndTime     = dlg.ResultEndTime;
            rule.Days        = dlg.ResultDays;
            rule.TrustedWhen = dlg.ResultTrustedWhen;
            rule.DnsProfileId = dlg.ResultDnsProfileId;
            rule.DisconnectGroup = dlg.ResultDisconnectGroup;
            if (dlg.ResultNewCounterValue >= 0) rule.ExecutionCount = dlg.ResultNewCounterValue;
            LogSvc.Ok($"Rule updated: {rule.RuleName}");
            if (dlg.ResultNewCounterValue >= 0)
                LogSvc.Info($"  Counter: {oldCount} → {dlg.ResultNewCounterValue}");
            OnRulesChanged();
        }

        private void WifiRuleDelete_Click(object sender, RoutedEventArgs e)
        {
            if (WifiRulesListView.SelectedItem is not WifiRuleRow row) return;
            var rule = row.Rule;
            if (!ShowThemedYesNo(Lang.T("DeleteRuleMsg", rule.RuleName), Lang.T("DeleteRuleTitle"))) return;
            ConfigSvc.Config.Rules.Remove(rule);
            LogSvc.Ok($"Rule deleted: {rule.RuleName}");
            OnRulesChanged();
        }

        private void WifiRuleToggle_Click(object sender, RoutedEventArgs e)
        {
            if (WifiRulesListView.SelectedItem is not WifiRuleRow row) return;
            var rule = row.Rule;
            rule.Enabled = !rule.Enabled;          // grey-out + icon update via bindings
            LogSvc.Ok(rule.Enabled
                ? $"Rule enabled: {rule.RuleName}"
                : $"Rule disabled: {rule.RuleName}");
            ConfigSvc.Save();
            _vm.RebuildTunnelList();
            // Refresh the button label for the still-selected row.
            if (WifiRuleToggleBtn != null)
                WifiRuleToggleBtn.Content = Lang.T(rule.Enabled ? "BtnDisableRule" : "BtnEnableRule");
        }

        /// <summary>Live snapshot of the connected Wi-Fi / wired networks (SSID from the WLAN service).
        /// May block ~1.5 s per adapter on the gateway ARP lookup - call off the UI thread.</summary>
        internal NetworkSnapshot CaptureNetworkSnapshot() => _vm.CaptureNetwork(forceMac: true);

        /// <summary>Automation per group (#85): the group names the rule dialog offers as a disconnect scope, or null while the
        /// setting is off (then the dialog shows no scope).</summary>
        private IReadOnlyList<string>? ScopeGroupChoices() =>
            ConfigSvc.Config.GroupAutomation
                ? ConfigSvc.Config.TunnelGroups.Select(g => g.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList()
                : null;

        /// <summary>The rule dialog's nearby-Wi-Fi scan (#86): null while the setting is off, so the condition is not offered.</summary>
        private Func<IReadOnlyList<string>?>? NearbyScanFunc() =>
            ConfigSvc.Config.NearbyWifiEnabled ? _vm.ScanAllNearby : null;

        /// <summary>Advanced test: describe (or fetch) a network and see which rule the automation would pick,
        /// with the reasoning. Read-only and independent of the selected row, so it is always available.</summary>
        private void WifiRuleTestAdv_Click(object sender, RoutedEventArgs e)
            => new Views.RuleSimulatorWindow(this).Show();

        /// <summary>Tests whether the selected rule's requirements are met right now and writes the
        /// result to the activity log. Read-only: nothing is connected, changed or counted.</summary>
        private async void WifiRuleTest_Click(object sender, RoutedEventArgs e)
        {
            if (WifiRulesListView.SelectedItem is not WifiRuleRow row) return;
            var rule = row.Rule;

            NetworkSnapshot net;
            try { net = await System.Threading.Tasks.Task.Run(CaptureNetworkSnapshot); }
            catch (Exception ex)
            {
                LogSvc.Warn($"Rule test failed for {rule.RuleName}: {ex.Message}");
                return;
            }

            var r = RuleTester.Test(rule, ConfigSvc.Config, net, DateTime.Now);
            // The default (Normal) log level hides Info, so every line here is Ok or Warn: the header and the
            // result must always be visible, including when the requirement is not met.
            // The activity log lists the NEWEST entry on top, so the lines are written bottom-up (notes,
            // then the result, then the header last) to read top-down as: Test, result, notes.
            foreach (var note in Enumerable.Reverse(r.Notes))
                LogSvc.Write(LogLevel.Warn, "Note: " + note, isContinuation: true);
            LogSvc.Write(r.Met ? LogLevel.Ok : LogLevel.Warn,
                (r.Met ? "Requirement met: " : "Requirement not met: ") + r.Summary, isContinuation: true);
            LogSvc.Ok($"Test: {rule.RuleName}");

            // the log may be hidden: show the result in a window as well
            new Views.RuleTestResultWindow(this, rule.RuleName, r).ShowDialog();
        }

        // ── Defaults popup ────────────────────────────────────────────────────
        private void DefaultsBtn_Click(object sender, RoutedEventArgs e)
        {
            var surface   = (Brush)FindResource("Surface");
            var cardBg    = (Brush)FindResource("CardBg");
            var textPri   = (Brush)FindResource("TextPrimary");
            var textMuted = (Brush)FindResource("TextMuted");
            var accent    = (Brush)FindResource("Accent");
            var success   = (Brush)FindResource("Success");
            var border    = (Brush)FindResource("BorderColor");
            var fontFam   = (System.Windows.Media.FontFamily)FindResource("Theme.FontFamily");
            var corner    = (CornerRadius)FindResource("Theme.CornerRadius");

            var tunnelNames = _vm.TunnelList.Select(t => t.Name).ToList();
            string clearItem = Lang.T("BehaviourClear");        // 🔓 row: "disable this feature"
            string noneItem  = Lang.T("DefaultActionNone");     // ⚡ row: "Do nothing" (matches Settings)

            // ── Build popup window ────────────────────────────────────────────
            var popup = new Window
            {
                WindowStyle        = WindowStyle.None,
                AllowsTransparency = true,
                Background         = System.Windows.Media.Brushes.Transparent,
                ResizeMode         = ResizeMode.NoResize,
                ShowInTaskbar      = false,
                SizeToContent      = SizeToContent.WidthAndHeight,
                Width              = 360,
                Owner              = this,
            };

            var root = new System.Windows.Controls.Border
            {
                Background      = surface,
                BorderBrush     = border,
                BorderThickness = new Thickness(1),
                CornerRadius    = corner,
                Padding         = new Thickness(0),
                Effect          = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Colors.Black, Opacity = 0.45,
                    BlurRadius = 14, ShadowDepth = 3, Direction = 270,
                },
            };

            var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(0) };

            // Header
            var hdr = new System.Windows.Controls.Border
            {
                Background    = cardBg,
                CornerRadius  = new CornerRadius(corner.TopLeft, corner.TopRight, 0, 0),
                Padding       = new Thickness(14, 10, 14, 10),
                BorderBrush   = border,
                BorderThickness = new Thickness(0,0,0,1),
            };
            var hdrTb = new System.Windows.Controls.TextBlock
            {
                Text = Lang.T("BtnDefaults"), FontFamily = fontFam,
                FontWeight = FontWeights.SemiBold,
                Foreground = accent,
            };
            hdrTb.SetResourceReference(FontSizeProperty, "Theme.FontSize");
            hdr.Child = hdrTb;
            panel.Children.Add(hdr);

            // Helper to make a picker row
            System.Windows.Controls.ComboBox MakeRow(string emoji, string label,
                string currentValue, string? emptyItem, string? extraItem = null)
            {
                var row = new System.Windows.Controls.Border
                    { Padding = new Thickness(14, 10, 14, 6) };
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var lbl = new System.Windows.Controls.TextBlock
                {
                    Text = $"{emoji}  {label}", FontFamily = fontFam,
                    Foreground = textPri, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0,0,12,0),
                };
                lbl.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
                Grid.SetColumn(lbl, 0);

                var cb = new System.Windows.Controls.ComboBox
                {
                    FontFamily = fontFam, VerticalAlignment = VerticalAlignment.Center,
                };
                cb.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
                if (emptyItem != null) cb.Items.Add(emptyItem);
                if (extraItem != null) cb.Items.Add(extraItem);
                foreach (var t in tunnelNames) cb.Items.Add(t);
                cb.SelectedItem =
                    (extraItem != null && currentValue == extraItem) ? extraItem
                    : tunnelNames.Contains(currentValue) ? currentValue
                    : emptyItem;
                Grid.SetColumn(cb, 1);

                g.Children.Add(lbl);
                g.Children.Add(cb);
                row.Child = g;
                panel.Children.Add(row);
                return cb;
            }

            // The default picker can represent all three DefaultAction states - a tunnel
            // (activate), "- clear -" (none), or this sentinel (disconnect all) - so opening
            // the popup on a "disconnect" default and saving no longer silently downgrades it.
            string disconnectItem = "🚫 " + Lang.T("DefaultActionDisconnect");
            string curDefault = ConfigSvc.Config.DefaultAction switch
            {
                "activate"   => ConfigSvc.Config.DefaultTunnel,
                "disconnect" => disconnectItem,
                _            => "",
            };
            string curOpen    = ConfigSvc.Config.OpenWifiTunnel;
            string curStart   = ConfigSvc.Config.ConnectOnStartTunnel;

            var defaultPicker = MakeRow("⚡", Lang.T("BehaviourDefaultAction"),   curDefault, noneItem, disconnectItem);
            var openPicker    = MakeRow("🔓", Lang.T("BehaviourOpenProtection"), curOpen,    clearItem);
            var startPicker   = MakeRow("🚀", Lang.T("BehaviourConnectOnStart"), curStart,   clearItem);

            // Separator
            panel.Children.Add(new System.Windows.Controls.Border
                { Height = 1, Background = border });

            // Buttons row
            var btnRow = new System.Windows.Controls.Border
                { Padding = new Thickness(14, 8, 14, 10) };
            var btnGrid = new Grid();
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var btnCancel = new System.Windows.Controls.Button
            {
                Content = Lang.T("BtnCancel"), FontFamily = fontFam,
                Style = (Style)Application.Current.Resources["FlatBtn"],
                Padding = new Thickness(14,5,14,5), Margin = new Thickness(0,0,8,0),
            };
            btnCancel.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
            var btnSave = new System.Windows.Controls.Button
            {
                Content = Lang.T("BtnSave"), FontFamily = fontFam,
                Style = (Style)Application.Current.Resources["PrimaryBtn"],
                Padding = new Thickness(14,5,14,5),
            };
            btnSave.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
            Grid.SetColumn(btnCancel, 1);
            Grid.SetColumn(btnSave,   2);
            btnGrid.Children.Add(btnCancel);
            btnGrid.Children.Add(btnSave);
            btnRow.Child = btnGrid;
            panel.Children.Add(btnRow);

            root.Child = panel;
            popup.Content = root;

            btnCancel.Click += (_, _) => popup.Close();
            btnSave.Click   += (_, _) =>
            {
                var defSel   = defaultPicker.SelectedItem as string ?? "";
                var openSel  = openPicker.SelectedItem   as string ?? "";
                var startSel = startPicker.SelectedItem  as string ?? "";

                if (defSel == disconnectItem)
                {
                    ConfigSvc.Config.DefaultAction = "disconnect";
                    ConfigSvc.Config.DefaultTunnel = "";
                }
                else if (defSel == noneItem || string.IsNullOrEmpty(defSel))
                {
                    ConfigSvc.Config.DefaultAction = "none";
                    ConfigSvc.Config.DefaultTunnel = "";
                }
                else
                {
                    ConfigSvc.Config.DefaultAction = "activate";
                    ConfigSvc.Config.DefaultTunnel = defSel;
                }

                ConfigSvc.Config.OpenWifiTunnel      = openSel  == clearItem ? "" : openSel;
                ConfigSvc.Config.ConnectOnStartTunnel = startSel == clearItem ? "" : startSel;

                ConfigSvc.Save();
                NotifyAllBadges();
                UpdateStatusBarCentre();
                RefreshWifiRulesPanel();
                _vm.RebuildTunnelList();
                ApplyGroupFilter();
                popup.Close();
            };

            // Position centred on main window
            popup.Loaded += (_, _) =>
            {
                var winPos  = PointToScreen(new Point(0, 0));
                var source  = PresentationSource.FromVisual(this);
                double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
                popup.Left  = winPos.X / dpiX + (ActualWidth  - popup.ActualWidth)  / 2;
                popup.Top   = winPos.Y / dpiY + (ActualHeight - popup.ActualHeight) / 2;
            };
            popup.Deactivated += (_, _) =>
            {
                try { if (popup.IsLoaded) popup.Close(); } catch { }
            };

            popup.Show();
        }
        private void ApplyDefaultTunnelChange()
        {
            ConfigSvc.Save();
            UpdateStatusBarCentre();
            RefreshWifiRulesPanel();
            _vm.RebuildTunnelList();
            NotifyAllBadges();
            ApplyGroupFilter();
        }

        private void NotifyAllBadges()
        {
            foreach (var t in _vm.TunnelList) t.NotifyBadgesChanged();
        }

        private DateTime _footerDnsAt = DateTime.MinValue;
        private List<string> _footerDns = new();

        /// <summary>The DNS servers in use right now: the active tunnel's own (full-tunnel DNS), else the
        /// primary network adapter's (which already carries any DNS-automation override). Cached for 3 s
        /// because the footer refreshes every second.</summary>
        private List<string> FooterDnsServers()
        {
            if ((DateTime.UtcNow - _footerDnsAt).TotalSeconds < 3) return _footerDns;
            _footerDnsAt = DateTime.UtcNow;
            var result = new List<string>();
            try
            {
                var nics = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();
                static List<string> Servers(System.Net.NetworkInformation.NetworkInterface? ni) =>
                    ni == null ? new() : ni.GetIPProperties().DnsAddresses
                        .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork || !a.IsIPv6LinkLocal && !a.IsIPv6SiteLocal)
                        .Select(a => a.ToString()).Distinct().ToList();

                foreach (var t in _vm.TunnelList.Where(t => t.IsActive))
                {
                    var s = Servers(nics.FirstOrDefault(n => n.Name.Equals(Models.TunnelName.Wire(t.Name), StringComparison.OrdinalIgnoreCase)));
                    if (s.Count > 0) { result = s; break; }
                }
                if (result.Count == 0)
                {
                    var id = _vm.CurrentNetwork.Primary?.AdapterId;
                    if (!string.IsNullOrEmpty(id))
                        result = Servers(nics.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase)));
                }
            }
            catch { }
            _footerDns = result;
            return result;
        }

        public void UpdateStatusBarCentre()
        {
            var def  = ConfigSvc.Config.DefaultTunnel;
            var open = ConfigSvc.Config.OpenWifiTunnel;
            bool showDef  = !string.IsNullOrEmpty(def)  && ConfigSvc.Config.DefaultAction == "activate";
            bool showOpen = !string.IsNullOrEmpty(open);

            // WiFi footer indicator - hidden when no network is connected
            var footerNet = FooterNetwork();
            bool showWifi = footerNet != null;
            WifiFooterLabel.Text       = showWifi ? $"{NetworkIdentity.KindIcon(footerNet!.Value.kind)} {footerNet.Value.label}" : "";
            WifiFooterLabel.Visibility = showWifi ? Visibility.Visible : Visibility.Collapsed;
            // Timed DNS override countdown (click = stop now)
            bool showTemp = _vm.DnsTempActive;
            if (showTemp)
            {
                var tp = ConfigSvc.Config.DnsProfiles.FirstOrDefault(p => p.Id == _vm.DnsTempProfileId);
                DnsTempFooterLabel.Text    = $"⏳ {tp?.Name ?? "DNS"} · {_vm.DnsTempRemainingText}";
                DnsTempFooterLabel.ToolTip = Lang.T("DnsTempFooterTip");
            }
            DnsTempFooterLabel.Visibility = showTemp ? Visibility.Visible : Visibility.Collapsed;

            // DNS servers in use right now
            var dnsServers = FooterDnsServers();
            bool showDns = dnsServers.Count > 0;
            DnsFooterLabel.Text       = showDns ? "🌐 " + string.Join(", ", dnsServers.Take(2)) + (dnsServers.Count > 2 ? " …" : "") : "";
            DnsFooterLabel.ToolTip    = showDns ? Lang.T("FooterDnsTip", string.Join("\n", dnsServers)) : null;
            DnsFooterLabel.Visibility = showDns ? Visibility.Visible : Visibility.Collapsed;
            // DNS bypass profile (marked in the DNS list / Settings > DNS); click = quick bypass
            var bypassProfile = ConfigSvc.Config.EnableDns
                ? ConfigSvc.Config.DnsProfiles.FirstOrDefault(p => p.Id == ConfigSvc.Config.BypassDnsProfileId) : null;
            bool showBypass = bypassProfile != null;
            DnsBypassFooterLabel.Text       = showBypass ? "⏱ " + Lang.T("DnsBypassFooter", bypassProfile!.Name) : "";
            DnsBypassFooterLabel.ToolTip    = showBypass
                ? Lang.T(ConfigSvc.Config.DnsTempOverrideEnabled ? "DnsBypassFooterTip" : "DnsBypassFooterTipOff")
                  + (ConfigSvc.Config.DnsTempOverrideEnabled && !_bypassShortcut.IsEmpty ? "\n" + Lang.T("DnsBypassShortcutHint", _bypassShortcut.ToString()) : "")
                : null;
            DnsBypassFooterLabel.Visibility = showBypass ? Visibility.Visible : Visibility.Collapsed;
            DnsBypassFooterSep.Visibility   = showBypass && (showDef || showOpen) ? Visibility.Visible : Visibility.Collapsed;
            DnsFooterSep.Visibility   = showDns && (showBypass || showDef || showOpen) ? Visibility.Visible : Visibility.Collapsed;
            DnsTempFooterSep.Visibility = showTemp && (showDns || showBypass || showDef || showOpen) ? Visibility.Visible : Visibility.Collapsed;
            // Separator between WiFi and the other items - only when something follows
            WifiFooterSep.Visibility   = showWifi && (showTemp || showDns || showBypass || showDef || showOpen)
                ? Visibility.Visible : Visibility.Collapsed;

            DefaultTunnelLabel.Text        = showDef  ? $"⚡ {def}"  : "";
            OpenProtectionLabel.Text       = showOpen ? $"🔓 {open}" : "";
            DefaultTunnelLabel.Visibility  = showDef  ? Visibility.Visible : Visibility.Collapsed;
            OpenProtectionLabel.Visibility = showOpen ? Visibility.Visible : Visibility.Collapsed;
            StatusCentreSep.Visibility     = showDef && showOpen
                ? Visibility.Visible : Visibility.Collapsed;

            DefaultTunnelLabel.ToolTip  = showDef
                ? Lang.T("StatusDefaultTip", def)
                : null;
            OpenProtectionLabel.ToolTip = showOpen
                ? Lang.T("StatusOpenTip", open)
                : null;
        }

        private void RuleCount_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is System.Windows.Controls.TextBlock tb &&
                tb.DataContext is TunnelEntryViewModel vm &&
                vm.RuleCount > 0)
            {
                e.Handled = true;
                HighlightRulesForTunnel(vm.Name);
            }
        }

        // ── WiFi Rules panel ──────────────────────────────────────────────────
        private string? _activeRuleFilter; // tunnel name currently highlighted

        public void HighlightRulesForTunnel(string tunnelName)
        {
            // Toggle: clicking the same tunnel again clears the filter
            _activeRuleFilter = _activeRuleFilter == tunnelName ? null : tunnelName;
            RefreshWifiRulesPanel();
        }

        public void RefreshWifiRulesPanel()
        {
            QueueWindowSizeSync(false);   // entry count changed - re-fit the list rows (ApplyRowCaps)
            bool manualMode = ConfigSvc.Config.ManualMode;
            bool showPanel  = ConfigSvc.Config.ShowWifiRulesOnMainWindow && !manualMode;

            // Content visibility only - the grid-row heights + activity-log placement are owned by
            // ApplyContentGeometry so the log never collapses just because the WiFi rules are hidden.
            if (WifiRulesPanel       != null) WifiRulesPanel.Visibility       = showPanel ? Visibility.Visible : Visibility.Collapsed;
            if (WifiRulesHeader      != null) WifiRulesHeader.Visibility      = showPanel ? Visibility.Visible : Visibility.Collapsed;
            if (WifiRuleButtonsPanel != null) WifiRuleButtonsPanel.Visibility = showPanel ? Visibility.Visible : Visibility.Collapsed;

            if (showPanel)
            {
                var rules = ConfigSvc.Config.Rules;
                if (WifiRuleCountLabel != null)
                    WifiRuleCountLabel.Text = rules.Count.ToString();
                var rows = rules.Select(r => new WifiRuleRow(r, _activeRuleFilter, this));
                WifiRulesListView.ItemsSource = SortRules(rows).ToList();
            }
            else
            {
                _activeRuleFilter = null;
            }

            ApplyContentGeometry();   // finalise row heights + log placement from the current state
        }

        private IEnumerable<WifiRuleRow> SortRules(IEnumerable<WifiRuleRow> src)
            => _ruleSortCol switch
            {
                "Name"   => _ruleSortAsc ? src.OrderBy(r => r.RuleName)      : src.OrderByDescending(r => r.RuleName),
                "Ssid"   => _ruleSortAsc ? src.OrderBy(r => r.Ssid)          : src.OrderByDescending(r => r.Ssid),
                "Action" => _ruleSortAsc ? src.OrderBy(r => r.ActionLabel)   : src.OrderByDescending(r => r.ActionLabel),
                "Count"  => _ruleSortAsc ? src.OrderBy(r => r.ExecutionCount): src.OrderByDescending(r => r.ExecutionCount),
                "Tunnel" => _ruleSortAsc ? src.OrderBy(r => r.TunnelName)    : src.OrderByDescending(r => r.TunnelName),
                "Dns"    => _ruleSortAsc ? src.OrderBy(r => r.DnsProfileName): src.OrderByDescending(r => r.DnsProfileName),
                _        => src,
            };

        // ── WiFi rule sort click handlers ─────────────────────────────────────
        private void RuleSort_Name  (object s, RoutedEventArgs e) => RuleSort("Name");
        private void RuleSort_Ssid  (object s, RoutedEventArgs e) => RuleSort("Ssid");
        private void RuleSort_Action(object s, RoutedEventArgs e) => RuleSort("Action");
        private void RuleSort_Count (object s, RoutedEventArgs e) => RuleSort("Count");
        private void RuleSort_Tunnel(object s, RoutedEventArgs e) => RuleSort("Tunnel");
        private void RuleSort_Dns   (object s, RoutedEventArgs e) => RuleSort("Dns");

        private void RuleSort(string col)
        {
            if (_ruleSortCol == col) _ruleSortAsc = !_ruleSortAsc;
            else { _ruleSortCol = col; _ruleSortAsc = true; }
            RefreshWifiRulesPanel();
            UpdateRuleSortArrows();
        }

        private void UpdateRuleSortArrows()
        {
            string asc = "▲", desc = "▼";
            RuleArrowName.Text   = _ruleSortCol == "Name"   ? (_ruleSortAsc ? asc : desc) : "";
            RuleArrowSsid.Text   = _ruleSortCol == "Ssid"   ? (_ruleSortAsc ? asc : desc) : "";
            RuleArrowAction.Text = _ruleSortCol == "Action" ? (_ruleSortAsc ? asc : desc) : "";
            RuleArrowCount.Text  = _ruleSortCol == "Count"  ? (_ruleSortAsc ? asc : desc) : "";
            RuleArrowTunnel.Text = _ruleSortCol == "Tunnel" ? (_ruleSortAsc ? asc : desc) : "";
            if (RuleArrowDns != null) RuleArrowDns.Text = _ruleSortCol == "Dns" ? (_ruleSortAsc ? asc : desc) : "";
        }

        private sealed class WifiRuleRow
        {
            /// <summary>The underlying rule - edit/delete/toggle act on this exact instance.</summary>
            public Models.TunnelRule Rule { get; }
            public string RuleName      { get; }
            public string Ssid          { get; }
            public string ActionLabel   { get; }
            public string TunnelName    { get; }
            public string DnsProfileName { get; private set; } = "";
            public bool   IsHighlighted { get; }

            /// <summary>Position of the rule in the rules table (1-based), i.e. the evaluation order when several
            /// rules match: the lowest number wins. It follows drag and drop, not the display sorting.</summary>
            public int    OrderNumber { get; }

            /// <summary>Simple Wi-Fi mode: a network rule with more than a plain SSID condition stays in the list
            /// but is not used, so it is dimmed and marked.</summary>
            public bool   NotUsed { get; }
            /// <summary>Extra dimming for an unused rule; it multiplies with the rule's own enabled/disabled opacity.</summary>
            public double NotUsedOpacity => NotUsed ? 0.55 : 1.0;

            // Separate columns: Tunnel (🔒) and DNS profile (🌐). Each hides when its value is empty.
            public Visibility TunnelVisibility =>
                string.IsNullOrEmpty(TunnelName) ? Visibility.Collapsed : Visibility.Visible;
            public Visibility DnsVisibility =>
                string.IsNullOrEmpty(DnsProfileName) ? Visibility.Collapsed : Visibility.Visible;
            public int    ExecutionCount { get; }
            public string ExecutionCountText => ExecutionCount > 0 ? ExecutionCount.ToString() : "0";

            // Accent only when this row is highlighted (tunnel filter active); grey otherwise
            public System.Windows.Media.Brush ActionColor =>
                IsHighlighted
                    ? (System.Windows.Media.Brush)(System.Windows.Application.Current
                        .Resources["Accent"] ?? System.Windows.Media.Brushes.CornflowerBlue)
                    : (System.Windows.Media.Brush)(System.Windows.Application.Current
                        .Resources["TextMuted"] ?? System.Windows.Media.Brushes.Gray);

            public System.Windows.Media.Brush ExecutionCountColor =>
                ExecutionCount > 0 && IsHighlighted
                    ? (System.Windows.Media.Brush)(System.Windows.Application.Current
                        .Resources["Accent"] ?? System.Windows.Media.Brushes.CornflowerBlue)
                    : (System.Windows.Media.Brush)(System.Windows.Application.Current
                        .Resources["TextMuted"] ?? System.Windows.Media.Brushes.Gray);

            public System.Windows.FontWeight TunnelFontWeight =>
                IsHighlighted ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;

            public System.Windows.Media.Brush RowBg =>
                IsHighlighted
                    ? new System.Windows.Media.SolidColorBrush(
                          System.Windows.Media.Color.FromArgb(30, 96, 165, 250))
                    : System.Windows.Media.Brushes.Transparent;

            public System.Windows.Media.Brush BorderBrush =>
                IsHighlighted
                    ? (System.Windows.Media.Brush)(System.Windows.Application.Current
                        .Resources["Accent"] ?? System.Windows.Media.Brushes.CornflowerBlue)
                    : System.Windows.Media.Brushes.Transparent;

            public System.Windows.Thickness BorderThick =>
                new(IsHighlighted ? 2 : 0, 0, 0, 0);

            public System.Windows.Media.Brush TunnelFg =>
                IsHighlighted
                    ? (System.Windows.Media.Brush)(System.Windows.Application.Current
                        .Resources["Accent"] ?? System.Windows.Media.Brushes.CornflowerBlue)
                    : (System.Windows.Media.Brush)(System.Windows.Application.Current
                        .Resources["TextMuted"] ?? System.Windows.Media.Brushes.Gray);

            private readonly MainWindow _main;

            public WifiRuleRow(Models.TunnelRule r, string? filter, MainWindow main)
            {
                _main          = main;
                Rule           = r;
                OrderNumber    = main.ConfigSvc.Config.Rules.IndexOf(r) + 1;
                // Kind-aware display comes straight from the rule (handles wifi / schedule / trusted).
                RuleName       = r.RuleName;
                NotUsed        = !NetworkMatcher.IsRuleUsed(main.ConfigSvc.Config, r);
                var cfgR       = main.ConfigSvc.Config;
                Ssid           = r.SsidDisplay + (NotUsed ? "   ⊘ " + Lang.T(NetworkMatcher.NearbyUnsafe(r) ? "RuleNotUsedNearbyUnsafe"
                                                                          : NetworkMatcher.PublicIpUnsafe(r) ? "RuleNotUsedPublicIpUnsafe"
                                                                          : !cfgR.NearbyWifiEnabled && NetworkMatcher.UsesNearby(r)
                                                                            ? "RuleNotUsedNearby"
                                                                          : !cfgR.PublicIpEnabled && NetworkMatcher.UsesPublicIp(r)
                                                                            ? "RuleNotUsedPublicIp" : "RuleNotUsedSimple") : "");
                TunnelName     = string.IsNullOrEmpty(r.Tunnel) ? "" : r.Tunnel;
                // Tunnel action: a tunnel connects; an empty tunnel disconnects, except for a DNS-only
                // rule (empty tunnel + a DNS profile), which has no tunnel action (issue #76) and only
                // shows its profile in the DNS column.
                ActionLabel    = !string.IsNullOrEmpty(r.Tunnel)      ? Lang.T("RuleActionConnect")
                               : DnsPolicy.IsDnsOnly(r)              ? "-"
                               :                                       Lang.T("RuleActionDisconnect")
                                   // Automation per group (#85): which group the disconnect stops.
                                   + (cfgR.GroupAutomation && r.DisconnectGroup != null
                                        ? " (" + (GroupScope.GroupKey(cfgR, r.DisconnectGroup) is { Length: > 0 } gk ? gk : Lang.T("RuleScopeNoGroup")) + ")"
                                        : "");
                IsHighlighted  = filter != null && r.Tunnel == filter;
                ExecutionCount = r.ExecutionCount;
                // Resolve the DNS profile name (if the rule sets one) for the combined column.
                if (!string.IsNullOrEmpty(r.DnsProfileId))
                    DnsProfileName = main.ConfigSvc.Config.DnsProfiles
                        .FirstOrDefault(p => p.Id == r.DnsProfileId)?.Name ?? "";
            }
        }

        // ── App run mode ──────────────────────────────────────────────────────
        public enum AppRunModeKind { Standalone, ManagedPortable, Managed }

        public AppRunModeKind AppRunMode
        {
            get
            {
                var installed = GetInstalledPath();
                if (installed == null) return AppRunModeKind.Standalone;

                var exePath = Environment.ProcessPath;
                var current = string.IsNullOrEmpty(exePath)
                    ? AppContext.BaseDirectory.TrimEnd('\\', '/')
                    : System.IO.Path.GetDirectoryName(exePath) ?? "";

                return string.Equals(
                    System.IO.Path.GetFullPath(current),
                    System.IO.Path.GetFullPath(installed),
                    StringComparison.OrdinalIgnoreCase)
                    ? AppRunModeKind.Managed
                    : AppRunModeKind.ManagedPortable;
            }
        }

        /// <summary>
        /// Warns (once at startup) when MasselGUARD is <b>reliably</b> detected to be running from a
        /// cloud-synced folder (OneDrive). Tunnels are hosted by a service running as LocalSystem,
        /// which cannot access per-user cloud paths - so a tunnel start fails with "Element not found".
        /// Only shown when the location is positively confirmed cloud-synced AND at least one tunnel
        /// is configured; when the folder status can't be detected, nothing is logged or shown.
        /// </summary>
        /// <summary>Startup helper: connect the "connect on start" tunnel
        /// (<see cref="Models.AppConfig.ConnectOnStartTunnel"/>) if one is set and not already up.
        /// Invoked from App.OnStartup; pairs with <see cref="Models.AppConfig.StartMinimized"/> for a
        /// connect-and-hide launch.</summary>
        public async void ConnectStartupTunnels()
        {
            try
            {
                var name = ConfigSvc.Config.ConnectOnStartTunnel;
                if (string.IsNullOrWhiteSpace(name)) return;
                var entry = _vm.TunnelList.FirstOrDefault(t =>
                    t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (entry == null) { LogSvc.Warn($"Startup auto-connect: tunnel '{name}' not found."); return; }
                if (entry.IsActive) return;
                LogSvc.Info($"Startup: connecting '{name}'…");
                entry.PendingConnectSource = "Startup";
                await entry.ConnectAsync();
            }
            catch (Exception ex) { LogSvc.Warn($"Startup auto-connect failed: {ex.Message}"); }
        }

        private void WarnIfCloudSyncedLocation()
        {
            try
            {
                string dir = AppContext.BaseDirectory ?? "";
                if (dir.Length == 0 || !IsCloudSyncedPath(dir)) return;

                // Log-only advisory - no startup pop-up. The concrete "this is why the tunnel
                // failed" message is surfaced by TunnelService at the moment a local tunnel
                // actually fails to connect (so the cause lands next to the failure, not as a nag).
                LogSvc.Warn(Lang.T("CloudSyncLog", dir));
            }
            catch { /* never let a startup advisory crash the app */ }
        }

        /// <summary>Open the read-only System diagnostics window (Settings → Diagnostics and tray).</summary>
        public void OpenSystemDiagnostics(Window? owner = null)
        {
            try
            {
                var w = new Views.SystemDiagnosticsWindow(this);
                if (owner != null) w.Owner = owner;
                w.Show();
                w.Activate();
            }
            catch (Exception ex) { LogSvc.Warn($"System diagnostics failed to open: {ex.Message}"); }
        }

        /// <summary>
        /// True only when <paramref name="dir"/> can be <b>reliably</b> confirmed as a cloud-synced
        /// location that a LocalSystem service can't read: it sits under an actual OneDrive root
        /// (from the OneDrive* environment variables), or the folder (or an ancestor) carries a cloud
        /// placeholder / reparse-point attribute. The weak "path text contains OneDrive" heuristic was
        /// removed - when the status can't be positively detected, we return false and stay quiet
        /// rather than nagging on every start.
        /// </summary>
        private static bool IsCloudSyncedPath(string dir)
        {
            // Reliable signal 1: under a real OneDrive root (the env var points at the sync root).
            foreach (var v in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            {
                var root = Environment.GetEnvironmentVariable(v);
                if (!string.IsNullOrEmpty(root) &&
                    dir.StartsWith(root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            // Reliable signal 2: a cloud placeholder / offline / reparse attribute up the tree.
            const System.IO.FileAttributes RecallOnOpen       = (System.IO.FileAttributes)0x00040000;
            const System.IO.FileAttributes RecallOnDataAccess = (System.IO.FileAttributes)0x00400000;
            try
            {
                var di = new System.IO.DirectoryInfo(dir);
                while (di != null)
                {
                    var a = di.Attributes;
                    if ((a & System.IO.FileAttributes.ReparsePoint) != 0
                        || (a & System.IO.FileAttributes.Offline) != 0
                        || (a & RecallOnOpen) != 0
                        || (a & RecallOnDataAccess) != 0)
                        return true;
                    di = di.Parent;
                }
            }
            catch { /* can't read attributes → can't detect → stay quiet */ }
            return false;
        }

        /// <summary>
        /// Shows a themed Yes/No dialog matching the app's current theme.
        /// Returns true if Yes was clicked.
        /// </summary>
        public bool ShowThemedYesNo(string message, string title)
        {
            bool result = false;
            var win = new Window
            {
                WindowStyle           = WindowStyle.None,
                AllowsTransparency    = true,
                Background            = System.Windows.Media.Brushes.Transparent,
                Width                 = 400,
                SizeToContent         = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner                 = this,
                ResizeMode            = ResizeMode.NoResize,
            };

            var border = new System.Windows.Controls.Border
            {
                Background      = (System.Windows.Media.Brush)Application.Current.Resources["WindowBg"],
                BorderBrush     = (System.Windows.Media.Brush)Application.Current.Resources["Accent"],
                BorderThickness = new Thickness(1),
                CornerRadius    = new System.Windows.CornerRadius(6),
                Padding         = new Thickness(20),
            };

            var panel = new System.Windows.Controls.StackPanel();

            var yesNoTitleTb = new System.Windows.Controls.TextBlock
            {
                Text       = title,
                FontWeight = FontWeights.Bold,
                Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextPrimary"],
                Margin     = new Thickness(0, 0, 0, 10),
            };
            yesNoTitleTb.SetResourceReference(FontSizeProperty, "Theme.FontSize");
            panel.Children.Add(yesNoTitleTb);
            var yesNoMsgTb = new System.Windows.Controls.TextBlock
            {
                Text         = message,
                Foreground   = (System.Windows.Media.Brush)Application.Current.Resources["TextMuted"],
                TextWrapping = TextWrapping.Wrap,
                Margin       = new Thickness(0, 0, 0, 16),
            };
            yesNoMsgTb.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
            panel.Children.Add(yesNoMsgTb);

            var btns = new System.Windows.Controls.StackPanel
            {
                Orientation         = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            var btnNo  = new System.Windows.Controls.Button { Content = Lang.T("BtnNo"),  Style = (Style)Application.Current.Resources["FlatBtn"],    Padding = new Thickness(14,6,14,6), Margin = new Thickness(0,0,8,0) };
            var btnYes = new System.Windows.Controls.Button { Content = Lang.T("BtnYes"), Style = (Style)Application.Current.Resources["SuccessBtn"], Padding = new Thickness(14,6,14,6) };
            btnNo.Click  += (_, _) => { result = false; win.Close(); };
            btnYes.Click += (_, _) => { result = true;  win.Close(); };
            btns.Children.Add(btnNo);
            btns.Children.Add(btnYes);
            panel.Children.Add(btns);
            border.Child = panel;
            win.Content  = border;
            win.ShowDialog();
            return result;
        }

        /// <summary>Single-button (OK) themed info dialog - same style as ShowThemedYesNo.</summary>
        public void ShowThemedInfo(string message, string title, Window? owner = null)
        {
            var win = new Window
            {
                WindowStyle           = WindowStyle.None,
                AllowsTransparency    = true,
                Background            = System.Windows.Media.Brushes.Transparent,
                Width                 = 400,
                SizeToContent         = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner                 = owner ?? this,
                ResizeMode            = ResizeMode.NoResize,
            };

            var border = new System.Windows.Controls.Border
            {
                Background      = (System.Windows.Media.Brush)Application.Current.Resources["WindowBg"],
                BorderBrush     = (System.Windows.Media.Brush)Application.Current.Resources["Accent"],
                BorderThickness = new Thickness(1),
                CornerRadius    = new System.Windows.CornerRadius(6),
                Padding         = new Thickness(20),
            };

            var panel = new System.Windows.Controls.StackPanel();

            var infoTitleTb = new System.Windows.Controls.TextBlock
            {
                Text       = title,
                FontWeight = FontWeights.Bold,
                Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextPrimary"],
                Margin     = new Thickness(0, 0, 0, 10),
            };
            infoTitleTb.SetResourceReference(FontSizeProperty, "Theme.FontSize");
            panel.Children.Add(infoTitleTb);
            var infoMsgTb = new System.Windows.Controls.TextBlock
            {
                Text         = message,
                Foreground   = (System.Windows.Media.Brush)Application.Current.Resources["TextMuted"],
                TextWrapping = TextWrapping.Wrap,
                Margin       = new Thickness(0, 0, 0, 16),
            };
            infoMsgTb.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
            panel.Children.Add(infoMsgTb);

            var btns = new System.Windows.Controls.StackPanel
            {
                Orientation         = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            var btnOk = new System.Windows.Controls.Button
            {
                Content = Lang.T("BtnOk"),
                Style   = (Style)Application.Current.Resources["FlatBtn"],
                Padding = new Thickness(14, 6, 14, 6),
            };
            btnOk.Click += (_, _) => win.Close();
            btns.Children.Add(btnOk);
            panel.Children.Add(btns);
            border.Child = panel;
            win.Content  = border;
            win.ShowDialog();
        }

        private void ShowPortableInstallPrompt()
        {
            // Custom dialog with "Don't ask again" checkbox
            var win = new Window
            {
                WindowStyle           = WindowStyle.None,
                AllowsTransparency    = true,
                Background            = System.Windows.Media.Brushes.Transparent,
                Width                 = 420,
                SizeToContent         = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner                 = this,
                ResizeMode            = ResizeMode.NoResize,
            };

            bool suppress = false;
            bool install  = false;

            var border = new System.Windows.Controls.Border
            {
                Background      = (System.Windows.Media.Brush)Application.Current.Resources["WindowBg"],
                BorderBrush     = (System.Windows.Media.Brush)Application.Current.Resources["Accent"],
                BorderThickness = new Thickness(1),
                CornerRadius    = new System.Windows.CornerRadius(6),
                Padding         = new Thickness(20),
            };

            var panel = new System.Windows.Controls.StackPanel();

            var title = new System.Windows.Controls.TextBlock
            {
                Text       = Lang.T("InstallPortableTitle"),
                FontWeight = FontWeights.Bold,
                Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextPrimary"],
                Margin     = new Thickness(0, 0, 0, 10),
            };
            title.SetResourceReference(FontSizeProperty, "Theme.FontSize.Header");
            var body = new System.Windows.Controls.TextBlock
            {
                Text        = Lang.T("InstallPortablePrompt"),
                Foreground  = (System.Windows.Media.Brush)Application.Current.Resources["TextMuted"],
                TextWrapping= TextWrapping.Wrap,
                Margin      = new Thickness(0, 0, 0, 10),
            };
            body.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
            var chk = new System.Windows.Controls.CheckBox
            {
                Content    = Lang.T("InstallPortableDoNotAsk"),
                Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextMuted"],
                Margin     = new Thickness(0, 0, 0, 14),
            };
            chk.SetResourceReference(FontSizeProperty, "Theme.FontSize.Tiny");
            chk.Checked   += (_, _) => suppress = true;
            chk.Unchecked += (_, _) => suppress = false;

            var btns = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            var btnNo  = new System.Windows.Controls.Button { Content = Lang.T("BtnCancel"), Style = (Style)Application.Current.Resources["FlatBtn"], Padding = new Thickness(14,6,14,6), Margin = new Thickness(0,0,8,0) };
            var btnYes = new System.Windows.Controls.Button { Content = Lang.T("BtnInstall"), Style = (Style)Application.Current.Resources["SuccessBtn"], Padding = new Thickness(14,6,14,6) };
            btnNo.Click  += (_, _) => { install = false; win.Close(); };
            btnYes.Click += (_, _) => { install = true;  win.Close(); };
            btns.Children.Add(btnNo);
            btns.Children.Add(btnYes);

            panel.Children.Add(title);
            panel.Children.Add(body);
            panel.Children.Add(chk);
            panel.Children.Add(btns);
            border.Child = panel;
            win.Content  = border;
            win.ShowDialog();

            if (suppress)
            {
                ConfigSvc.Config.SuppressPortableUpdatePrompt = true;
                ConfigSvc.Save();
            }
            if (install)
                RunInstallPublic();
        }

        // ── Update check frequency ────────────────────────────────────────────
        private bool ShouldCheckForUpdates()
        {
            var freq = ConfigSvc.Config.UpdateCheckFrequency ?? "weekly";
            if (freq == "manual") return false;

            var last = ConfigSvc.Config.LastUpdateCheck;
            double daysSince = (DateTime.UtcNow - last).TotalDays;

            return freq switch
            {
                "onstart" => true,
                "daily"   => daysSince >= 1,
                "weekly"  => daysSince >= 7,
                _         => daysSince >= 7,
            };
        }

        public async System.Threading.Tasks.Task CheckForUpdatesAsync(bool silent)
        {
            try
            {
                var latest = await UpdateChecker.CheckNowAsync(ConfigSvc.Config, ConfigSvc.Save);

                // Always refresh the badge - even when no update is found (clears a stale badge).
                Dispatcher.Invoke(RefreshUpdateBadge);

                // Theme updates piggyback on the same check (same frequency/trigger) -
                // a passive badge only, no prompt, so it doesn't compete with the app update.
                _ = CheckForThemeUpdatesAsync();

                if (latest == null) return;
                if (!UpdateChecker.IsNewerVersion(latest.TagName)) return;

                // Ask on the UI thread, then start the download on a background thread.
                var shouldUpdate = false;
                await Dispatcher.InvokeAsync(() =>
                {
                    var current = UpdateChecker.CurrentVersionString;
                    shouldUpdate = ShowThemedYesNo(
                        Lang.T("UpdateAvailableMsg", latest.TagName, current),
                        Lang.T("UpdateAvailableTitle"));
                });

                if (shouldUpdate)
                {
                    if (UpdateChecker.NeedsElevation() && !await Dispatcher.InvokeAsync(EnsureElevated)) return;
                    var progress = new System.Progress<string>(
                        msg => LogSvc.Info($"[Update] {msg}"));
                    await UpdateChecker.UpdateAsync(
                        latest, progress, ConfigSvc.Config, ConfigSvc.Save,
                        onShutdown: () => Dispatcher.Invoke(
                            () => ((App)System.Windows.Application.Current).ShutdownApp()));
                }
            }
            catch { /* silent - network may not be available */ }
        }

        // ── ARM64 switch (x64 build running emulated on an ARM64 PC) ──────────
        private enum Arm64Choice { Download, Later, Dismiss }

        /// <summary>
        /// Offers to download the latest ARM64 build from GitHub and switch this install to it.
        /// Shown at startup only when running the x64 build on an ARM64 system. "Download" reuses
        /// the update pipeline forced to the arm64 asset; "Don't remind me" persists a flag.
        /// </summary>
        private async System.Threading.Tasks.Task OfferArm64SwitchAsync()
        {
            // Let the window settle before popping a modal over it.
            await System.Threading.Tasks.Task.Delay(1200);

            var choice = Arm64Choice.Later;
            await Dispatcher.InvokeAsync(() => { choice = ShowArm64SwitchPrompt(); });

            if (choice == Arm64Choice.Dismiss)
            {
                ConfigSvc.Config.ArmSwitchDismissed = true;
                ConfigSvc.Save();
                return;
            }
            if (choice != Arm64Choice.Download) return;   // Later → offer again next launch

            try
            {
                // Force the arm64 asset even though this process is emulated x64.
                var release = await UpdateChecker.FetchLatestReleaseAsync(forceArch: "arm64");
                if (release?.ZipUrl == null)
                {
                    await Dispatcher.InvokeAsync(() =>
                        ShowThemedInfo(Lang.T("Arm64NoticeNoAsset"), Lang.T("Arm64NoticeTitle")));
                    return;
                }

                if (UpdateChecker.NeedsElevation() && !await Dispatcher.InvokeAsync(EnsureElevated)) return;
                var progress = new System.Progress<string>(msg => LogSvc.Info($"[ARM64] {msg}"));
                await UpdateChecker.UpdateAsync(
                    release, progress, ConfigSvc.Config, ConfigSvc.Save,
                    onShutdown: () => Dispatcher.Invoke(
                        () => ((App)System.Windows.Application.Current).ShutdownApp()));
                // UpdateAsync calls onShutdown on success - execution never reaches here.
            }
            catch (Exception ex)
            {
                LogSvc.Warn($"[ARM64] switch failed: {ex.Message}");
                await Dispatcher.InvokeAsync(() =>
                    ShowThemedInfo(Lang.T("Arm64NoticeFailed"), Lang.T("Arm64NoticeTitle")));
            }
        }

        /// <summary>Themed three-choice prompt for the ARM64 switch: Download / Later / Don't remind me.</summary>
        private Arm64Choice ShowArm64SwitchPrompt()
        {
            var choice = Arm64Choice.Later;
            var win = new Window
            {
                WindowStyle           = WindowStyle.None,
                AllowsTransparency    = true,
                Background            = System.Windows.Media.Brushes.Transparent,
                Width                 = 440,
                SizeToContent         = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner                 = this,
                ResizeMode            = ResizeMode.NoResize,
            };

            var border = new System.Windows.Controls.Border
            {
                Background      = (System.Windows.Media.Brush)Application.Current.Resources["WindowBg"],
                BorderBrush     = (System.Windows.Media.Brush)Application.Current.Resources["Accent"],
                BorderThickness = new Thickness(1),
                CornerRadius    = new System.Windows.CornerRadius(6),
                Padding         = new Thickness(20),
            };

            var panel = new System.Windows.Controls.StackPanel();

            var titleTb = new System.Windows.Controls.TextBlock
            {
                Text       = Lang.T("Arm64NoticeTitle"),
                FontWeight = FontWeights.Bold,
                Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextPrimary"],
                Margin     = new Thickness(0, 0, 0, 10),
            };
            titleTb.SetResourceReference(FontSizeProperty, "Theme.FontSize");
            panel.Children.Add(titleTb);

            var msgTb = new System.Windows.Controls.TextBlock
            {
                Text         = Lang.T("Arm64NoticeMsg"),
                Foreground   = (System.Windows.Media.Brush)Application.Current.Resources["TextMuted"],
                TextWrapping = TextWrapping.Wrap,
                Margin       = new Thickness(0, 0, 0, 16),
            };
            msgTb.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
            panel.Children.Add(msgTb);

            var btns = new System.Windows.Controls.StackPanel
            {
                Orientation         = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            var btnDismiss  = new System.Windows.Controls.Button { Content = Lang.T("Arm64NoticeDismiss"),  Style = (Style)Application.Current.Resources["FlatBtn"],    Padding = new Thickness(14,6,14,6), Margin = new Thickness(0,0,8,0) };
            var btnLater    = new System.Windows.Controls.Button { Content = Lang.T("Arm64NoticeLater"),    Style = (Style)Application.Current.Resources["FlatBtn"],    Padding = new Thickness(14,6,14,6), Margin = new Thickness(0,0,8,0) };
            var btnDownload = new System.Windows.Controls.Button { Content = Lang.T("Arm64NoticeDownload"), Style = (Style)Application.Current.Resources["SuccessBtn"], Padding = new Thickness(14,6,14,6) };
            btnDismiss.Click  += (_, _) => { choice = Arm64Choice.Dismiss;  win.Close(); };
            btnLater.Click    += (_, _) => { choice = Arm64Choice.Later;    win.Close(); };
            btnDownload.Click += (_, _) => { choice = Arm64Choice.Download; win.Close(); };
            btns.Children.Add(btnDismiss);
            btns.Children.Add(btnLater);
            btns.Children.Add(btnDownload);
            panel.Children.Add(btns);

            border.Child = panel;
            win.Content  = border;
            win.ShowDialog();
            return choice;
        }

        /// <summary>Checks installed community themes against the repo manifest for updates -
        /// called alongside the app update check (same frequency/trigger). Purely a passive
        /// result (ConfigSvc.Config.ThemeUpdatesAvailable) for Settings to badge; unlike the
        /// app update, it never prompts on its own.</summary>
        public async System.Threading.Tasks.Task CheckForThemeUpdatesAsync()
        {
            try
            {
                var url = (ConfigSvc.Config.SharedThemesRepoUrl ?? "").Trim();
                if (string.IsNullOrWhiteSpace(url)) url = AppConfig.DefaultSharedThemesRepoUrl;

                var updated = await ThemeDownloadService.CheckForThemeUpdatesAsync(url, ThemeManager.SharedThemeRoot);
                ConfigSvc.Config.ThemeUpdatesAvailable = updated;
                ConfigSvc.Save();
            }
            catch { /* silent - network may not be available */ }
        }

        // ── Update badge ──────────────────────────────────────────────────────

        /// <summary>
        /// Shows or hides the ↑ update badge in the title bar based on whether
        /// a newer version has been seen. Safe to call from any thread via Dispatcher.
        /// </summary>
        public void RefreshUpdateBadge()
        {
            bool available = UpdateChecker.IsNewerVersion(ConfigSvc.Config.LatestKnownVersion);
            var vis = available ? Visibility.Visible : Visibility.Collapsed;

            if (UpdateAvailableBtn != null)
            {
                UpdateAvailableBtn.Visibility = vis;
                if (available)
                {
                    var ver = ConfigSvc.Config.LatestKnownVersion?.TrimStart('v', 'V') ?? "";
                    UpdateAvailableBtn.ToolTip =
                        $"MasselGUARD v{ver} is available - click to install";
                }
            }
            if (UpdateAvailableSep != null)
                UpdateAvailableSep.Visibility = vis;
        }

        // ── Install helpers (used by SettingsWindow) ──────────────────────────
        private static readonly string InstallRegKey    = @"SOFTWARE\MasselGUARD";
        private static readonly string InstallFolderName = "MasselGUARD";

        public bool IsInstalledCheck() =>
            GetInstalledPath() is string p &&
            System.IO.File.Exists(System.IO.Path.Combine(p, "MasselGUARD.exe"));

        public void RunInstallPublic()
        {
            if (!EnsureElevated()) return;   // Program Files, HKLM and the scheduled task need admin rights
            var mode = AppRunMode;

            if (mode == AppRunModeKind.Managed)
            {
                // Running FROM the install dir - only option is uninstall
                RunUninstall();
                return;
            }

            if (mode == AppRunModeKind.ManagedPortable)
            {
                // Running a separate copy while an installed version exists - offer overwrite
                var installed = GetInstalledPath()!;
                if (!ShowThemedYesNo(
                    Lang.T("InstallOverwritePrompt", installed),
                    Lang.T("InstallTitle")))
                    return;
                // Skip the folder picker and install directly to the existing location
                DoInstall(installed);
                return;
            }

            // Standalone - pick folder and install fresh
            var defaultParent = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string installDir = PickInstallFolder(defaultParent);
            if (string.IsNullOrEmpty(installDir)) return;
            DoInstall(installDir);
        }

        // ── MasselGUARD service (docs/dev/ServiceBackend-Design.md) ──────────────────

        /// <summary>Set by the "Install service" button when MasselGUARD is not installed yet: the
        /// normal install then sets the service up too, without asking a second time.</summary>
        private bool _installServiceAfterInstall;

        public bool ServiceInstalled => Services.ServiceInstaller.IsInstalled();

        /// <summary>One line for Settings: whether the service exists and whether this app uses it.</summary>
        public string ServiceStatusText()
        {
            var st = Services.ServiceInstaller.Status();
            if (st == null) return Lang.T("ServiceStatusNotInstalled");
            if (st != System.ServiceProcess.ServiceControllerStatus.Running) return Lang.T("ServiceStatusStopped");
            return Backend.IsService ? Lang.T("ServiceStatusActive") : Lang.T("ServiceStatusRestart");
        }

        /// <summary>Install the service when absent, remove it when present (Settings and wizard button).</summary>
        public void ToggleServicePublic()
        {
            if (ServiceInstalled) RemoveServiceFromUi(); else InstallServiceFromUi();
        }

        private void InstallServiceFromUi()
        {
            // The service must point at a local, stable copy: installing MasselGUARD comes first.
            if (AppRunMode != AppRunModeKind.Managed)
            {
                if (!ShowThemedYesNo(Lang.T("ServiceNeedsInstall"), Lang.T("ServiceTitle"))) return;
                _installServiceAfterInstall = true;
                RunInstallPublic();                 // relaunches the installed copy on success
                _installServiceAfterInstall = false;
                return;
            }

            var exe = System.IO.Path.Combine(GetInstalledPath()!, "MasselGUARD.exe");
            var (ok, msg) = Services.ServiceInstaller.InstallAuto(exe);
            if (!ok)
            {
                LogSvc.Warn($"Service install failed: {msg}");
                ShowThemedInfo(Lang.T("ServiceFailed", msg), Lang.T("ServiceTitle"));
                return;
            }
            LogSvc.Ok("MasselGUARD service installed.");
            // Start with Windows moves from the elevated task to the per-user entry.
            if (ConfigSvc.Config.StartWithWindows) ApplyAutostart(true, exe);
            if (ShowThemedYesNo(Lang.T("ServiceInstallDone"), Lang.T("ServiceTitle"))) RestartApp();
        }

        private void RemoveServiceFromUi()
        {
            if (!ShowThemedYesNo(Lang.T("ServiceRemoveConfirm"), Lang.T("ServiceTitle"))) return;
            var exe = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory) ?? "", "MasselGUARD.exe");
            var (ok, msg) = Services.ServiceInstaller.UninstallAuto(exe);
            if (!ok)
            {
                LogSvc.Warn($"Service removal failed: {msg}");
                ShowThemedInfo(Lang.T("ServiceFailed", msg), Lang.T("ServiceTitle"));
                return;
            }
            LogSvc.Ok("MasselGUARD service removed.");
            // Back to the elevated task when this process may create it (else the Run entry stays and UAC asks at logon).
            if (ConfigSvc.Config.StartWithWindows && Services.ServiceInstaller.IsElevated()) ApplyAutostart(true, exe);
            if (Backend.IsService && ShowThemedYesNo(Lang.T("ServiceRemoveDone"), Lang.T("ServiceTitle"))) RestartApp();
        }

        /// <summary>For actions that need administrator rights (install, autostart task, HKLM policy, orphan removal,
        /// updating an installed copy). Returns true when this process is elevated. Otherwise offers to restart
        /// elevated (UAC) and returns false: the user repeats the action in the elevated instance.</summary>
        public bool EnsureElevated()
        {
            if (Services.ServiceInstaller.IsElevated()) return true;
            if (!ShowThemedYesNo(Lang.T("ElevationNeededMsg"), Lang.T("ElevationNeededTitle"))) return false;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "MasselGUARD.exe"))
                { Verb = "runas", UseShellExecute = true });
                Application.Current.Dispatcher.BeginInvoke(() => ((App)Application.Current).ShutdownApp());
            }
            catch (System.ComponentModel.Win32Exception)
            {
                LogSvc.Warn("Administrator approval was cancelled.");
                ShowThemedInfo(Lang.T("ElevationCancelled"), Lang.T("ElevationNeededTitle"));
            }
            catch (Exception ex) { LogSvc.Warn($"Elevated restart failed: {ex.Message}"); }
            return false;
        }

        private void RestartApp()
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "MasselGUARD.exe"))
                { UseShellExecute = true });
                Application.Current.Dispatcher.BeginInvoke(() => ((App)Application.Current).ShutdownApp());
            }
            catch (Exception ex) { LogSvc.Warn($"Restart failed: {ex.Message}"); }
        }

        private void DoInstall(string installDir)
        {
            // An installed service keeps MasselGUARD.exe locked: stop it before the files are replaced,
            // and register it again afterwards (it then points at the new copy).
            bool serviceWasInstalled = Services.ServiceInstaller.IsInstalled();
            try
            {
                if (serviceWasInstalled && Services.ServiceInstaller.IsElevated()) Services.ServiceInstaller.Stop();
                LogSvc.Info($"Installing to: {installDir}");
                var currentExe = Environment.ProcessPath ?? AppContext.BaseDirectory;
                var sourceDir  = System.IO.Path.GetDirectoryName(currentExe)!;

                // 1. Copy files - explicit allowlist of what's actually needed to run,
                // rather than the source folder's entire contents. A portable copy can
                // pick up things that were never meant to travel into an install: .pdb
                // debug symbols, install-dotnet.bat (a first-run helper, pointless once
                // already running), and legacy cruft like an old exe-relative theme\
                // folder from before themes moved to %APPDATA%. Existing installs are
                // left alone - this only changes what a fresh install/update copies.
                System.IO.Directory.CreateDirectory(installDir);
                // The license files travel with the binaries: those licenses ask for it, and the About
                // page opens the local copies.
                foreach (var name in new[] { "MasselGUARD.exe", "MasselGUARDcli.exe", "tunnel.dll", "wireguard.dll",
                                             "LICENSE.txt", @"licenses\Apache-2.0.txt", "THIRD-PARTY-NOTICES.md" })
                {
                    var src = System.IO.Path.Combine(sourceDir, name);
                    if (System.IO.File.Exists(src))
                    {
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.Combine(installDir, name))!);
                        // A running service / tunnel / window holds the installed file: move it aside if needed.
                        if (Services.InstallFiles.CopyOverwriting(src, System.IO.Path.Combine(installDir, name)))
                            LogSvc.Info($"Install: {name} was in use - the old copy was renamed aside and is removed later.");
                    }
                }
                var langSrc = System.IO.Path.Combine(sourceDir, "lang");
                if (System.IO.Directory.Exists(langSrc))
                    CopyDirRecursive(langSrc, System.IO.Path.Combine(installDir, "lang"));

                // Managed preset - offer to carry the locked policy into the install so the
                // installed copy stays managed. Only asked when a *.masselguard sits alongside.
                try
                {
                    var presetSrc = System.IO.Directory.GetFiles(sourceDir, "*" + Services.PresetService.Extension);
                    if (presetSrc.Length > 0 &&
                        ShowThemedYesNo(Lang.T("InstallCopyPreset"), Lang.T("InstallTitle")))
                    {
                        foreach (var pf in presetSrc)
                            System.IO.File.Copy(pf,
                                System.IO.Path.Combine(installDir, System.IO.Path.GetFileName(pf)),
                                overwrite: true);
                    }
                }
                catch { /* preset copy is best-effort */ }

                var installedExe = System.IO.Path.Combine(installDir, "MasselGUARD.exe");

                // 2. Start Menu shortcut
                var startMenuDir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                    InstallFolderName);
                System.IO.Directory.CreateDirectory(startMenuDir);
                var shortcut = System.IO.Path.Combine(startMenuDir, "MasselGUARD.lnk");
                RunPS($@"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{shortcut}');$s.TargetPath='{installedExe}';$s.WorkingDirectory='{installDir}';$s.Save()");

                // 3. Registry + config
                using (var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(InstallRegKey)!)
                    key.SetValue("InstallPath", installDir);
                ConfigSvc.Config.InstalledPath = installDir;
                ConfigSvc.Save();

                LogSvc.Ok(Lang.T("InstallDone"));

                // 3b. Service: asked for explicitly, already present (re-point it), or offered now.
                bool wantService = _installServiceAfterInstall || serviceWasInstalled;
                if (!wantService)
                    wantService = ShowThemedYesNo(Lang.T("InstallServicePrompt"), Lang.T("InstallTitle"));
                if (wantService)
                {
                    var (sok, smsg) = Services.ServiceInstaller.InstallAuto(installedExe);
                    if (sok) LogSvc.Ok("MasselGUARD service installed.");
                    else
                    {
                        LogSvc.Warn($"Service install failed: {smsg}");
                        ShowThemedInfo(Lang.T("ServiceFailed", smsg), Lang.T("ServiceTitle"));
                    }
                }

                // 4. Auto-start - only ask if not already configured
                if (!GetStartWithWindows())
                {
                    if (ShowThemedYesNo(Lang.T("InstallAutostart"), Lang.T("InstallAutostartTitle")))
                    {
                        ApplyAutostart(true, installedExe);
                        ConfigSvc.Config.StartWithWindows = true;
                        ConfigSvc.Save();
                    }
                }
                else
                {
                    // Already configured - re-register with new exe path silently
                    ApplyAutostart(true, installedExe);
                }

                // 5. Relaunch from installed location
                LogSvc.Ok(Lang.T("InstallRestarting"));
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(installedExe)
                    { UseShellExecute = true });
                Application.Current.Dispatcher.BeginInvoke(() =>
                    ((App)Application.Current).ShutdownApp());
            }
            catch (Exception ex)
            {
                if (serviceWasInstalled) { try { Services.ServiceInstaller.Start(); } catch { } }
                LogSvc.Warn($"Install failed: {ex.Message}");
                MessageBox.Show(Lang.T("InstallFailed", ex.Message), Lang.T("InstallTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RunUninstall()
        {
            var installDir = GetInstalledPath();
            if (installDir == null || !System.IO.Directory.Exists(installDir))
            {
                ShowThemedInfo(Lang.T("NotInstalled"), Lang.T("UninstallTitle")); return;
            }
            if (!ShowThemedYesNo(Lang.T("UninstallConfirm"), Lang.T("UninstallTitle")))
                return;

            bool keepConfig = ShowThemedYesNo(Lang.T("UninstallKeepConfig"),
                Lang.T("UninstallKeepConfigTitle"));

            try
            {
                LogSvc.Info("Uninstalling...");
                Services.AutostartRunKey.Disable();
                // The service holds MasselGUARD.exe open; remove it first (asks for approval when needed).
                if (Services.ServiceInstaller.IsInstalled())
                {
                    var (sok, smsg) = Services.ServiceInstaller.UninstallAuto(System.IO.Path.Combine(installDir, "MasselGUARD.exe"));
                    if (!sok) LogSvc.Warn($"Service removal failed: {smsg}");
                }
                RunPS("Unregister-ScheduledTask -TaskName 'MasselGUARD' -Confirm:$false -ErrorAction SilentlyContinue");
                try { Services.ShellMenuService.Unregister(); } catch { }   // Explorer right-click entries
                var startMenuDir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                    InstallFolderName);
                if (System.IO.Directory.Exists(startMenuDir))
                    System.IO.Directory.Delete(startMenuDir, recursive: true);
                Microsoft.Win32.Registry.LocalMachine.DeleteSubKey(InstallRegKey, false);
                ConfigSvc.Config.InstalledPath = null;
                ConfigSvc.Save();

                if (!keepConfig)
                {
                    var appData = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "MasselGUARD");
                    if (System.IO.Directory.Exists(appData))
                        System.IO.Directory.Delete(appData, recursive: true);
                }

                var current = System.IO.Path.GetDirectoryName(
                    Environment.ProcessPath ?? AppContext.BaseDirectory) ?? "";
                bool runningFromInstall = string.Equals(current, installDir,
                    StringComparison.OrdinalIgnoreCase);

                LogSvc.Ok("Uninstall complete.");

                if (runningFromInstall)
                {
                    // Schedule deletion of own folder and exit
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        "cmd.exe", $"/c timeout /t 2 /nobreak >nul & rd /s /q \"{installDir}\"")
                    { CreateNoWindow = true, UseShellExecute = false });
                    Application.Current.Dispatcher.BeginInvoke(() =>
                        ((App)Application.Current).ShutdownApp());
                }
            }
            catch (Exception ex)
            {
                LogSvc.Warn($"Uninstall failed: {ex.Message}");
                ShowThemedInfo(Lang.T("UninstallFailed", ex.Message), Lang.T("UninstallTitle"));
            }
        }

        private string PickInstallFolder(string defaultParent)
        {
            string? finalResult = null;

            var win = new Window
            {
                WindowStyle=WindowStyle.None, AllowsTransparency=true,
                Background=System.Windows.Media.Brushes.Transparent,
                Width=500, SizeToContent=SizeToContent.Height,
                WindowStartupLocation=WindowStartupLocation.CenterOwner,
                Owner=this, ResizeMode=ResizeMode.NoResize,
            };
            var border = new System.Windows.Controls.Border
            {
                Background=(System.Windows.Media.Brush)Application.Current.Resources["WindowBg"],
                BorderBrush=(System.Windows.Media.Brush)Application.Current.Resources["Accent"],
                BorderThickness=new Thickness(1),
                CornerRadius=new System.Windows.CornerRadius(6),
                Padding=new Thickness(20),
            };
            var panel = new System.Windows.Controls.StackPanel();

            var installTitleTb = new System.Windows.Controls.TextBlock
            {
                Text=Lang.T("InstallTitle"), FontWeight=FontWeights.Bold,
                Foreground=(System.Windows.Media.Brush)Application.Current.Resources["TextPrimary"],
                Margin=new Thickness(0,0,0,12),
            };
            installTitleTb.SetResourceReference(FontSizeProperty, "Theme.FontSize.Header");
            panel.Children.Add(installTitleTb);
            var installSelectFolderTb = new System.Windows.Controls.TextBlock
            {
                Text=Lang.T("InstallPickFolderMsg"),
                Foreground=(System.Windows.Media.Brush)Application.Current.Resources["TextMuted"],
                Margin=new Thickness(0,0,0,4),
            };
            installSelectFolderTb.SetResourceReference(FontSizeProperty, "Theme.FontSize.Tiny");
            panel.Children.Add(installSelectFolderTb);

            var folderRow = new System.Windows.Controls.Grid { Margin=new Thickness(0,0,0,8) };
            folderRow.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width=new GridLength(1,GridUnitType.Star) });
            folderRow.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width=GridLength.Auto });

            var folderBox = new System.Windows.Controls.TextBox
            {
                Text=defaultParent,
                FontFamily=(System.Windows.Media.FontFamily)Application.Current.Resources["Theme.FontFamily"],
                Background=(System.Windows.Media.Brush)Application.Current.Resources["CardBg"],
                Foreground=(System.Windows.Media.Brush)Application.Current.Resources["TextPrimary"],
                BorderBrush=(System.Windows.Media.Brush)Application.Current.Resources["BorderColor"],
                BorderThickness=new Thickness(1), Padding=new Thickness(6,4,6,4),
                VerticalContentAlignment=VerticalAlignment.Center,
            };
            folderBox.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");
            var browseBtn = new System.Windows.Controls.Button
            {
                Content="…", Style=(Style)Application.Current.Resources["FlatBtn"],
                Padding=new Thickness(10,4,10,4), Margin=new Thickness(6,0,0,0),
                VerticalAlignment=VerticalAlignment.Center,
            };
            System.Windows.Controls.Grid.SetColumn(folderBox,0);
            System.Windows.Controls.Grid.SetColumn(browseBtn,1);
            folderRow.Children.Add(folderBox); folderRow.Children.Add(browseBtn);
            panel.Children.Add(folderRow);

            var willInstallToTb = new System.Windows.Controls.TextBlock
            {
                Text=Lang.T("InstallWillInstallTo"),
                Foreground=(System.Windows.Media.Brush)Application.Current.Resources["TextMuted"],
                Margin=new Thickness(0,0,0,2),
            };
            willInstallToTb.SetResourceReference(FontSizeProperty, "Theme.FontSize.Tiny");
            panel.Children.Add(willInstallToTb);
            var resolvedLabel = new System.Windows.Controls.TextBlock
            {
                FontFamily=(System.Windows.Media.FontFamily)Application.Current.Resources["Theme.FontFamily"],
                FontWeight=FontWeights.Bold,
                Foreground=(System.Windows.Media.Brush)Application.Current.Resources["Accent"],
                TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,0,0,16),
            };
            resolvedLabel.SetResourceReference(FontSizeProperty, "Theme.FontSize.Small");

            void UpdateResolved()
            {
                var parent = folderBox.Text.Trim();
                resolvedLabel.Text = string.IsNullOrEmpty(parent) ? ""
                    : System.IO.Path.GetFullPath(System.IO.Path.Combine(parent, InstallFolderName));
            }
            UpdateResolved();
            folderBox.TextChanged += (_,_) => UpdateResolved();
            panel.Children.Add(resolvedLabel);

            browseBtn.Click += (_,_) =>
            {
                var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description=Lang.T("InstallPickFolderMsg"),
                    SelectedPath=folderBox.Text.Trim(),
                    ShowNewFolderButton=true,
                };
                if (dlg.ShowDialog()==System.Windows.Forms.DialogResult.OK)
                    folderBox.Text=dlg.SelectedPath;
            };

            var btns = new System.Windows.Controls.StackPanel
            {
                Orientation=System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment=HorizontalAlignment.Right,
            };
            var btnCancel  = new System.Windows.Controls.Button { Content=Lang.T("BtnCancel"),  Style=(Style)Application.Current.Resources["FlatBtn"],    Padding=new Thickness(14,6,14,6), Margin=new Thickness(0,0,8,0) };
            var btnInstall = new System.Windows.Controls.Button { Content=Lang.T("BtnInstall"), Style=(Style)Application.Current.Resources["SuccessBtn"], Padding=new Thickness(14,6,14,6) };
            btnCancel.Click  += (_,_) => { finalResult=null; win.Close(); };
            btnInstall.Click += (_,_) =>
            {
                var parent = folderBox.Text.Trim();
                if (string.IsNullOrEmpty(parent)) { resolvedLabel.Text=Lang.T("InstallPickFolderMsg"); return; }
                finalResult = System.IO.Path.GetFullPath(System.IO.Path.Combine(parent, InstallFolderName));
                // Save chosen path to config immediately
                ConfigSvc.Config.InstalledPath = finalResult;
                ConfigSvc.Save();
                win.Close();
            };
            btns.Children.Add(btnCancel); btns.Children.Add(btnInstall);
            panel.Children.Add(btns);
            border.Child=panel; win.Content=border;
            win.ShowDialog();
            return finalResult ?? "";
        }

        private static void CopyDirRecursive(string src, string dst)
        {
            System.IO.Directory.CreateDirectory(dst);
            foreach (var f in System.IO.Directory.GetFiles(src))
                System.IO.File.Copy(f, System.IO.Path.Combine(dst,
                    System.IO.Path.GetFileName(f)), overwrite: true);
            foreach (var dir in System.IO.Directory.GetDirectories(src))
            {
                var name = System.IO.Path.GetFileName(dir);
                var dest = System.IO.Path.Combine(dst, name);
                CopyDirRecursive(dir, dest);
            }
        }

        public bool GetStartWithWindows() => Services.AutostartRunKey.IsEnabled() || ScheduledTaskExists();

        private static bool ScheduledTaskExists()
        {
            // Check if our scheduled task exists
            try
            {
                var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "schtasks.exe", "/query /tn \"MasselGUARD\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
                p?.WaitForExit(2000);
                return p?.ExitCode == 0;
            }
            catch { return false; }
        }

        public void SetStartWithWindows(bool enable)
        {
            // With the service the per-user Run entry is enough (no admin rights). Otherwise the elevated
            // scheduled task is needed, and so is removing a task that is still there.
            bool needAdmin = enable ? (!ServiceInstalled || ScheduledTaskExists()) : ScheduledTaskExists();
            if (needAdmin && !EnsureElevated()) return;
            var exe = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
            ApplyAutostart(enable, exe);
            if (!enable)
                try { Services.ShellMenuService.Unregister(); } catch { }   // Explorer right-click entries
            ConfigSvc.Config.StartWithWindows = enable;
            ConfigSvc.Save();
        }

        /// <summary>Registers or removes "start with Windows" for <paramref name="exe"/>. With the MasselGUARD
        /// service installed it is a per-user Run entry (the app starts unelevated, the service does the
        /// privileged work); without it, the elevated scheduled task (RunLevel Highest, needs admin).
        /// The other mechanism is removed so the app is not started twice at logon.</summary>
        private void ApplyAutostart(bool enable, string exe)
        {
            const string removeTask = "Unregister-ScheduledTask -TaskName 'MasselGUARD' -Confirm:$false -ErrorAction SilentlyContinue";
            bool elevated = Services.ServiceInstaller.IsElevated();
            if (!enable)
            {
                Services.AutostartRunKey.Disable();
                if (elevated && ScheduledTaskExists()) RunPS(removeTask);
                return;
            }
            if (ServiceInstalled)
            {
                Services.AutostartRunKey.Enable(exe);
                if (elevated && ScheduledTaskExists()) RunPS(removeTask);
                else if (ScheduledTaskExists()) LogSvc.Warn("The old elevated startup task is still registered; it needs administrator rights to remove.");
                LogSvc.Ok("Start with Windows: per-user startup entry registered.");
            }
            else
            {
                RunPS($@"$a=New-ScheduledTaskAction -Execute '{exe}';$t=New-ScheduledTaskTrigger -AtLogOn;$p=New-ScheduledTaskPrincipal -UserId $env:USERNAME -RunLevel Highest;Register-ScheduledTask -TaskName 'MasselGUARD' -Action $a -Trigger $t -Principal $p -Force");
                Services.AutostartRunKey.Disable();
                LogSvc.Ok(Lang.T("InstallScheduledOk"));
            }
        }

        private static bool RunPS(string script)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                    $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"")
                { UseShellExecute = false, CreateNoWindow = true };
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.WaitForExit(30000);
                return p.ExitCode == 0;
            }
            catch { return false; }
        }
        public string? GetInstalledPath()
        {
            // Issue #70: config.json can be changed without elevation, and an elevated process registers the autostart
            // task and the service from this path. Elevated, only the HKLM value (admin-only) is trusted.
            bool elevated = Services.ServiceInstaller.IsElevated();

            // Primary (unelevated only): config.json InstalledPath (stored as directory)
            var dir = ConfigSvc.Config.InstalledPath;
            if (!elevated && !string.IsNullOrEmpty(dir))
            {
                var exe = System.IO.Path.Combine(dir, "MasselGUARD.exe");
                if (System.IO.File.Exists(exe)) return dir;
            }

            // Fallback: registry written during install
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine
                    .OpenSubKey(InstallRegKey);
                if (key?.GetValue("InstallPath") is string regDir &&
                    System.IO.File.Exists(System.IO.Path.Combine(regDir, "MasselGUARD.exe")))
                {
                    // Sync back to config
                    if (!string.Equals(ConfigSvc.Config.InstalledPath, regDir, StringComparison.OrdinalIgnoreCase))
                    {
                        ConfigSvc.Config.InstalledPath = regDir;
                        ConfigSvc.Save();
                    }
                    return regDir;
                }
            }
            catch { }

            return null;
        }

        public bool IsRunningPortableWhileInstalled()
        {
            var installed = GetInstalledPath();
            if (installed == null) return false;
            return !installed.Equals(Environment.ProcessPath,
                StringComparison.OrdinalIgnoreCase);
        }

        // RunUpdate() is superseded by UpdateChecker.UpdateAsync().
        // Kept as a no-op to avoid compilation errors if any dead code still references it.
        [System.Obsolete("Use UpdateChecker.UpdateAsync() instead.")]
        public void RunUpdate() => LogSvc.Warn("RunUpdate() called - use UpdateChecker.UpdateAsync().");

        public (MessageBoxResult result, bool suppress) ShowUpdatePrompt(string msg, string title)
        {
            // Simple implementation - SettingsWindow has the suppress checkbox
            var res = MessageBox.Show(msg, title, MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            return (res, false);
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Info / statistics section
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>Tunnels the user has hidden by clicking their legend entry.</summary>
        private readonly HashSet<string> _hiddenChartTunnels =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Colour assigned to each tunnel name (populated by RenderChart).</summary>
        private readonly Dictionary<string, System.Windows.Media.Color> _chartColors =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>History entries + period totals per tunnel, cached per render pass.</summary>
        private record ChartTunnelData(
            List<Models.ConnectionHistoryEntry> Entries,
            long PeriodRx, long PeriodTx);
        private readonly Dictionary<string, ChartTunnelData> _chartData =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Previous Rx/Tx snapshot for live KB/s computation.</summary>
        private readonly Dictionary<string, (long rx, long tx)> _prevStats =
            new(StringComparer.OrdinalIgnoreCase);

        // Session navigation
        private int _navIndex = -1;   // -1 = no active nav selection

        // Chart layout - set by RenderChartCore, read by MouseMove hit-testing
        private const double ChartBarH    = 16;
        private const double ChartBarGap  =  5;
        private const double ChartSsidGap =  2;
        /// <summary>Y coordinate where the WiFi band starts (0 when no WiFi rendered).</summary>
        private double _chartWifiBandTop  =  0;
        /// <summary>Ordered list of SSIDs rendered in the WiFi band (top to bottom).</summary>
        private List<string> _chartSsids  = new();

        // WiFi SSID chart support
        private readonly HashSet<string> _hiddenWifiSsids =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, System.Windows.Media.Color> _wifiColors =
            new(StringComparer.OrdinalIgnoreCase);

        // Stable per-name colour INDEX (only ever grows) so each tunnel / SSID keeps the
        // same slot across renders. The actual colour is derived from the active THEME at
        // draw time (TimelinePaletteColor), so the timeline matches whatever theme is
        // selected - no manual colour picking, and it scales to any number of tunnels/SSIDs.
        private readonly Dictionary<string, int> _chartColorIndex = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _wifiColorIndex  = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _dnsColorIndex   = new(StringComparer.OrdinalIgnoreCase);

        private static int ColorIndexFor(Dictionary<string, int> map, string name)
        {
            if (!map.TryGetValue(name, out var idx)) { idx = map.Count; map[name] = idx; }
            return idx;
        }

        /// <summary>
        /// Timeline segment colour for the Nth tunnel/SSID, derived from the theme's Accent.
        /// Hues fan out from the accent by the golden angle (evenly spread + distinct for any
        /// count); the WiFi band is phase-shifted 180° so it reads differently from the
        /// tunnel bar. Saturation/brightness adapt to a dark vs light theme.
        /// </summary>
        private System.Windows.Media.Color TimelinePaletteColor(int index, bool wifi)
        {
            double baseHue = 210;   // fallback if Accent can't be read
            if (FindResource("Accent") is SolidColorBrush ab)
                RgbToHsv(ab.Color, out baseHue, out _, out _);

            bool dark = true;
            if (FindResource("WindowBg") is SolidColorBrush wb)
                dark = (wb.Color.R * 0.299 + wb.Color.G * 0.587 + wb.Color.B * 0.114) < 128;

            double hue = baseHue + (wifi ? 180.0 : 0.0) + index * 137.50776;
            double sat = wifi ? 0.50 : 0.62;
            double val = dark ? 0.85 : 0.68;
            return HsvToColor(hue, sat, val);
        }

        private static void RgbToHsv(System.Windows.Media.Color c, out double h, out double s, out double v)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            h = 0;
            if (d != 0)
            {
                if      (max == r) h = 60 * (((g - b) / d) % 6);
                else if (max == g) h = 60 * (((b - r) / d) + 2);
                else               h = 60 * (((r - g) / d) + 4);
            }
            if (h < 0) h += 360;
            s = max == 0 ? 0 : d / max;
            v = max;
        }

        private static System.Windows.Media.Color HsvToColor(double h, double s, double v)
        {
            h = ((h % 360) + 360) % 360;
            double c = v * s, x = c * (1 - Math.Abs((h / 60.0 % 2) - 1)), m = v - c;
            double r = 0, g = 0, b = 0;
            if      (h <  60) { r = c; g = x; }
            else if (h < 120) { r = x; g = c; }
            else if (h < 180) { g = c; b = x; }
            else if (h < 240) { g = x; b = c; }
            else if (h < 300) { r = x; b = c; }
            else              { r = c; b = x; }
            return System.Windows.Media.Color.FromRgb(
                (byte)Math.Round((r + m) * 255),
                (byte)Math.Round((g + m) * 255),
                (byte)Math.Round((b + m) * 255));
        }

        /// <summary>Apply the configured InfoSectionMode - called on load and after settings save.</summary>
        public void ApplyInfoSectionMode()
        {
            var cfg = ConfigSvc.Config;

            // The panel (with its header bar) is available whenever there's anything chartable -
            // NOT gated on the pane toggles, so the TIMELINE / DATA USAGE toggles stay reachable
            // even when both panes are off (RenderChart then collapses just the chart area).
            bool timelineContent = (cfg.ShowTimeline   && cfg.StoreConnectionHistory)
                                || (cfg.ShowWifiInChart && cfg.StoreWifiHistory);
            bool chartable = timelineContent || cfg.StoreConnectionHistory;
            // The top-bar Charts toggle can hide the whole info panel even when there's data; a
            // disabled Charts feature (ChartsEnabled=false) hides it as well.
            InfoSectionBorder.Visibility = (chartable && cfg.ChartsEnabled && cfg.ChartsSectionVisible)
                ? Visibility.Visible : Visibility.Collapsed;

            // Sync range toggle buttons with persisted config. Suppress the persist handler
            // while setting them programmatically (both the XAML default and this restore raise
            // Checked) so the loaded 24h/7d/31d range isn't clobbered back to 24h on startup.
            _infoRangeReady = false;
            int rangeDays = cfg.InfoTimeRangeDays;
            if (Range24hBtn != null) Range24hBtn.IsChecked  = rangeDays == 1;
            if (Range7dBtn  != null) Range7dBtn.IsChecked   = rangeDays == 7;
            if (Range31dBtn != null) Range31dBtn.IsChecked  = rangeDays == 31;
            _infoRangeReady = true;

            // Sync the two independent pane toggles (suppress persist while setting them, like the
            // range buttons) and show the ◀▶ session-nav only when the Timeline pane is on.
            _infoPanesReady = false;
            if (ModeTimelineBtn != null) ModeTimelineBtn.IsChecked = cfg.ShowTimelinePane;
            if (ModeUsageBtn    != null) ModeUsageBtn.IsChecked    = cfg.ShowUsagePane;
            if (ModeDnsBtn      != null) ModeDnsBtn.IsChecked      = cfg.ShowDnsPane;
            _infoPanesReady = true;
            SetNavButtonsVisible(cfg.ShowTimelinePane);
            ApplyUsageWindowHeight();   // grow/shrink for the usage pane(s) on load + settings save

            if (chartable)
                RefreshInfoSection();
        }

        // False until the startup restore in ApplyInfoSectionMode has run; suppresses persisting
        // the 24h/7d/31d range while the buttons are set programmatically (XAML default + restore),
        // so the saved range survives a restart instead of being clobbered back to 24h.
        private bool _infoRangeReady;

        private void InfoRange_Changed(object sender, RoutedEventArgs e)
        {
            if (!_infoRangeReady) return;   // ignore programmatic checks during init/restore
            ConfigSvc.Config.InfoTimeRangeDays =
                Range31dBtn?.IsChecked == true ? 31 :
                Range7dBtn?.IsChecked  == true ?  7 : 1;
            ConfigSvc.Save();
            RefreshInfoSection();
        }

        private void TimelineCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
            => RefreshInfoSection();

        /// <summary>Called each second from OnStatusTick when the info section is visible.</summary>
        private DateTime _lastInfoRender = DateTime.MinValue;

        /// <param name="force">false for the 1 s tick: the whole chart is rebuilt (hundreds of shapes), so it
        /// is only redrawn every <c>ChartRefreshIdleSec</c> (nothing connected) / <c>ChartRefreshActiveSec</c>
        /// (a tunnel is up, live bytes). Resizes, range/mode changes and theme changes force an immediate redraw.</param>
        private void RefreshInfoSection(bool force = true)
        {
            if (InfoSectionBorder.Visibility != Visibility.Visible) return;
            if (!force)
            {
                double minGap = _vm.TunnelList.Any(t => t.IsActive)
                    ? ConfigSvc.Config.ChartRefreshActiveSec : ConfigSvc.Config.ChartRefreshIdleSec;
                if ((DateTime.UtcNow - _lastInfoRender).TotalSeconds < minGap) return;
            }
            _lastInfoRender = DateTime.UtcNow;

            // Update live KB/s snapshots for active tunnels
            foreach (var tvm in _vm.TunnelList.Where(t => t.IsActive))
            {
                var s = TunnelDll.GetTrafficStats(tvm.Name);
                if (s.AdapterFound) _prevStats[tvm.Name] = (s.RxBytes, s.TxBytes);
            }

            // Remember nav state so we can restore it after the redraw
            int savedNavIndex = _navIndex;
            RenderChart();

            // Re-pin the nav tooltip if the user had navigated to a session
            if (savedNavIndex >= 0)
            {
                var entries = GetNavEntries();
                if (savedNavIndex < entries.Count)
                {
                    _navIndex = savedNavIndex;
                    UpdateNavLabel(_navIndex, entries.Count);
                    ShowNavTooltip(entries[_navIndex].Name, entries[_navIndex].Entry);
                }
            }
        }

        // ── Chart rendering ───────────────────────────────────────────────────

        private bool UsageMode        => ConfigSvc.Config.ShowUsagePane;      // Data-usage pane shown
        private bool ShowTimelinePane => ConfigSvc.Config.ShowTimelinePane;   // Timeline pane shown
        private bool DnsMode          => ConfigSvc.Config.ShowDnsPane;        // DNS pane shown

        /// <summary>DNS profile/server names the user hid via the DNS legend pills.</summary>
        private readonly HashSet<string> _hiddenDnsNames = new(StringComparer.OrdinalIgnoreCase);

        // False until ApplyInfoSectionMode has synced the pane toggles; suppresses persisting
        // while the two toggles are set programmatically (XAML default + restore).
        private bool _infoPanesReady;

        private void RenderChart()
        {
            bool t = ShowTimelinePane, u = UsageMode, d = DnsMode;
            int  shownCount = (t ? 1 : 0) + (u ? 1 : 0) + (d ? 1 : 0);
            bool multi = shownCount >= 2;   // ≥2 panes → frame each as its own card with a gap

            // Each pane is its own view; when ≥2 show, give each a full card treatment (border +
            // background + inner padding). Solo, a pane sits flush (the outer card frames it).
            var frame  = new Thickness(multi ? 1 : 0);
            var pad    = multi ? new Thickness(8, 6, 8, 6) : new Thickness(0);
            var paneBg = multi ? (System.Windows.Media.Brush)FindResource("Surface")
                               : System.Windows.Media.Brushes.Transparent;

            // Stacked in declaration order: Usage, Timeline, DNS. Give each visible pane a top-gap
            // margin except the first visible one, so consecutive panes are separated cleanly.
            bool seen = false;
            void Pane(Border? host, bool show)
            {
                if (host == null) return;
                host.Visibility      = show ? Visibility.Visible : Visibility.Collapsed;
                host.BorderThickness = frame;
                host.Padding         = pad;
                host.Background       = paneBg;
                host.Margin          = new Thickness(0, (show && seen && multi) ? 8 : 0, 0, 0);
                if (show) seen = true;
            }
            Pane(UsagePaneHost,    u);
            Pane(TimelinePaneHost, t);
            Pane(DnsPaneHost,      d);

            // The header bar stays; only the chart area + legend collapse when no pane is shown
            // (so the toggles remain reachable to switch a pane back on).
            bool anyPane = t || u || d;
            var areaVis  = anyPane ? Visibility.Visible : Visibility.Collapsed;
            if (ChartCanvasArea != null) ChartCanvasArea.Visibility = areaVis;
            if (LegendRow       != null) LegendRow.Visibility       = areaVis;
            // No chart, no range: hide the 24h/7d/31d selector when collapsed (the ◀▶ nav is already
            // hidden with the timeline pane via SetNavButtonsVisible).
            if (RangeGroup != null) RangeGroup.Visibility = areaVis;

            // Collapse the gap + legend rows to 0 when nothing is shown so the section shrinks to a
            // slim status bar instead of leaving ~23 px of dead space below the header. The header
            // then drops its bottom divider and rounds all four corners so it stands on its own.
            if (ChartGapRowDef != null) ChartGapRowDef.Height = new GridLength(anyPane ? 5 : 0);
            // Legend wraps to as many lines as it needs → Auto height when shown, 0 when collapsed.
            if (LegendRowDef   != null) LegendRowDef.Height   = anyPane ? GridLength.Auto : new GridLength(0);
            if (InfoHeaderBar != null)
            {
                InfoHeaderBar.BorderThickness = new Thickness(0, 0, 0, anyPane ? 1 : 0);
                InfoHeaderBar.CornerRadius    = (System.Windows.CornerRadius)FindResource(
                    anyPane ? "Theme.CornerRadiusTop" : "Theme.CornerRadius");
            }

            ChartOverlayCanvas?.Children.Clear();
            UsageOverlayCanvas?.Children.Clear();
            DnsOverlayCanvas?.Children.Clear();

            // Usage first, timeline last: the timeline owns the shared legend (tunnels + WiFi, a
            // superset) and the session-nav index when both panes are shown.
            if (u && UsageCanvas != null && UsageOverlayCanvas != null)
                RenderUsageChart(UsageCanvas, UsageOverlayCanvas);
            if (t) RenderChartCore();
            if (d && DnsPaneCanvas != null) RenderDnsChart(DnsPaneCanvas);
            else DnsLegendPanel?.Children.Clear();
            if (!t && !u) { LegendPanel?.Children.Clear(); WifiLegendPanel?.Children.Clear(); }

            // Hide the "WireGuard" caption row when there are no tunnel chips (Wi-Fi hides itself in DrawWifiBand).
            if (VpnLegendGroup != null)
                VpnLegendGroup.Visibility = (anyPane && LegendPanel != null && LegendPanel.Children.Count > 0)
                    ? Visibility.Visible : Visibility.Collapsed;
            if (DnsLegendContainer != null)
                DnsLegendContainer.Visibility = (d && DnsLegendPanel != null && DnsLegendPanel.Children.Count > 0)
                    ? Visibility.Visible : Visibility.Collapsed;
        }

        // ── Data-usage bar chart (Timeline ⇄ Data usage toggle) ─────────────────
        private sealed class UsageBucket
        {
            public DateTime Start;
            public DateTime End;
            public readonly Dictionary<string, long> ByTunnel = new(StringComparer.OrdinalIgnoreCase);
            public long Total { get { long s = 0; foreach (var v in ByTunnel.Values) s += v; return s; } }
        }
        private readonly List<UsageBucket> _usageBuckets = new();

        /// <summary>
        /// Renders per-bucket data usage as stacked bars over the selected range.
        /// 24h → hourly buckets, 7d / 31d → daily buckets; each bucket is coloured
        /// per tunnel (same palette as the timeline). Bytes are attributed to the
        /// bucket of a session's ConnectedAt (matching the cap accounting); the live
        /// session's bytes land in the current bucket. The selected range doubles as
        /// the cap period, so the legend shows progress toward each tunnel's
        /// day / week / month cap.
        /// </summary>
        // The canvas params shadow the like-named fields so the whole body draws into whichever
        // pair is passed - TimelineCanvas/ChartOverlayCanvas (single) or UsageCanvas/UsageOverlayCanvas
        // (when stacked under the timeline).
        private void RenderUsageChart(System.Windows.Controls.Canvas TimelineCanvas, System.Windows.Controls.Canvas ChartOverlayCanvas)
        {
            TimelineCanvas.Children.Clear();
            ChartOverlayCanvas.Children.Clear();
            LegendPanel.Children.Clear();
            WifiLegendPanel.Children.Clear();
            WifiLegendContainer.Visibility = Visibility.Collapsed;
            _chartData.Clear();
            _chartColors.Clear();
            _usageBuckets.Clear();
            if (!ShowTimelinePane) _navIndex = -1;   // don't reset the timeline's nav when it's also shown

            double W = TimelineCanvas.ActualWidth;
            if (W < 20) return;

            int rangeDays = ConfigSvc.Config.InfoTimeRangeDays;   // 1 / 7 / 31
            var now = DateTime.Now;

            // ── Build buckets ─────────────────────────────────────────────────
            int count; TimeSpan unit; DateTime first;
            if (rangeDays == 1)
            {
                count = 24; unit = TimeSpan.FromHours(1);
                var hourFloor = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
                first = hourFloor - TimeSpan.FromHours(count - 1);
            }
            else
            {
                count = rangeDays; unit = TimeSpan.FromDays(1);
                first = now.Date - TimeSpan.FromDays(count - 1);
            }
            for (int i = 0; i < count; i++)
            {
                var bs = first + TimeSpan.FromTicks(unit.Ticks * i);
                _usageBuckets.Add(new UsageBucket { Start = bs, End = bs + unit });
            }
            var rangeStart = _usageBuckets[0].Start;
            var rangeEnd   = _usageBuckets[^1].End;
            int BucketIndex(DateTime t)
                => (t < rangeStart || t >= rangeEnd) ? -1 : (int)((t - rangeStart).Ticks / unit.Ticks);

            // ── Tunnels present + colours ─────────────────────────────────────
            var entries = HistorySvc.Entries
                .Where(e => e.ConnectedAt >= rangeStart && e.ConnectedAt < rangeEnd)
                .ToList();
            var tunnelNames = entries.Select(e => e.TunnelName)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList();
            foreach (var tvm in _vm.TunnelList.Where(t => t.IsActive))
                if (!tunnelNames.Contains(tvm.Name, StringComparer.OrdinalIgnoreCase))
                    tunnelNames.Add(tvm.Name);
            foreach (var name in tunnelNames)
                _chartColors[name] = TimelinePaletteColor(ColorIndexFor(_chartColorIndex, name), wifi: false);

            // ── Fill buckets: closed sessions at their ConnectedAt bucket ─────
            foreach (var e in entries)
            {
                if (_hiddenChartTunnels.Contains(e.TunnelName)) continue;
                int bi = BucketIndex(e.ConnectedAt);
                if (bi < 0) continue;
                long bytes = e.SessionRxBytes + e.SessionTxBytes;
                if (bytes <= 0) continue;
                var d = _usageBuckets[bi].ByTunnel;
                d.TryGetValue(e.TunnelName, out var cur);
                d[e.TunnelName] = cur + bytes;
            }
            // Live session → current (last) bucket
            foreach (var tvm in _vm.TunnelList.Where(t => t.IsActive))
            {
                if (_hiddenChartTunnels.Contains(tvm.Name)) continue;
                if (_prevStats.TryGetValue(tvm.Name, out var lv))
                {
                    long bytes = lv.rx + lv.tx;
                    if (bytes <= 0) continue;
                    var d = _usageBuckets[^1].ByTunnel;
                    d.TryGetValue(tvm.Name, out var cur);
                    d[tvm.Name] = cur + bytes;
                }
            }

            // ── Geometry ──────────────────────────────────────────────────────
            const double axisH  = 18;
            const double chartH = 120;
            TimelineCanvas.Height = chartH + axisH;

            // Lines are per-tunnel (not stacked), so scale to the largest single value.
            long maxSingle = 0;
            foreach (var b in _usageBuckets)
                foreach (var kv in b.ByTunnel)
                    if (!_hiddenChartTunnels.Contains(kv.Key) && kv.Value > maxSingle) maxSingle = kv.Value;
            bool empty = maxSingle <= 0;
            if (maxSingle <= 0) maxSingle = 1;

            var gridBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(28, 128, 128, 128));
            var tickBrush = (System.Windows.Media.Brush)FindResource("TextMuted");

            // Baseline + a faint mid gridline + max-value label
            TimelineCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = 0, Y1 = chartH, X2 = W, Y2 = chartH, Stroke = gridBrush, StrokeThickness = 1,
            });
            TimelineCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = 0, Y1 = chartH / 2, X2 = W, Y2 = chartH / 2, Stroke = gridBrush, StrokeThickness = 1,
                StrokeDashArray = new System.Windows.Media.DoubleCollection { 3, 3 },
            });
            if (!empty)
            {
                var maxLbl = new TextBlock { Text = FormatInfoBytes(maxSingle), FontSize = 8, Foreground = tickBrush };
                System.Windows.Controls.Canvas.SetLeft(maxLbl, 2);
                System.Windows.Controls.Canvas.SetTop(maxLbl, 0);
                TimelineCanvas.Children.Add(maxLbl);
            }

            // ── Lines with dots - one series per tunnel ───────────────────────
            double slot = W / count;
            double CenterX(int i) => i * slot + slot / 2.0;
            double YFor(long v)  => chartH - v / (double)maxSingle * chartH;

            foreach (var name in tunnelNames)
            {
                if (_hiddenChartTunnels.Contains(name)) continue;
                var stroke = new System.Windows.Media.SolidColorBrush(_chartColors[name]);

                // Line through every bucket centre (zeros sit on the baseline).
                if (count > 1)
                {
                    var pts = new System.Windows.Media.PointCollection(count);
                    for (int i = 0; i < count; i++)
                    {
                        _usageBuckets[i].ByTunnel.TryGetValue(name, out var v);
                        pts.Add(new System.Windows.Point(CenterX(i), YFor(v)));
                    }
                    TimelineCanvas.Children.Add(new System.Windows.Shapes.Polyline
                    {
                        Points = pts, Stroke = stroke, StrokeThickness = 1.6,
                        StrokeLineJoin = System.Windows.Media.PenLineJoin.Round,
                    });
                }

                // Dots only where there is usage, so the markers mean something.
                const double dotR = 5.0;
                for (int i = 0; i < count; i++)
                {
                    if (!_usageBuckets[i].ByTunnel.TryGetValue(name, out var v) || v <= 0) continue;
                    var dot = new System.Windows.Shapes.Ellipse { Width = dotR, Height = dotR, Fill = stroke };
                    System.Windows.Controls.Canvas.SetLeft(dot, CenterX(i) - dotR / 2);
                    System.Windows.Controls.Canvas.SetTop(dot, YFor(v) - dotR / 2);
                    TimelineCanvas.Children.Add(dot);
                }
            }

            // ── Limit markers - a red ring on the bucket where cumulative usage
            //    first reached the cap for this range. The line then either drops
            //    (killed) or continues (limit overruled), which the eye reads off. ──
            string limitKey = rangeDays == 1 ? "ChartLimitDay" : rangeDays == 7 ? "ChartLimitWeek" : "ChartLimitMonth";
            var dangerBrush = (System.Windows.Media.Brush)FindResource("Danger");
            foreach (var name in tunnelNames)
            {
                if (_hiddenChartTunnels.Contains(name)) continue;
                var stored = ConfigSvc.Config.Tunnels
                    .FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (stored == null) continue;
                int capMB = rangeDays == 1 ? stored.DailyUserCapMB
                          : rangeDays == 7 ? stored.WeeklyUserCapMB
                          :                  stored.MonthlyUserCapMB;
                if (capMB <= 0) continue;
                long capBytes = (long)capMB * 1_048_576L;

                long cum = 0; int hitBucket = -1;
                for (int i = 0; i < count; i++)
                {
                    _usageBuckets[i].ByTunnel.TryGetValue(name, out var v);
                    cum += v;
                    if (cum >= capBytes) { hitBucket = i; break; }
                }
                if (hitBucket < 0) continue;

                _usageBuckets[hitBucket].ByTunnel.TryGetValue(name, out var hv);
                double mx = CenterX(hitBucket), my = YFor(hv);
                const double ringR = 11.0;
                var ring = new System.Windows.Shapes.Ellipse
                {
                    Width = ringR, Height = ringR,
                    Stroke = dangerBrush, StrokeThickness = 2,
                    Fill = System.Windows.Media.Brushes.Transparent,
                    ToolTip = Lang.T(limitKey, name, FormatInfoBytes(capBytes)),
                };
                System.Windows.Controls.Canvas.SetLeft(ring, mx - ringR / 2);
                System.Windows.Controls.Canvas.SetTop(ring, my - ringR / 2);
                TimelineCanvas.Children.Add(ring);
            }

            // ── Axis labels ───────────────────────────────────────────────────
            int labelEvery = rangeDays == 1 ? 4 : rangeDays == 7 ? 1 : 5;
            for (int i = 0; i < count; i += labelEvery)
            {
                var b   = _usageBuckets[i];
                var lbl = rangeDays == 1 ? b.Start.ToString("HH:mm") : b.Start.ToString("ddd d", Lang.Culture);
                var tb  = new TextBlock { Text = lbl, FontSize = 8, Foreground = tickBrush };
                tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double cx = i * slot + slot / 2.0;
                System.Windows.Controls.Canvas.SetLeft(tb, Math.Clamp(cx - tb.DesiredSize.Width / 2, 0, Math.Max(0, W - tb.DesiredSize.Width)));
                System.Windows.Controls.Canvas.SetTop(tb, chartH + 2);
                TimelineCanvas.Children.Add(tb);
            }

            // ── Legend: tunnel name + colour dot chip (usage lives on the chart) ─
            foreach (var name in tunnelNames)
            {
                var capturedName = name;
                LegendPanel.Children.Add(BuildLegendChip(
                    name, _chartColors[name], _hiddenChartTunnels.Contains(name), null,
                    () => { if (!_hiddenChartTunnels.Remove(capturedName)) _hiddenChartTunnels.Add(capturedName); RenderChart(); }));
            }
        }

        private void RenderChartCore()
        {
            TimelineCanvas.Children.Clear();
            ChartOverlayCanvas.Children.Clear();
            LegendPanel.Children.Clear();
            WifiLegendPanel.Children.Clear();
            WifiLegendContainer.Visibility = Visibility.Collapsed;
            _chartData.Clear();
            _chartColors.Clear();
            _navIndex = -1;

            double W = TimelineCanvas.ActualWidth;
            if (W < 20) return;

            var now   = DateTime.Now;
            var span  = ConfigSvc.Config.InfoTimeRangeDays == 31 ? TimeSpan.FromDays(31) : ConfigSvc.Config.InfoTimeRangeDays == 7 ? TimeSpan.FromDays(7) : TimeSpan.FromHours(24);
            var start = now - span;

            // Fixed bar geometry
            const double barH    = 16;
            const double barGap  = 5;
            const double ssidGap = 2;   // gap between per-SSID rows
            const double axisH   = 20;  // tall enough for two-line "ddd\nHH:mm" labels

            // ── Collect tunnels in the window ─────────────────────────────────
            bool showTunnels = ConfigSvc.Config.ShowTimeline && ConfigSvc.Config.StoreConnectionHistory;

            var allEntries = showTunnels
                ? HistorySvc.Entries
                    .Where(e => e.ConnectedAt >= start || (e.DisconnectedAt ?? now) >= start)
                    .ToList()
                : new List<Models.ConnectionHistoryEntry>();

            var tunnelNames = allEntries
                .Select(e => e.TunnelName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n)
                .ToList();

            if (showTunnels)
                foreach (var tvm in _vm.TunnelList.Where(t => t.IsActive))
                    if (!tunnelNames.Contains(tvm.Name, StringComparer.OrdinalIgnoreCase))
                        tunnelNames.Add(tvm.Name);

            // ── Assign colours + build cached data ───────────────────────────
            for (int i = 0; i < tunnelNames.Count; i++)
            {
                string name   = tunnelNames[i];
                var    color  = TimelinePaletteColor(ColorIndexFor(_chartColorIndex, name), wifi: false);
                _chartColors[name] = color;

                var tunnelEntries = allEntries
                    .Where(e => e.TunnelName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(e => e.ConnectedAt)
                    .ToList();

                // Synthesise open entry for active tunnel not yet in history
                var tvm = _vm.TunnelList
                    .FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (tvm?.IsActive == true && !tunnelEntries.Any(e => e.DisconnectedAt == null))
                    tunnelEntries.Add(new Models.ConnectionHistoryEntry
                        { TunnelName = name, ConnectedAt = now, DisconnectedAt = null });

                // Period totals (completed sessions only - active session RxBytes ~ cumulative since adapter up)
                long periodRx = tunnelEntries.Where(e => e.DisconnectedAt.HasValue).Sum(e => e.SessionRxBytes);
                long periodTx = tunnelEntries.Where(e => e.DisconnectedAt.HasValue).Sum(e => e.SessionTxBytes);
                if (tvm?.IsActive == true && _prevStats.TryGetValue(name, out var live))
                    { periodRx += live.rx; periodTx += live.tx; }

                _chartData[name] = new ChartTunnelData(tunnelEntries, periodRx, periodTx);
            }

            // ── WiFi entries ──────────────────────────────────────────────────
            var ssidEntriesInWindow = (ConfigSvc.Config.ShowWifiInChart && ConfigSvc.Config.StoreWifiHistory)
                ? HistorySvc.SsidEntries
                    .Where(e => e.ConnectedAt >= start || (e.DisconnectedAt ?? now) >= start)
                    .OrderBy(e => e.ConnectedAt).ToList()
                : new List<Models.WifiHistoryEntry>();
            bool showWifi = ssidEntriesInWindow.Count > 0;

            // All SSIDs on one combined row (like the tunnel bar)
            var distinctSsids = showWifi
                ? ssidEntriesInWindow.Select(e => e.Ssid)
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList()
                : new List<string>();
            double wifiTotalH = showWifi ? barGap + barH : 0;

            // Set canvas height so the card auto-sizes
            double totalH     = barH + wifiTotalH + axisH;
            TimelineCanvas.Height = totalH;
            double wifiBandTop = barH + barGap;

            // Expose layout to hover hit-testing (single combined row)
            _chartWifiBandTop = showWifi ? wifiBandTop : double.MaxValue;

            // ── Coordinate helper ─────────────────────────────────────────────
            double LocalX(DateTime dt) =>
                Math.Clamp((dt - start).TotalSeconds / span.TotalSeconds * W, 0, W);

            int n = tunnelNames.Count;

            // ── Vertical grid lines + time-axis labels ────────────────────────
            var gridBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(28, 128, 128, 128));
            var tickBrush = (System.Windows.Media.Brush)FindResource("TextMuted");

            double barsH  = barH + wifiTotalH;  // total height of bar area
            int rangeDays2 = ConfigSvc.Config.InfoTimeRangeDays;
            int tickCount  = 7;   // 7 ticks works for all three ranges
            for (int t = 0; t <= tickCount; t++)
            {
                double frac = (double)t / tickCount;
                double x    = Math.Round(frac * W);

                TimelineCanvas.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = x, Y1 = 0, X2 = x, Y2 = barsH,
                    Stroke = gridBrush, StrokeThickness = 1,
                });

                var dt  = start + TimeSpan.FromSeconds(span.TotalSeconds * frac);
                var lbl = rangeDays2 >= 7 ? dt.ToString("ddd\nHH:mm", Lang.Culture) : dt.ToString("HH:mm");
                var tb  = new TextBlock
                {
                    Text = lbl, FontSize = 8, Foreground = tickBrush,
                    TextAlignment = TextAlignment.Center, LineHeight = 9,
                };
                tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double lblW = tb.DesiredSize.Width;
                System.Windows.Controls.Canvas.SetLeft(tb, Math.Clamp(x - lblW / 2, 0, Math.Max(0, W - lblW)));
                System.Windows.Controls.Canvas.SetTop(tb, barsH);
                TimelineCanvas.Children.Add(tb);
            }

            var greyDisconn = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(90, 128, 128, 128));

            if (n > 0)
                DrawTunnelBar(W, barH, start, now, LocalX, greyDisconn);

            if (showWifi)
                DrawWifiBand(W, wifiBandTop, barH, ssidGap, start, now, LocalX, ssidEntriesInWindow, distinctSsids);

            // ── Legend ────────────────────────────────────────────────────────
            for (int i = 0; i < tunnelNames.Count; i++)
            {
                string name = tunnelNames[i];

                // Tooltip: period totals
                object? tip = null;
                if (_chartData.TryGetValue(name, out var cd) && (cd.PeriodRx > 0 || cd.PeriodTx > 0))
                {
                    var tp = new StackPanel { Orientation = Orientation.Vertical };
                    tp.Children.Add(new TextBlock { Text = name, FontSize = 10, FontWeight = FontWeights.SemiBold });
                    tp.Children.Add(new TextBlock { Text = Lang.T("ChartPeriodTotal", FormatInfoBytes(cd.PeriodTx), FormatInfoBytes(cd.PeriodRx)), FontSize = 9 });
                    tip = new ToolTip { Content = tp };
                }

                var capturedName = name;
                LegendPanel.Children.Add(BuildLegendChip(
                    name, _chartColors[name], _hiddenChartTunnels.Contains(name), tip,
                    () => { if (!_hiddenChartTunnels.Remove(capturedName)) _hiddenChartTunnels.Add(capturedName); RenderChart(); }));
            }

            // Nav label: show total session count
            UpdateNavLabel(-1, GetNavEntries().Count);
        }

        // ── Tunnel bar: all tunnels on one bar, stacked when simultaneous ────

        private void DrawTunnelBar(double W, double barH,
            DateTime start, DateTime now, Func<DateTime, double> LocalX,
            System.Windows.Media.Brush greyDisconn)
        {
            double midY = barH / 2;

            // Grey dashed baseline (visible in disconnected gaps)
            TimelineCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = 0, Y1 = midY, X2 = W, Y2 = midY,
                Stroke = greyDisconn, StrokeThickness = 1,
                StrokeDashArray = new System.Windows.Media.DoubleCollection { 3, 3 },
            });

            // Build sorted event list
            var events = new List<(DateTime t, string name, bool connect)>();
            foreach (var (name, data) in _chartData)
            {
                if (_hiddenChartTunnels.Contains(name)) continue;
                foreach (var e in data.Entries)
                {
                    var cs = e.ConnectedAt < start ? start : e.ConnectedAt;
                    if (cs >= now) continue;
                    events.Add((cs, name, true));
                    var ds = e.DisconnectedAt.HasValue
                        ? (e.DisconnectedAt.Value > now ? now : e.DisconnectedAt.Value) : now;
                    if (ds > cs) events.Add((ds, name, false));
                }
            }
            events.Sort((a, b) => a.t.CompareTo(b.t));

            // Walk intervals
            var      active = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime cur    = start;

            void DrawInterval(DateTime t1, DateTime t2)
            {
                if (active.Count == 0 || t2 <= t1) return;
                double x1     = LocalX(t1);
                double x2     = LocalX(t2);
                double sw     = Math.Max(x2 - x1, 1.5);
                int    cnt    = active.Count;
                double sliceH = barH / cnt;
                int    j      = 0;
                foreach (var tName in active)
                {
                    if (!_chartColors.TryGetValue(tName, out var col)) { j++; continue; }
                    double ty = j * sliceH;

                    var fillRect = new System.Windows.Shapes.Rectangle
                    {
                        Width  = sw, Height = sliceH,
                        Fill   = new System.Windows.Media.SolidColorBrush(
                                     System.Windows.Media.Color.FromArgb(55, col.R, col.G, col.B)),
                    };
                    System.Windows.Controls.Canvas.SetLeft(fillRect, x1);
                    System.Windows.Controls.Canvas.SetTop(fillRect, ty);
                    TimelineCanvas.Children.Add(fillRect);

                    TimelineCanvas.Children.Add(new System.Windows.Shapes.Line
                    {
                        X1 = x1, Y1 = ty, X2 = x1 + sw, Y2 = ty,
                        Stroke = new System.Windows.Media.SolidColorBrush(col),
                        StrokeThickness = 1.5,
                    });
                    j++;
                }
            }

            foreach (var ev in events)
            {
                DrawInterval(cur, ev.t);
                cur = ev.t;
                if (ev.connect) active.Add(ev.name);
                else            active.Remove(ev.name);
            }
            DrawInterval(cur, now);
        }

        // ── WiFi SSID band ────────────────────────────────────────────────────

        private void DrawWifiBand(double W, double bandTop, double rowH, double rowGap,
            DateTime start, DateTime now, Func<DateTime, double> LocalX,
            List<Models.WifiHistoryEntry> entries, List<string> orderedSsids)
        {
            // Separator line above the WiFi section
            TimelineCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = 0, Y1 = bandTop - 1, X2 = W, Y2 = bandTop - 1,
                Stroke = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(35, 128, 128, 128)),
                StrokeThickness = 1,
            });

            // Re-derive every SSID colour from the theme each render (so theme switches
            // apply), keyed by a stable per-SSID index so each SSID keeps its colour.
            _wifiColors.Clear();
            foreach (var ssid in orderedSsids)
                _wifiColors[ssid] = TimelinePaletteColor(ColorIndexFor(_wifiColorIndex, ssid), wifi: true);

            // Single row background for the whole WiFi band
            var bgRect = new System.Windows.Shapes.Rectangle
            {
                Width = W, Height = rowH,
                Fill  = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromArgb(10, 128, 128, 128)),
            };
            System.Windows.Controls.Canvas.SetLeft(bgRect, 0);
            System.Windows.Controls.Canvas.SetTop(bgRect, bandTop);
            TimelineCanvas.Children.Add(bgRect);

            // All SSID segments on the same row, coloured per SSID
            foreach (var e in entries)
            {
                if (_hiddenWifiSsids.Contains(e.Ssid)) continue;
                if (!_wifiColors.TryGetValue(e.Ssid, out var color)) continue;

                var segStart = e.ConnectedAt < start ? start : e.ConnectedAt;
                var segEnd   = e.DisconnectedAt.HasValue
                    ? (e.DisconnectedAt.Value > now ? now : e.DisconnectedAt.Value) : now;
                if (segEnd <= segStart) continue;

                double x1 = LocalX(segStart);
                double x2 = LocalX(segEnd);
                double sw = Math.Max(x2 - x1, 1.5);

                var fillRect = new System.Windows.Shapes.Rectangle
                {
                    Width   = sw,
                    Height  = rowH - 2,
                    Fill    = new System.Windows.Media.SolidColorBrush(
                                  System.Windows.Media.Color.FromArgb(210, color.R, color.G, color.B)),
                    RadiusX = 1, RadiusY = 1,
                };
                System.Windows.Controls.Canvas.SetLeft(fillRect, x1);
                System.Windows.Controls.Canvas.SetTop(fillRect, bandTop + 1);
                TimelineCanvas.Children.Add(fillRect);

                // Inline SSID label if the segment is wide enough
                if (sw > 18)
                {
                    double luminance = color.R * 0.299 + color.G * 0.587 + color.B * 0.114;
                    var textBrush = new System.Windows.Media.SolidColorBrush(
                        luminance > 140 ? System.Windows.Media.Colors.Black
                                        : System.Windows.Media.Colors.White);
                    var lbl = new TextBlock
                    {
                        Text              = e.Ssid,
                        FontSize          = 7,
                        Foreground        = textBrush,
                        Width             = sw - 4,
                        TextTrimming      = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    System.Windows.Controls.Canvas.SetLeft(lbl, x1 + 2);
                    System.Windows.Controls.Canvas.SetTop(lbl, bandTop + (rowH - 9) / 2.0);
                    TimelineCanvas.Children.Add(lbl);
                }
            }

            // ── WiFi legend items ─────────────────────────────────────────────
            foreach (var ssid in orderedSsids)
            {
                var capturedSsid = ssid;
                WifiLegendPanel.Children.Add(BuildLegendChip(
                    ssid, _wifiColors[ssid], _hiddenWifiSsids.Contains(ssid), null,
                    () => { if (!_hiddenWifiSsids.Remove(capturedSsid)) _hiddenWifiSsids.Add(capturedSsid); RenderChart(); }));
            }

            WifiLegendContainer.Visibility =
                orderedSsids.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ── DNS pane (which DNS profile / resolver was active over time) ─────────
        // Standalone pane (its own toggle), drawn into DnsPaneCanvas. Mirrors the
        // timeline's grid + time-axis, draws one combined band of DNS-activation
        // segments (profile name, or the actual resolver IP when no profile applied),
        // and builds profile "pills" into DnsLegendPanel.
        private void RenderDnsChart(System.Windows.Controls.Canvas canvas)
        {
            canvas.Children.Clear();
            DnsLegendPanel?.Children.Clear();

            double W = canvas.ActualWidth;
            if (W < 20) { canvas.Height = 0; return; }

            var now   = DateTime.Now;
            var span  = ConfigSvc.Config.InfoTimeRangeDays == 31 ? TimeSpan.FromDays(31)
                      : ConfigSvc.Config.InfoTimeRangeDays == 7  ? TimeSpan.FromDays(7)
                      : TimeSpan.FromHours(24);
            var start = now - span;

            const double barH  = 16;
            const double axisH = 20;
            canvas.Height = barH + axisH;

            double LocalX(DateTime dt) =>
                Math.Clamp((dt - start).TotalSeconds / span.TotalSeconds * W, 0, W);

            // ── DNS-activation entries in the window ──────────────────────────
            // Content gate mirrors the timeline: Capture DNS (StoreDnsHistory) must be on to have
            // data, and Show DNS (ShowDnsInChart) must be on to draw it. The header DNS pane toggle
            // (ShowDnsPane) separately controls whether this pane is visible at all.
            var entries = (ConfigSvc.Config.StoreDnsHistory && ConfigSvc.Config.ShowDnsInChart)
                ? HistorySvc.DnsEntries
                    .Where(e => !string.IsNullOrEmpty(e.Name)
                             && (e.ConnectedAt >= start || (e.DisconnectedAt ?? now) >= start))
                    .OrderBy(e => e.ConnectedAt).ToList()
                : new List<Models.DnsHistoryEntry>();

            var names = entries.Select(e => e.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList();

            // Re-derive each colour from the theme each render, keyed stably per name.
            var dnsColors = new Dictionary<string, System.Windows.Media.Color>(StringComparer.OrdinalIgnoreCase);
            foreach (var nm in names)
                dnsColors[nm] = TimelinePaletteColor(ColorIndexFor(_dnsColorIndex, nm), wifi: false);

            // ── Vertical grid lines + time-axis labels ────────────────────────
            var gridBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(28, 128, 128, 128));
            var tickBrush = (System.Windows.Media.Brush)FindResource("TextMuted");
            int rangeDays = ConfigSvc.Config.InfoTimeRangeDays;
            const int tickCount = 7;
            for (int t = 0; t <= tickCount; t++)
            {
                double frac = (double)t / tickCount;
                double x    = Math.Round(frac * W);
                canvas.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = x, Y1 = 0, X2 = x, Y2 = barH,
                    Stroke = gridBrush, StrokeThickness = 1,
                });
                var dt  = start + TimeSpan.FromSeconds(span.TotalSeconds * frac);
                var lbl = rangeDays >= 7 ? dt.ToString("ddd\nHH:mm", Lang.Culture) : dt.ToString("HH:mm");
                var tb  = new TextBlock
                {
                    Text = lbl, FontSize = 8, Foreground = tickBrush,
                    TextAlignment = TextAlignment.Center, LineHeight = 9,
                };
                tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double lblW = tb.DesiredSize.Width;
                System.Windows.Controls.Canvas.SetLeft(tb, Math.Clamp(x - lblW / 2, 0, Math.Max(0, W - lblW)));
                System.Windows.Controls.Canvas.SetTop(tb, barH);
                canvas.Children.Add(tb);
            }

            // ── Row background ────────────────────────────────────────────────
            var bgRect = new System.Windows.Shapes.Rectangle
            {
                Width = W, Height = barH,
                Fill  = new System.Windows.Media.SolidColorBrush(
                            System.Windows.Media.Color.FromArgb(10, 128, 128, 128)),
            };
            System.Windows.Controls.Canvas.SetLeft(bgRect, 0);
            System.Windows.Controls.Canvas.SetTop(bgRect, 0);
            canvas.Children.Add(bgRect);

            // ── Segments ──────────────────────────────────────────────────────
            foreach (var e in entries)
            {
                if (_hiddenDnsNames.Contains(e.Name)) continue;
                if (!dnsColors.TryGetValue(e.Name, out var color)) continue;

                var segStart = e.ConnectedAt < start ? start : e.ConnectedAt;
                var segEnd   = e.DisconnectedAt.HasValue
                    ? (e.DisconnectedAt.Value > now ? now : e.DisconnectedAt.Value) : now;
                if (segEnd <= segStart) continue;

                double x1 = LocalX(segStart);
                double x2 = LocalX(segEnd);
                double sw = Math.Max(x2 - x1, 1.5);

                var fillRect = new System.Windows.Shapes.Rectangle
                {
                    Width   = sw, Height = barH - 2,
                    Fill    = new System.Windows.Media.SolidColorBrush(
                                  System.Windows.Media.Color.FromArgb(210, color.R, color.G, color.B)),
                    RadiusX = 1, RadiusY = 1,
                    // Hover detail comes from the DNS-pane overlay (DnsPaneCanvas_MouseMove), so no
                    // per-segment ToolTip here (it would double up with the crosshair tooltip).
                };
                System.Windows.Controls.Canvas.SetLeft(fillRect, x1);
                System.Windows.Controls.Canvas.SetTop(fillRect, 1);
                canvas.Children.Add(fillRect);

                if (sw > 18)
                {
                    double luminance = color.R * 0.299 + color.G * 0.587 + color.B * 0.114;
                    var lbl = new TextBlock
                    {
                        Text = e.Name, FontSize = 7,
                        Foreground = new System.Windows.Media.SolidColorBrush(
                            luminance > 140 ? System.Windows.Media.Colors.Black : System.Windows.Media.Colors.White),
                        Width = sw - 4, TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    System.Windows.Controls.Canvas.SetLeft(lbl, x1 + 2);
                    System.Windows.Controls.Canvas.SetTop(lbl, (barH - 9) / 2.0);
                    canvas.Children.Add(lbl);
                }
            }

            // ── Pills (legend chips) ──────────────────────────────────────────
            foreach (var nm in names)
            {
                var captured = nm;
                DnsLegendPanel?.Children.Add(BuildLegendChip(
                    nm, dnsColors[nm], _hiddenDnsNames.Contains(nm), null,
                    () => { if (!_hiddenDnsNames.Remove(captured)) _hiddenDnsNames.Add(captured); RenderChart(); }));
            }
        }

        private void DnsPaneCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
            => RefreshInfoSection();

        private void DnsPaneCanvas_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
            => DnsOverlayCanvas?.Children.Clear();

        // Hover for the DNS pane: a crosshair + the unified tooltip (tunnels + WiFi + DNS + usage),
        // drawn into the non-hit-test overlay.
        private void DnsPaneCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (DnsOverlayCanvas == null || DnsPaneCanvas == null) return;
            DnsOverlayCanvas.Children.Clear();

            double W = DnsPaneCanvas.ActualWidth;
            if (W < 4) return;
            const double barH = 16;   // band height in RenderDnsChart (axis sits below)

            var    pos = e.GetPosition(DnsPaneCanvas);
            double mX  = Math.Clamp(pos.X, 0, W);

            var now   = DateTime.Now;
            var span  = ConfigSvc.Config.InfoTimeRangeDays == 31 ? TimeSpan.FromDays(31)
                      : ConfigSvc.Config.InfoTimeRangeDays == 7  ? TimeSpan.FromDays(7)
                      : TimeSpan.FromHours(24);
            var start  = now - span;
            var hoverT = start + TimeSpan.FromSeconds(mX / W * span.TotalSeconds);

            // Crosshair through the band (stop before the axis labels).
            DnsOverlayCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = mX, Y1 = 0, X2 = mX, Y2 = barH,
                Stroke = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(120, 255, 255, 255)),
                StrokeThickness = 1,
                StrokeDashArray = new System.Windows.Media.DoubleCollection { 2, 2 },
            });

            var tipStack = BuildHoverTip(hoverT, W);
            if (tipStack == null) return;

            var tip = new Border
            {
                Background      = (System.Windows.Media.Brush)FindResource("CardBg"),
                BorderBrush     = (System.Windows.Media.Brush)FindResource("BorderColor"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                Child           = tipStack,
            };
            tip.Measure(new Size(600, 400));
            double bW = tip.DesiredSize.Width, bH = tip.DesiredSize.Height;
            double oW = DnsOverlayCanvas.ActualWidth, oH = DnsOverlayCanvas.ActualHeight;
            double xPos = mX + 12;
            if (xPos + bW > oW) xPos = mX - bW - 12;
            xPos = Math.Clamp(xPos, 0, Math.Max(0, oW - bW));
            double yPos = Math.Clamp(pos.Y + 6, 0, Math.Max(0, oH - bH - 2));
            System.Windows.Controls.Canvas.SetLeft(tip, xPos);
            System.Windows.Controls.Canvas.SetTop(tip, yPos);
            DnsOverlayCanvas.Children.Add(tip);
        }

        // ── Legend chips ──────────────────────────────────────────────────────

        /// <summary>
        /// Builds one wrapping legend chip - a rounded pill with a colour dot + label - for the
        /// VPN and Wi-Fi legends. Clicking it runs <paramref name="onToggle"/> (hide/show that
        /// series in the chart); a hidden series is dimmed and struck through. An optional
        /// <paramref name="tooltip"/> (e.g. period totals) is attached when supplied.
        /// </summary>
        private Border BuildLegendChip(string label, System.Windows.Media.Color color, bool hidden,
                                       object? tooltip, Action onToggle)
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 9, Height = 9,
                Fill = new System.Windows.Media.SolidColorBrush(color),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var text = new TextBlock
            {
                Text              = label,
                FontSize          = 9,
                FontFamily        = (System.Windows.Media.FontFamily)FindResource("Theme.FontFamily"),
                Foreground        = (System.Windows.Media.Brush)FindResource("TextMuted"),
                Margin            = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextDecorations   = hidden ? System.Windows.TextDecorations.Strikethrough : null,
            };
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(dot);
            content.Children.Add(text);

            var chip = new Border
            {
                Background      = (System.Windows.Media.Brush)FindResource("CardBg"),
                BorderBrush     = (System.Windows.Media.Brush)FindResource("BorderColor"),
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(9),
                Padding         = new Thickness(6, 1, 8, 1),
                Margin          = new Thickness(0, 0, 6, 4),
                Cursor          = System.Windows.Input.Cursors.Hand,
                Opacity         = hidden ? 0.45 : 1.0,
                SnapsToDevicePixels = true,
                Child           = content,
            };
            if (tooltip != null) chip.ToolTip = tooltip;
            chip.MouseLeftButtonUp += (_, _) => onToggle();
            return chip;
        }

        // ── Chart hover (crosshair + tooltip) ────────────────────────────────

        // Switch between Timeline and Data-usage views.
        private void InfoMode_Changed(object sender, RoutedEventArgs e)
        {
            // Fires while the XAML is still being parsed (ModeTimelineBtn's default IsChecked),
            // before the canvases exist - bail until built. Also suppressed (_infoPanesReady)
            // while ApplyInfoSectionMode sets the toggles programmatically. ApplyInfoSectionMode
            // does the real sync afterwards.
            if (ConfigSvc?.Config == null || ChartOverlayCanvas == null || !_infoPanesReady) return;
            ConfigSvc.Config.ShowTimelinePane = ModeTimelineBtn?.IsChecked == true;
            ConfigSvc.Config.ShowUsagePane    = ModeUsageBtn?.IsChecked == true;
            ConfigSvc.Config.ShowDnsPane      = ModeDnsBtn?.IsChecked == true;
            ConfigSvc.Save();
            SetNavButtonsVisible(ConfigSvc.Config.ShowTimelinePane);
            ApplyUsageWindowHeight();
            ApplyInfoSectionMode();   // recompute panel visibility (hide if both off) + re-render
        }

        /// <summary>
        /// The info panel (InfoSectionRow) is Auto-sized to whichever chart panes are shown, so we
        /// simply snap the window to the measured content: it grows for the taller usage / DNS panes
        /// and collapses back when a pane is turned off, with no gap left behind. (Replaces the old
        /// fixed-delta heuristic, which couldn't match the real pane heights and left dead space.)
        /// </summary>
        private void ApplyUsageWindowHeight()
        {
            if (WindowState != WindowState.Normal) return;
            QueueWindowSizeSync(true);
        }

        private void SetNavButtonsVisible(bool visible)
        {
            var v = visible ? Visibility.Visible : Visibility.Collapsed;
            // NavGroup wraps the label, the ◀▶ buttons and their trailing separator, so the
            // separator hides with the nav in usage mode.
            if (NavGroup != null) NavGroup.Visibility = v;
            if (ChartPrevBtn  != null) ChartPrevBtn.Visibility  = v;
            if (ChartNextBtn  != null) ChartNextBtn.Visibility  = v;
            if (ChartNavLabel != null) ChartNavLabel.Visibility = v;
        }

        // Hover for the data-usage chart: highlight the bucket column and show a
        // per-tunnel breakdown for that hour/day.
        private void UsageHover(System.Windows.Input.MouseEventArgs e,
            System.Windows.Controls.Canvas TimelineCanvas, System.Windows.Controls.Canvas ChartOverlayCanvas)
        {
            ChartOverlayCanvas.Children.Clear();
            double W = TimelineCanvas.ActualWidth;
            double H = TimelineCanvas.ActualHeight;
            if (W < 4 || _usageBuckets.Count == 0) return;

            var    pos   = e.GetPosition(TimelineCanvas);
            int    count = _usageBuckets.Count;
            double slot  = W / count;
            int    idx   = Math.Clamp((int)(Math.Clamp(pos.X, 0, W) / slot), 0, count - 1);
            var    b     = _usageBuckets[idx];

            // Column highlight
            var hi = new System.Windows.Shapes.Rectangle
            {
                Width = slot, Height = Math.Max(0, H - 18),
                Fill = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(28, 255, 255, 255)),
            };
            System.Windows.Controls.Canvas.SetLeft(hi, idx * slot);
            System.Windows.Controls.Canvas.SetTop(hi, 0);
            ChartOverlayCanvas.Children.Add(hi);

            // Full tooltip at this bucket's midpoint: tunnels + WiFi + DNS + data usage.
            var tipStack = BuildHoverTip(b.Start + TimeSpan.FromTicks((b.End - b.Start).Ticks / 2), W);
            if (tipStack == null) return;

            var tipBorder = new Border
            {
                Background      = (System.Windows.Media.Brush)FindResource("CardBg"),
                BorderBrush     = (System.Windows.Media.Brush)FindResource("BorderColor"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                Child           = tipStack,
            };
            tipBorder.Measure(new Size(600, 400));
            double bW = tipBorder.DesiredSize.Width, bH = tipBorder.DesiredSize.Height;
            double overlayW = ChartOverlayCanvas.ActualWidth, overlayH = ChartOverlayCanvas.ActualHeight;
            double xPos = idx * slot + slot + 8;
            if (xPos + bW > overlayW) xPos = idx * slot - bW - 8;
            xPos = Math.Clamp(xPos, 0, Math.Max(0, overlayW - bW));
            double yPos = Math.Clamp(pos.Y + 6, 0, Math.Max(0, overlayH - bH - 2));
            System.Windows.Controls.Canvas.SetLeft(tipBorder, xPos);
            System.Windows.Controls.Canvas.SetTop(tipBorder, yPos);
            ChartOverlayCanvas.Children.Add(tipBorder);
        }

        private void TimelineCanvas_MouseMove(object sender,
            System.Windows.Input.MouseEventArgs e)
        {
            // The timeline canvas only ever shows the timeline now; the data-usage pane has its
            // own canvas + hover (UsageCanvas_MouseMove).
            if (_navIndex >= 0)
            {
                _navIndex = -1;
                UpdateNavLabel(-1, GetNavEntries().Count);
            }
            ChartOverlayCanvas.Children.Clear();

            double W = TimelineCanvas.ActualWidth;
            double H = TimelineCanvas.ActualHeight;
            if (W < 4) return;

            var    pos = e.GetPosition(TimelineCanvas);
            double mX  = Math.Clamp(pos.X, 0, W);

            var now    = DateTime.Now;
            var span   = ConfigSvc.Config.InfoTimeRangeDays == 31 ? TimeSpan.FromDays(31) : ConfigSvc.Config.InfoTimeRangeDays == 7 ? TimeSpan.FromDays(7) : TimeSpan.FromHours(24);
            var start  = now - span;
            var hoverT = start + TimeSpan.FromSeconds(mX / W * span.TotalSeconds);

            // Crosshair through the bar area (stop before the axis labels)
            const double axisH = 14;
            ChartOverlayCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = mX, Y1 = 0,
                X2 = mX, Y2 = Math.Max(0, H - axisH),
                Stroke = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(120, 255, 255, 255)),
                StrokeThickness = 1,
                StrokeDashArray = new System.Windows.Media.DoubleCollection { 2, 2 },
            });

            // Full tooltip: tunnels + WiFi + DNS + data usage active at this time.
            var tipStack = BuildHoverTip(hoverT, W);
            if (tipStack == null) return;   // nothing at this X - only the crosshair

            // Build and position tooltip
            var tipBorder = new Border
            {
                Background      = (System.Windows.Media.Brush)FindResource("CardBg"),
                BorderBrush     = (System.Windows.Media.Brush)FindResource("BorderColor"),
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(4),
                Child           = tipStack,
            };
            tipBorder.Measure(new Size(600, 400));
            double bW = tipBorder.DesiredSize.Width;
            double bH = tipBorder.DesiredSize.Height;

            double overlayW = ChartOverlayCanvas.ActualWidth;
            double overlayH = ChartOverlayCanvas.ActualHeight;
            double xPos = mX + 12;
            if (xPos + bW > overlayW) xPos = mX - bW - 8;
            xPos = Math.Clamp(xPos, 0, Math.Max(0, overlayW - bW));

            double yPos = pos.Y + 6;
            if (yPos + bH > overlayH) yPos = Math.Max(0, overlayH - bH - 2);

            System.Windows.Controls.Canvas.SetLeft(tipBorder, xPos);
            System.Windows.Controls.Canvas.SetTop(tipBorder, yPos);
            ChartOverlayCanvas.Children.Add(tipBorder);
        }

        private void TimelineCanvas_MouseLeave(object sender,
            System.Windows.Input.MouseEventArgs e)
        {
            // Don't clear if a nav selection is pinned
            if (_navIndex >= 0) return;
            ChartOverlayCanvas.Children.Clear();
        }

        // ── Data-usage pane canvas (its own surface so it can stack under the timeline) ──
        private void UsageCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RefreshInfoSection();

        private void UsageCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (UsageMode) UsageHover(e, UsageCanvas, UsageOverlayCanvas);
        }

        private void UsageCanvas_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
            => UsageOverlayCanvas?.Children.Clear();

        // ── WiFi helpers ──────────────────────────────────────────────────────

        /// <summary>Returns the WiFi entry whose session contains <paramref name="t"/> (local time).</summary>
        private Models.WifiHistoryEntry? GetSsidAt(DateTime t)
        {
            // History is stored in UTC; hoverT is local - align by converting to UTC.
            var tUtc = t.Kind == DateTimeKind.Utc ? t : t.ToUniversalTime();
            return HistorySvc.SsidEntries.FirstOrDefault(e =>
                e.ConnectedAt <= tUtc &&
                (e.DisconnectedAt == null || e.DisconnectedAt.Value >= tUtc));
        }

        /// <summary>
        /// Appends a WiFi/SSID row to <paramref name="tipStack"/> when an SSID
        /// was active at <paramref name="t"/>. Returns true if a row was added.
        /// </summary>
        private bool AddWifiRow(StackPanel tipStack, DateTime t, bool addSeparator = true)
        {
            if (!ConfigSvc.Config.StoreWifiHistory) return false;
            var entry = GetSsidAt(t);
            if (entry == null) return false;

            if (addSeparator && tipStack.Children.Count > 1)
            {
                tipStack.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Height = 1,
                    Fill   = (System.Windows.Media.Brush)FindResource("BorderColor"),
                    Margin = new Thickness(0, 4, 0, 4),
                });
            }

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };

            // WiFi icon dot (steel-blue tint)
            row.Children.Add(new TextBlock
            {
                Text              = NetworkIdentity.KindIcon(entry.Kind),
                FontSize          = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Margin            = new Thickness(0, 0, 4, 0),
            });

            // Build label
            var connLocal = entry.ConnectedAt.ToLocalTime();
            string openTag = (entry.IsWired || entry.IsMobile ? "  · " + Lang.T(NetworkIdentity.KindLangKey(entry.Kind)) : "")
                           + (entry.IsOpen ? "  ⚠ " + Lang.T("ChartOpenTag") : "");
            string text;
            if (entry.DisconnectedAt == null)
            {
                text = $"{entry.Ssid}{openTag}   {Lang.T("ChartSince", connLocal.ToString("HH:mm"))}";
            }
            else
            {
                var discLocal = entry.DisconnectedAt.Value.ToLocalTime();
                var dur = entry.DisconnectedAt.Value - entry.ConnectedAt;
                string durStr = dur.TotalMinutes < 60
                    ? $"{(int)dur.TotalMinutes}m"
                    : $"{(int)dur.TotalHours}h {dur.Minutes:D2}m";
                text = $"{entry.Ssid}{openTag}   {connLocal:HH:mm}–{discLocal:HH:mm} ({durStr})";
            }

            row.Children.Add(new TextBlock
            {
                Text              = text,
                FontSize          = 9,
                Foreground        = (System.Windows.Media.Brush)FindResource("TextMuted"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            tipStack.Children.Add(row);
            return true;
        }

        private Models.DnsHistoryEntry? GetDnsAt(DateTime t)
        {
            var tUtc = t.Kind == DateTimeKind.Utc ? t : t.ToUniversalTime();
            return HistorySvc.DnsEntries.LastOrDefault(e =>
                !string.IsNullOrEmpty(e.Name) &&
                e.ConnectedAt <= tUtc &&
                (e.DisconnectedAt == null || e.DisconnectedAt.Value >= tUtc));
        }

        /// <summary>
        /// Appends a DNS row to <paramref name="tipStack"/> naming the DNS profile /
        /// resolver active at <paramref name="t"/>. Returns true if a row was added.
        /// </summary>
        private bool AddDnsRow(StackPanel tipStack, DateTime t, bool addSeparator = true)
        {
            if (!ConfigSvc.Config.StoreDnsHistory) return false;
            var entry = GetDnsAt(t);
            if (entry == null) return false;

            if (addSeparator && tipStack.Children.Count > 1)
            {
                tipStack.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Height = 1,
                    Fill   = (System.Windows.Media.Brush)FindResource("BorderColor"),
                    Margin = new Thickness(0, 4, 0, 4),
                });
            }

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
            row.Children.Add(new TextBlock
            {
                Text              = "🌐",
                FontSize          = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Margin            = new Thickness(0, 0, 4, 0),
            });

            var connLocal = entry.ConnectedAt.ToLocalTime();
            string text;
            if (entry.DisconnectedAt == null)
            {
                text = $"{entry.Name}   {Lang.T("ChartSince", connLocal.ToString("HH:mm"))}";
            }
            else
            {
                var discLocal = entry.DisconnectedAt.Value.ToLocalTime();
                var dur = entry.DisconnectedAt.Value - entry.ConnectedAt;
                string durStr = dur.TotalMinutes < 60
                    ? $"{(int)dur.TotalMinutes}m"
                    : $"{(int)dur.TotalHours}h {dur.Minutes:D2}m";
                text = $"{entry.Name}   {connLocal:HH:mm}–{discLocal:HH:mm} ({durStr})";
            }

            row.Children.Add(new TextBlock
            {
                Text              = text,
                FontSize          = 9,
                Foreground        = (System.Windows.Media.Brush)FindResource("TextMuted"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            tipStack.Children.Add(row);
            return true;
        }

        // ── Unified hover tooltip (shared by every info pane) ─────────────────
        // Builds one tip with the time header plus every datapoint active at hoverT - tunnels,
        // WiFi SSID, DNS profile/resolver, and data usage - so hovering ANY pane shows them all.
        // Returns null when there is nothing beyond the header. Works from history on demand, so it
        // doesn't depend on which pane's cache happens to be populated.
        private StackPanel? BuildHoverTip(DateTime hoverT, double W)
        {
            var now  = DateTime.Now;
            var span = ConfigSvc.Config.InfoTimeRangeDays == 31 ? TimeSpan.FromDays(31)
                     : ConfigSvc.Config.InfoTimeRangeDays == 7  ? TimeSpan.FromDays(7)
                     : TimeSpan.FromHours(24);
            bool isNearNow = W > 4 && (now - hoverT).TotalSeconds < span.TotalSeconds / W * 4;

            var tip = new StackPanel { Margin = new Thickness(8, 6, 8, 6) };
            tip.Children.Add(new TextBlock
            {
                Text = ConfigSvc.Config.InfoTimeRangeDays >= 7 ? hoverT.ToString("ddd dd MMM  HH:mm", Lang.Culture) : hoverT.ToString("HH:mm"),
                FontSize = 9, FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary"),
                Margin = new Thickness(0, 0, 0, 4),
            });

            AddTunnelRows(tip, hoverT, isNearNow);
            AddWifiRow(tip, hoverT);
            AddDnsRow(tip, hoverT);
            AddUsageRows(tip, hoverT);

            return tip.Children.Count > 1 ? tip : null;
        }

        /// <summary>Appends a row per tunnel whose session spans <paramref name="hoverT"/> (plus any
        /// live-active tunnel not yet in history). Pulled from history on demand so it works from any
        /// pane, not just the timeline.</summary>
        private void AddTunnelRows(StackPanel tip, DateTime hoverT, bool isNearNow)
        {
            var now = DateTime.Now;
            var sessions = HistorySvc.Entries
                .Where(e => e.ConnectedAt <= hoverT && (e.DisconnectedAt ?? now) >= hoverT)
                .GroupBy(e => e.TunnelName, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: g.Key, S: g.OrderByDescending(e => e.ConnectedAt).First()))
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, s) in sessions)
            {
                if (_hiddenChartTunnels.Contains(name)) continue;
                AddTunnelRow(tip, name, s.ConnectedAt, s.DisconnectedAt, s.SessionRxBytes, s.SessionTxBytes, isNearNow);
                shown.Add(name);
            }

            // Live-active tunnels missing from history (e.g. history capture off, or session not yet
            // written) - show them when hovering near "now".
            if (isNearNow)
                foreach (var t in _vm.TunnelList.Where(t => t.IsActive && !shown.Contains(t.Name)))
                    AddTunnelRow(tip, t.Name, t.ConnectedAt ?? DateTime.UtcNow, null, 0, 0, true);
        }

        private void AddTunnelRow(StackPanel tip, string name, DateTime connectedAt,
            DateTime? disconnectedAt, long rx, long tx, bool isNearNow)
        {
            var col = TimelinePaletteColor(ColorIndexFor(_chartColorIndex, name), wifi: false);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
            row.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Width = 7, Height = 7, RadiusX = 1, RadiusY = 1,
                Fill = new System.Windows.Media.SolidColorBrush(col),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
            });

            string info;
            if (disconnectedAt == null)
            {
                if (isNearNow && _prevStats.TryGetValue(name, out var lv))
                    info = $"{name}   {Lang.T("ChartActive")}   ↑ {FormatInfoBytes(lv.tx)}/s   ↓ {FormatInfoBytes(lv.rx)}/s";
                else
                    info = $"{name}   {Lang.T("ChartActiveSince", connectedAt.ToLocalTime().ToString("HH:mm"))}";
            }
            else
            {
                var dur = disconnectedAt.Value - connectedAt;
                string durStr = dur.TotalMinutes < 60 ? $"{(int)dur.TotalMinutes}m"
                              : $"{(int)dur.TotalHours}h {dur.Minutes:D2}m";
                string bw = (rx > 0 || tx > 0) ? $"   ↑ {FormatInfoBytes(tx)}   ↓ {FormatInfoBytes(rx)}" : "";
                info = $"{name}   {connectedAt.ToLocalTime():HH:mm}–{disconnectedAt.Value.ToLocalTime():HH:mm} ({durStr}){bw}";
            }

            row.Children.Add(new TextBlock
            {
                Text = info, FontSize = 9,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMuted"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            tip.Children.Add(row);
        }

        /// <summary>Appends a data-usage section: per-tunnel bytes in the time bucket that contains
        /// <paramref name="hoverT"/> (hourly for 24h, daily for 7d/31d), plus a total.</summary>
        private void AddUsageRows(StackPanel tip, DateTime hoverT)
        {
            if (!ConfigSvc.Config.StoreConnectionHistory) return;

            var hUtc = hoverT.Kind == DateTimeKind.Utc ? hoverT : hoverT.ToUniversalTime();
            DateTime bStart, bEnd; string label;
            if (ConfigSvc.Config.InfoTimeRangeDays == 1)
            {
                bStart = new DateTime(hUtc.Year, hUtc.Month, hUtc.Day, hUtc.Hour, 0, 0, DateTimeKind.Utc);
                bEnd = bStart.AddHours(1); label = Lang.T("ChartUsageHour");
            }
            else
            {
                bStart = new DateTime(hUtc.Year, hUtc.Month, hUtc.Day, 0, 0, 0, DateTimeKind.Utc);
                bEnd = bStart.AddDays(1); label = Lang.T("ChartUsageDay");
            }
            bool current = bEnd > DateTime.UtcNow;

            var rows = new List<(string name, long bytes)>();
            long total = 0;
            foreach (var name in HistorySvc.Entries.Select(e => e.TunnelName)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_hiddenChartTunnels.Contains(name)) continue;
                var (rx, tx) = HistorySvc.GetUsageInRange(name, bStart, bEnd);
                long b = rx + tx;
                if (current)
                {
                    var vm = _vm.TunnelList.FirstOrDefault(v =>
                        v.IsActive && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (vm != null) b += vm.SessionBytes;
                }
                if (b > 0) { rows.Add((name, b)); total += b; }
            }
            if (rows.Count == 0) return;

            if (tip.Children.Count > 1)
                tip.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Height = 1, Fill = (System.Windows.Media.Brush)FindResource("BorderColor"),
                    Margin = new Thickness(0, 4, 0, 4),
                });

            tip.Children.Add(new TextBlock
            {
                Text = $"▤ {label}", FontSize = 9, FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary"),
                Margin = new Thickness(0, 0, 0, 2),
            });
            foreach (var (name, bytes) in rows.OrderByDescending(r => r.bytes))
            {
                var r2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
                r2.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 7, Height = 7, RadiusX = 1, RadiusY = 1,
                    Fill = new System.Windows.Media.SolidColorBrush(
                        TimelinePaletteColor(ColorIndexFor(_chartColorIndex, name), wifi: false)),
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
                });
                r2.Children.Add(new TextBlock
                {
                    Text = $"{name}   {FormatInfoBytes(bytes)}", FontSize = 9,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextMuted"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                tip.Children.Add(r2);
            }
            if (rows.Count > 1)
                tip.Children.Add(new TextBlock
                {
                    Text = $"{Lang.T("ChartTotal")}   {FormatInfoBytes(total)}", FontSize = 9, FontWeight = FontWeights.SemiBold,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary"),
                    Margin = new Thickness(0, 2, 0, 0),
                });
        }

        // ── Session navigation (◀ ▶ buttons) ────────────────────────────────

        private List<(string Name, Models.ConnectionHistoryEntry Entry)> GetNavEntries()
        {
            var now   = DateTime.Now;
            var span  = ConfigSvc.Config.InfoTimeRangeDays == 31 ? TimeSpan.FromDays(31)
                      : ConfigSvc.Config.InfoTimeRangeDays == 7  ? TimeSpan.FromDays(7)
                      : TimeSpan.FromHours(24);
            var start = now - span;

            return _chartData
                .Where(kv => !_hiddenChartTunnels.Contains(kv.Key))
                .SelectMany(kv => kv.Value.Entries.Select(e => (kv.Key, e)))
                .Where(t => t.e.ConnectedAt >= start || (t.e.DisconnectedAt ?? now) >= start)
                .OrderBy(t => t.e.ConnectedAt)
                .ToList();
        }

        private void UpdateNavLabel(int index, int total)
        {
            if (ChartNavLabel == null) return;
            ChartNavLabel.Text = index < 0 ? total.ToString() : $"{index + 1}/{total}";
        }

        private void ChartPrev_Click(object sender, RoutedEventArgs e)
        {
            var entries = GetNavEntries();
            if (entries.Count == 0) return;
            _navIndex = _navIndex <= 0 ? entries.Count - 1 : _navIndex - 1;
            UpdateNavLabel(_navIndex, entries.Count);
            ShowNavTooltip(entries[_navIndex].Name, entries[_navIndex].Entry);
        }

        private void ChartNext_Click(object sender, RoutedEventArgs e)
        {
            var entries = GetNavEntries();
            if (entries.Count == 0) return;
            _navIndex = _navIndex < 0 || _navIndex >= entries.Count - 1 ? 0 : _navIndex + 1;
            UpdateNavLabel(_navIndex, entries.Count);
            ShowNavTooltip(entries[_navIndex].Name, entries[_navIndex].Entry);
        }

        private void ShowNavTooltip(string name, Models.ConnectionHistoryEntry entry)
        {
            ChartOverlayCanvas.Children.Clear();

            double W = TimelineCanvas.ActualWidth;
            double H = TimelineCanvas.ActualHeight;
            if (W < 4) return;

            var now   = DateTime.Now;
            var span  = ConfigSvc.Config.InfoTimeRangeDays == 31 ? TimeSpan.FromDays(31)
                      : ConfigSvc.Config.InfoTimeRangeDays == 7  ? TimeSpan.FromDays(7)
                      : TimeSpan.FromHours(24);
            var start = now - span;

            // Centre the crosshair on the session's midpoint (clamped to window)
            var segStart = entry.ConnectedAt < start ? start : entry.ConnectedAt;
            var segEnd   = entry.DisconnectedAt.HasValue
                ? (entry.DisconnectedAt.Value > now ? now : entry.DisconnectedAt.Value)
                : now;
            double x1 = Math.Clamp((segStart - start).TotalSeconds / span.TotalSeconds * W, 0, W);
            double x2 = Math.Clamp((segEnd   - start).TotalSeconds / span.TotalSeconds * W, 0, W);
            double mX  = (x1 + x2) / 2.0;

            const double axisH = 20;
            // Crosshair
            ChartOverlayCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = mX, Y1 = 0,
                X2 = mX, Y2 = Math.Max(0, H - axisH),
                Stroke = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(180, 255, 255, 255)),
                StrokeThickness = 1,
                StrokeDashArray = new System.Windows.Media.DoubleCollection { 2, 2 },
            });
            // Highlight bar span
            if (x2 > x1)
            {
                ChartOverlayCanvas.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width  = x2 - x1,
                    Height = Math.Max(0, H - axisH),
                    Fill   = new System.Windows.Media.SolidColorBrush(
                                 System.Windows.Media.Color.FromArgb(30, 255, 255, 255)),
                });
                System.Windows.Controls.Canvas.SetLeft(
                    (System.Windows.UIElement)ChartOverlayCanvas.Children[ChartOverlayCanvas.Children.Count - 1], x1);
            }

            // Tooltip
            var tipStack = new StackPanel { Margin = new Thickness(8, 6, 8, 6) };

            // Time header
            var hoverT = (segStart + TimeSpan.FromSeconds((segEnd - segStart).TotalSeconds / 2));
            string timeLabel = ConfigSvc.Config.InfoTimeRangeDays >= 7
                ? hoverT.ToString("ddd dd MMM  HH:mm", Lang.Culture)
                : hoverT.ToString("HH:mm");
            tipStack.Children.Add(new TextBlock
            {
                Text       = timeLabel,
                FontSize   = 9,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary"),
                Margin     = new Thickness(0, 0, 0, 4),
            });

            if (_chartColors.TryGetValue(name, out var col))
            {
                var rowStack = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
                rowStack.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 7, Height = 7, RadiusX = 1, RadiusY = 1,
                    Fill = new System.Windows.Media.SolidColorBrush(col),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4, 0),
                });

                string info;
                if (entry.DisconnectedAt == null)
                {
                    info = $"{name}   {Lang.T("ChartActiveSince", entry.ConnectedAt.ToLocalTime().ToString("HH:mm"))}";
                }
                else
                {
                    var dur = entry.DisconnectedAt.Value - entry.ConnectedAt;
                    string durStr = dur.TotalMinutes < 60
                        ? $"{(int)dur.TotalMinutes}m"
                        : $"{(int)dur.TotalHours}h {dur.Minutes:D2}m";
                    string bw = (entry.SessionRxBytes > 0 || entry.SessionTxBytes > 0)
                        ? $"   ↑ {FormatInfoBytes(entry.SessionTxBytes)}   ↓ {FormatInfoBytes(entry.SessionRxBytes)}"
                        : "";
                    info = $"{name}   {entry.ConnectedAt.ToLocalTime():HH:mm}–{entry.DisconnectedAt.Value.ToLocalTime():HH:mm} ({durStr}){bw}";
                }

                rowStack.Children.Add(new TextBlock
                {
                    Text = info, FontSize = 9,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextMuted"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                tipStack.Children.Add(rowStack);
            }

            // WiFi row at the session's midpoint time (hoverT is UTC-based here)
            AddWifiRow(tipStack, hoverT);
            AddDnsRow(tipStack, hoverT);

            var tipBorder = new Border
            {
                Background      = (System.Windows.Media.Brush)FindResource("CardBg"),
                BorderBrush     = (System.Windows.Media.Brush)FindResource("BorderColor"),
                BorderThickness = new Thickness(1),
                CornerRadius    = new CornerRadius(4),
                Child           = tipStack,
            };
            tipBorder.Measure(new Size(600, 400));
            double bW = tipBorder.DesiredSize.Width;
            double bH = tipBorder.DesiredSize.Height;

            double overlayW = ChartOverlayCanvas.ActualWidth;
            double overlayH = ChartOverlayCanvas.ActualHeight;
            double xPos = mX + 12;
            if (xPos + bW > overlayW) xPos = mX - bW - 8;
            xPos = Math.Clamp(xPos, 0, Math.Max(0, overlayW - bW));
            double yPos = Math.Max(0, overlayH / 2 - bH / 2);

            System.Windows.Controls.Canvas.SetLeft(tipBorder, xPos);
            System.Windows.Controls.Canvas.SetTop(tipBorder, yPos);
            ChartOverlayCanvas.Children.Add(tipBorder);
        }

        // ── Column resize ─────────────────────────────────────────────────────

        private System.Windows.Threading.DispatcherTimer? _colSaveTimer;
        private bool _colInitDone;
        private bool _rulesColShown = true;   // Rules column of the tunnel + DNS lists shown
        private bool _wifTunnelCol = true;   // WiFi-rules Tunnel column shown (tunnels feature on)
        private bool _wifDnsCol    = true;   // WiFi-rules DNS column shown (DNS feature on)

        /// <summary>Show/hide the WiFi-rules Tunnel (col 4) and DNS (col 5) columns from the feature
        /// flags - a disabled feature drops its column (header button, splitter, and the cell width).</summary>
        private void ApplyWifiColVisibility()
        {
            _wifTunnelCol = ConfigSvc.Config.EnableTunnels;
            _wifDnsCol    = ConfigSvc.Config.EnableDns;

            var tunVis = _wifTunnelCol ? Visibility.Visible : Visibility.Collapsed;
            var dnsVis = _wifDnsCol    ? Visibility.Visible : Visibility.Collapsed;
            if (WifTunnelHeaderBtn != null) WifTunnelHeaderBtn.Visibility = tunVis;
            if (WifTunnelSplitter  != null) WifTunnelSplitter.Visibility  = tunVis;
            if (WifDnsHeaderBtn    != null) WifDnsHeaderBtn.Visibility     = dnsVis;
            // With the Tunnel column hidden the DNS splitter has a zero-width neighbour and does nothing:
            // the thumb (Action <-> DNS) takes over.
            bool dnsViaThumb = _wifDnsCol && !_wifTunnelCol;
            if (WifDnsSplitter     != null) WifDnsSplitter.Visibility      = _wifDnsCol && !dnsViaThumb ? Visibility.Visible : Visibility.Collapsed;
            if (WifDnsThumb        != null) WifDnsThumb.Visibility         = dnsViaThumb ? Visibility.Visible : Visibility.Collapsed;

            if (!_colInitDone) return;   // widths get set by InitColumnWidths, which re-calls this

            if (!_wifTunnelCol) { WifColDef4.MinWidth = 0; WifColDef4.Width = new GridLength(0); _vm.WifCol4W = 0; }
            else if (WifColDef4.Width.Value == 0) WifColDef4.Width = new GridLength(2, GridUnitType.Star);
            if (!_wifDnsCol)    { WifColDef5.MinWidth = 0; WifColDef5.Width = new GridLength(0); _vm.WifCol5W = 0; }
            else if (WifColDef5.Width.Value == 0) WifColDef5.Width = new GridLength(2, GridUnitType.Star);
            ApplyColumnLayouts();
        }

        private void InitColumnWidths()
        {
            var cfg = ConfigSvc.Config;

            // 4.5.0 changed the tunnel (Name widest) and DNS (Server column removed) defaults:
            // drop widths saved under the old layout once so the new proportions apply.
            if (cfg.ColumnLayoutVersion < 1)
            {
                cfg.TunColNameW = cfg.TunColStatusW = cfg.TunColRulesW = cfg.TunColActionW = 0;
                cfg.DnsColNameW = cfg.DnsColTypeW = cfg.DnsColServerW = cfg.DnsColRulesW = cfg.DnsColEnableW = 0;
                cfg.ColumnLayoutVersion = 1;
                ConfigSvc.Save();
            }

            // Discard saved tunnel widths that look wrong (Rules > 100px = auto-saved star proportion)
            if (cfg.TunColRulesW > 100)
            {
                cfg.TunColNameW = cfg.TunColStatusW = cfg.TunColRulesW = cfg.TunColActionW = 0;
                ConfigSvc.Save();
            }

            // (The old per-column PIXEL widths TunCol*W / WifiCol*W / DnsCol*W are no longer applied: column
            //  widths are stored as shares per list and layout mode in AppConfig.ColumnLayouts, see
            //  ApplyColumnLayouts. The old fields stay in the config for downgrade compatibility only.)
            if (cfg.TunStatusInnerW >= 90 && cfg.TunStatusInnerW <= 240) _vm.TunStatusW = cfg.TunStatusInnerW;
            _colInitDone = true;
            ApplyWifiColVisibility();   // apply feature-based column drops now that widths are live
            ApplyRulesColumnLayout();
            ApplyColumnLayouts();
            _vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.RulesColumnVisibility)) ApplyRulesColumnLayout();
            };
        }

        private void TunnelColGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double total = e.NewSize.Width;
            double min   = Math.Floor(total * 0.10);
            TunColDef0.MinWidth = min; TunColDef1.MinWidth = min;
            TunColDef2.MinWidth = _rulesColShown ? min : 0; TunColDef3.MinWidth = min;
            // MaxWidth: no column can grow past total minus the other columns' minimums
            TunColDef0.MaxWidth = total - min - min - min;
            TunColDef1.MaxWidth = total - min - min - min;
            TunColDef2.MaxWidth = _rulesColShown ? total - min - min - min : 0;
            TunColDef3.MaxWidth = total - min - min - min;
            if (TunColDef0.ActualWidth > 0)
            {
                if (TunColDef0.ActualWidth < min) TunColDef0.Width = new GridLength(min);
                if (TunColDef1.ActualWidth < min) TunColDef1.Width = new GridLength(min);
                if (_rulesColShown && TunColDef2.ActualWidth < min) TunColDef2.Width = new GridLength(min);
                if (TunColDef3.ActualWidth < min) TunColDef3.Width = new GridLength(min);
            }
        }

        private void WifiColGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double total  = e.NewSize.Width;
            double min    = Math.Floor(total * 0.08);   // up to 6 columns → smaller share each
            double tunMin = _wifTunnelCol ? min : 0;
            double dnsMin = _wifDnsCol    ? min : 0;
            WifColDef0.MinWidth = min; WifColDef1.MinWidth = min; WifColDef2.MinWidth = min;
            WifColDef3.MinWidth = 30;  WifColDef4.MinWidth = tunMin; WifColDef5.MinWidth = dnsMin;
            double reserved = min + min + min + 30 + tunMin + dnsMin;   // sum of every column's minimum
            WifColDef0.MaxWidth = total - (reserved - min);
            WifColDef1.MaxWidth = total - (reserved - min);
            WifColDef2.MaxWidth = total - (reserved - min);
            if (_wifTunnelCol) WifColDef4.MaxWidth = total - (reserved - tunMin);
            if (_wifDnsCol)    WifColDef5.MaxWidth = total - (reserved - dnsMin);
            if (WifColDef0.ActualWidth > 0)
            {
                if (WifColDef0.ActualWidth < min) WifColDef0.Width = new GridLength(min);
                if (WifColDef1.ActualWidth < min) WifColDef1.Width = new GridLength(min);
                if (WifColDef2.ActualWidth < min) WifColDef2.Width = new GridLength(min);
                if (_wifTunnelCol && WifColDef4.ActualWidth < min) WifColDef4.Width = new GridLength(min);
                if (_wifDnsCol && WifColDef5.ActualWidth < min) WifColDef5.Width = new GridLength(min);
            }
        }

        private void DnsColGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double total = e.NewSize.Width;
            // Name (0) is the sole flexible star column; Type (1)/Rules (3)/Hits (4)/Enable (5) fixed.
            // The Server column (2) is removed - pinned to zero width.
            DnsColDef0.MinWidth = 60; DnsColDef1.MinWidth = 50;
            DnsColDef2.MinWidth = 0; DnsColDef2.MaxWidth = 0; DnsColDef2.Width = new GridLength(0);
            DnsColDef3.MinWidth = _rulesColShown ? 40 : 0; DnsColDef4.MinWidth = 36; DnsColDef5.MinWidth = 60;
            if (!_rulesColShown) DnsColDef3.MaxWidth = 0;
            double reserved = 50 + (_rulesColShown ? 40 : 0) + 36 + 60;   // Type + Rules + Hits + Enable minimums
            DnsColDef0.MaxWidth = Math.Max(60, total - reserved);
            // A Name width saved from a wider window (or theme layout) must not push Type / Action out of a
            // narrower panel: when the fixed columns no longer fit beside it, Name goes back to flexible.
            double fixedW = DnsColDef1.Width.Value + (_rulesColShown ? DnsColDef3.Width.Value : 0) + DnsColDef4.Width.Value + DnsColDef5.MinWidth;
            if (!DnsColDef0.Width.IsStar && DnsColDef0.Width.Value + fixedW > total)
                DnsColDef0.Width = new GridLength(2.4, GridUnitType.Star);
            if (DnsColDef0.ActualWidth > 0 && DnsColDef0.ActualWidth < 60)
                DnsColDef0.Width = new GridLength(60);
        }

        // Reset star columns to proportional widths so they spread evenly.
        private void ResetTunnelColsToStars()
        {
            TunColDef0.Width = new GridLength(4,   GridUnitType.Star);   // Name - widest
            TunColDef1.Width = new GridLength(3,   GridUnitType.Star);
            // TunColDef2 stays fixed 50px
            TunColDef3.Width = new GridLength(1.5, GridUnitType.Star);
        }

        private void ResetWifiColsToStars()
        {
            WifColDef0.Width = new GridLength(3,   GridUnitType.Star);
            WifColDef1.Width = new GridLength(2,   GridUnitType.Star);
            WifColDef2.Width = new GridLength(1.5, GridUnitType.Star);
            // WifColDef3 stays fixed 40px
            WifColDef4.Width = new GridLength(2,   GridUnitType.Star);
            WifColDef5.Width = new GridLength(2,   GridUnitType.Star);
        }

        private void ResetDnsColsToStars()
        {
            DnsColDef0.Width = new GridLength(2.4, GridUnitType.Star);   // Name (sole star)
            // DnsColDef1 (Type) stays fixed 70px
            DnsColDef2.Width = new GridLength(0);                        // Server removed
            // DnsColDef3 (Rules) fixed 52px, DnsColDef4 (Hits) fixed 44px, DnsColDef5 (Enable) fixed 76px
        }

        // Fires continuously during layout; only act when widths have settled.
        private void TunnelColGrid_LayoutUpdated(object sender, EventArgs e)
        {
            if (!_colInitDone) return;
            double w0 = TunColDef0.ActualWidth, w1 = TunColDef1.ActualWidth,
                   w2 = TunColDef2.ActualWidth, w3 = TunColDef3.ActualWidth;
            if (w0 < 1) return;
            if (Math.Abs(w0 - _vm.TunCol0W) < 0.5 && Math.Abs(w1 - _vm.TunCol1W) < 0.5 &&
                Math.Abs(w2 - _vm.TunCol2W) < 0.5 && Math.Abs(w3 - _vm.TunCol3W) < 0.5) return;
            _vm.TunCol0W = Math.Max(TunColDef0.MinWidth, w0);
            _vm.TunCol1W = Math.Max(TunColDef1.MinWidth, w1);
            _vm.TunCol2W = Math.Max(TunColDef2.MinWidth, w2);
            _vm.TunCol3W = Math.Max(TunColDef3.MinWidth, w3);
        }

        private void WifiColGrid_LayoutUpdated(object sender, EventArgs e)
        {
            if (!_colInitDone) return;
            double w0 = WifColDef0.ActualWidth, w1 = WifColDef1.ActualWidth,
                   w2 = WifColDef2.ActualWidth, w3 = WifColDef3.ActualWidth,
                   w4 = WifColDef4.ActualWidth, w5 = WifColDef5.ActualWidth;
            if (w0 < 1) return;
            if (Math.Abs(w0 - _vm.WifCol0W) < 0.5 && Math.Abs(w1 - _vm.WifCol1W) < 0.5 &&
                Math.Abs(w2 - _vm.WifCol2W) < 0.5 && Math.Abs(w3 - _vm.WifCol3W) < 0.5 &&
                Math.Abs(w4 - _vm.WifCol4W) < 0.5 && Math.Abs(w5 - _vm.WifCol5W) < 0.5) return;
            _vm.WifCol0W = Math.Max(WifColDef0.MinWidth, w0);
            _vm.WifCol1W = Math.Max(WifColDef1.MinWidth, w1);
            _vm.WifCol2W = Math.Max(WifColDef2.MinWidth, w2);
            _vm.WifCol3W = Math.Max(WifColDef3.MinWidth, w3);
            _vm.WifCol4W = Math.Max(WifColDef4.MinWidth, w4);
            _vm.WifCol5W = Math.Max(WifColDef5.MinWidth, w5);
        }

        private void DnsColGrid_LayoutUpdated(object sender, EventArgs e)
        {
            if (!_colInitDone) return;
            double w0 = DnsColDef0.ActualWidth, w1 = DnsColDef1.ActualWidth, w2 = DnsColDef2.ActualWidth,
                   w3 = DnsColDef3.ActualWidth, w4 = DnsColDef4.ActualWidth, w5 = DnsColDef5.ActualWidth;
            if (w0 < 1) return;
            if (Math.Abs(w0 - _vm.DnsCol0W) < 0.5 && Math.Abs(w1 - _vm.DnsCol1W) < 0.5 &&
                Math.Abs(w2 - _vm.DnsCol2W) < 0.5 && Math.Abs(w3 - _vm.DnsCol3W) < 0.5 &&
                Math.Abs(w4 - _vm.DnsCol4W) < 0.5 && Math.Abs(w5 - _vm.DnsCol5W) < 0.5) return;
            _vm.DnsCol0W = Math.Max(DnsColDef0.MinWidth, w0);
            _vm.DnsCol1W = Math.Max(DnsColDef1.MinWidth, w1);
            _vm.DnsCol2W = Math.Max(DnsColDef2.MinWidth, w2);
            _vm.DnsCol3W = Math.Max(DnsColDef3.MinWidth, w3);
            _vm.DnsCol4W = Math.Max(DnsColDef4.MinWidth, w4);
            _vm.DnsCol5W = Math.Max(DnsColDef5.MinWidth, w5);
        }

        // Handle between Status and Data usage: moves where the bars start, in the header and every row.
        private void TunStatusThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
            => _vm.TunStatusW = Math.Clamp(_vm.TunStatusW + e.HorizontalChange, 90, 240);

        // Rules column hidden: the splitters next to the zero-width column can't move anything, so this
        // handle trades width directly between the Status/Data usage column and the Action column.
        private void TunActionThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
        {
            double w1 = TunColDef1.ActualWidth, w3 = TunColDef3.ActualWidth;
            double dx = Math.Clamp(e.HorizontalChange, TunColDef1.MinWidth - w1, w3 - TunColDef3.MinWidth);
            if (Math.Abs(dx) < 0.5) return;
            TunColDef1.Width = new GridLength(w1 + dx);
            TunColDef3.Width = new GridLength(w3 - dx);
        }

        private void WifDnsThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
            => TradeWidth(WifColDef2, WifColDef5, e.HorizontalChange);

        // DNS list: Type | Rules (or Type | Action while Rules is hidden) and Rules | Action.
        private void DnsTypeThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
            => TradeWidth(DnsColDef1, _rulesColShown ? DnsColDef3 : DnsColDef4, e.HorizontalChange);

        private void DnsRulesThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
            => TradeWidth(DnsColDef3, DnsColDef4, e.HorizontalChange);

        private void DnsHitsThumb_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
            => TradeWidth(DnsColDef4, DnsColDef5, e.HorizontalChange);

        /// <summary>Moves the boundary between two neighbouring columns by <paramref name="dx"/>: the left one
        /// grows by what the right one gives up, within both minimums (the total never changes).</summary>
        private static void TradeWidth(ColumnDefinition left, ColumnDefinition right, double dx)
        {
            double wl = left.ActualWidth, wr = right.ActualWidth;
            dx = Math.Clamp(dx, left.MinWidth - wl, wr - right.MinWidth);
            if (Math.Abs(dx) < 0.5) return;
            left.Width  = new GridLength(wl + dx);
            right.Width = new GridLength(wr - dx);
        }

        private void ColThumb_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            FinishColumnDrag();
        }

        // ColSplitter_MouseUp fires when a drag ends - immediate save (skip debounce).
        private void ColSplitter_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
            => FinishColumnDrag();

        private void ScheduleColSave()
        {
            if (_colSaveTimer == null)
            {
                _colSaveTimer = new System.Windows.Threading.DispatcherTimer
                    { Interval = TimeSpan.FromMilliseconds(600) };
                _colSaveTimer.Tick += (_, _) => { _colSaveTimer.Stop(); SaveColumnWidths(); };
            }
            _colSaveTimer.Stop();
            _colSaveTimer.Start();
        }

        private void SaveColumnWidths()
        {
            var cfg = ConfigSvc.Config;
            cfg.TunStatusInnerW = _vm.TunStatusW;
            foreach (var list in ColumnLists) SaveColumnLayout(list);
            ConfigSvc.Save();
        }

        // ── Column widths as shares, per list and layout mode ─────────────────
        // A list is in NARROW mode while it shares its row with another panel (WireGuard beside DNS,
        // DNS beside WireGuard, Automation beside the activity log) and in WIDE mode when it has the row
        // to itself. Each mode keeps its own shares (AppConfig.ColumnLayouts["tun.narrow"] etc.): a fraction
        // of the header width per column, hidden columns keeping their last share. They are applied as star
        // weights, so a resized window scales the columns proportionally and the two modes never overwrite
        // each other.
        private static readonly string[] ColumnLists = { "tun", "dns", "wif" };

        private ColumnDefinition[] ColDefs(string list) => list switch
        {
            "tun" => new[] { TunColDef0, TunColDef1, TunColDef2, TunColDef3 },
            "dns" => new[] { DnsColDef0, DnsColDef1, DnsColDef2, DnsColDef3, DnsColDef4, DnsColDef5 },
            _     => new[] { WifColDef0, WifColDef1, WifColDef2, WifColDef3, WifColDef4, WifColDef5 },
        };

        /// <summary>Columns that currently have no width (feature off / column hidden / removed).</summary>
        private bool[] ColHidden(string list) => list switch
        {
            "tun" => new[] { false, false, !_rulesColShown, false },
            "dns" => new[] { false, false, true, !_rulesColShown, false, false },
            _     => new[] { false, false, false, false, !_wifTunnelCol, !_wifDnsCol },
        };

        private string ColLayoutKey(string list)
        {
            var cfg = ConfigSvc.Config;
            bool narrow = list switch
            {
                "tun" => cfg.EnableDns && cfg.DnsSectionVisible && cfg.EnableTunnels && cfg.TunnelsSectionVisible,
                "dns" => cfg.EnableDns && cfg.DnsSectionVisible && cfg.EnableTunnels && cfg.TunnelsSectionVisible,
                _     => cfg.ActivityLogEnabled && _logPanelVisible && !cfg.ManualMode && cfg.ShowWifiRulesOnMainWindow,
            };
            return $"{list}.{(narrow ? "narrow" : "wide")}";
        }

        private const double HiddenColumnShare = 0.08;   // stand-in share for a column that was never visible

        /// <summary>Applies the saved shares of the current mode as star weights; with nothing saved the
        /// list falls back to the default proportions.</summary>
        private void ApplyColumnLayouts()
        {
            if (!_colInitDone) return;
            foreach (var list in ColumnLists)
            {
                var defs = ColDefs(list);
                var hidden = ColHidden(list);
                if (ConfigSvc.Config.ColumnLayouts.TryGetValue(ColLayoutKey(list), out var shares) && shares.Length == defs.Length)
                {
                    for (int i = 0; i < defs.Length; i++)
                        if (!hidden[i]) defs[i].Width = new GridLength(Math.Max(shares[i], 0.04), GridUnitType.Star);
                }
                else
                {
                    if (list == "tun") ResetTunnelColsToStars();
                    else if (list == "dns") ResetDnsColsToStars();
                    else ResetWifiColsToStars();
                }
            }
        }

        /// <summary>Stores the visible columns' current shares under the list's mode key.</summary>
        private void SaveColumnLayout(string list)
        {
            var defs = ColDefs(list);
            var hidden = ColHidden(list);
            double visibleSum = 0;
            for (int i = 0; i < defs.Length; i++) if (!hidden[i]) visibleSum += defs[i].ActualWidth;
            if (visibleSum < 50) return;   // not laid out yet (collapsed panel)

            var key = ColLayoutKey(list);
            ConfigSvc.Config.ColumnLayouts.TryGetValue(key, out var old);
            if (old == null || old.Length != defs.Length) old = null;

            double hiddenSum = 0;
            for (int i = 0; i < defs.Length; i++)
                if (hidden[i]) hiddenSum += old != null && old[i] > 0 ? old[i] : HiddenColumnShare;
            double visibleShare = Math.Max(0.2, 1 - hiddenSum);

            var arr = new double[defs.Length];
            for (int i = 0; i < defs.Length; i++)
                arr[i] = hidden[i]
                    ? (old != null && old[i] > 0 ? old[i] : HiddenColumnShare)
                    : Math.Round(defs[i].ActualWidth / visibleSum * visibleShare, 4);
            ConfigSvc.Config.ColumnLayouts[key] = arr;
        }

        /// <summary>After a drag the two traded columns hold pixel widths; save the shares, then turn every
        /// column back into a star weight so the list keeps scaling with the window.</summary>
        private void FinishColumnDrag()
        {
            _colSaveTimer?.Stop();
            SaveColumnWidths();
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(ApplyColumnLayouts));
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static string FormatInfoBytes(long bytes)
        {
            if (bytes < 1024)             return $"{bytes} B";
            if (bytes < 1024 * 1024)      return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
            return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        }
    }
}
