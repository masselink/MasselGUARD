using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MasselGUARD.Models
{
    /// <summary>
    /// Controls the info/statistics section displayed above the footer.
    /// </summary>
    public enum InfoSectionMode
    {
        /// <summary>Panel visible; session traffic stored in history.</summary>
        Show,
        /// <summary>Panel hidden; traffic data is still stored.</summary>
        Hide,
        /// <summary>Panel hidden; no traffic data is recorded.</summary>
        HideAndNoStore,
    }

    /// <summary>
    /// Root configuration object serialised to %APPDATA%\MasselGUARD\config.json.
    /// Pure data - no UI, no logic.
    /// </summary>
    public class AppConfig
    {
        /// <summary>Returns an independent deep copy via JSON round-trip.</summary>
        public AppConfig DeepClone()
        {
            var json = JsonSerializer.Serialize(this);
            return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
        }

        // ── Automation ───────────────────────────────────────────────────────
        public List<TunnelRule>  Rules       { get; set; } = new();
        public string DefaultAction          { get; set; } = "none";
        public string DefaultTunnel          { get; set; } = "";
        public string OpenWifiTunnel         { get; set; } = "";
        public bool   ManualMode             { get; set; } = false;

        // ── Trusted-network auto-protect ─────────────────────────────────────
        // The feature is driven entirely by a single "trusted"-kind TunnelRule in
        // <see cref="Rules"/>: its existence enables protection and it carries the tunnel
        // to bring up on an untrusted network. The only extra state is the safe-SSID list.
        /// <summary>SSIDs considered safe; protection stands down (disconnects) on these.</summary>
        public List<string> TrustedNetworks { get; set; } = new();

        // ── Tunnels ──────────────────────────────────────────────────────────
        public List<StoredTunnel>  Tunnels      { get; set; } = new();
        public List<TunnelGroup>   TunnelGroups { get; set; } = new()
        {
            new("Work"), new("Personal"), new("Travel")
        };
        /// <summary>Tab names that are hidden - includes "All", "Uncategorized", and custom group names.</summary>
        public System.Collections.Generic.HashSet<string> HiddenTabs { get; set; } = new();
        /// <summary>Which group tab is selected on startup. Empty = show All.</summary>
        public string  DefaultGroup          { get; set; } = "";
        public bool    AlwaysHideTunnelCount { get; set; } = false;
        public bool    HideEmptyGroups              { get; set; } = false;
        public bool    ShowWifiRulesOnMainWindow    { get; set; } = true;
        public bool    ShowTunnelRulesColumn        { get; set; } = true;
        public bool    ShowActivityLog              { get; set; } = true;
        public bool    StartWithWindows             { get; set; } = false;
        /// <summary>Start with the main window hidden in the tray (no window shown on launch).</summary>
        public bool    StartMinimized               { get; set; } = false;
        /// <summary>Name of the tunnel to connect automatically on startup ("" = none). A per-tunnel
        /// behaviour, like <see cref="OpenWifiTunnel"/>.</summary>
        public string  ConnectOnStartTunnel         { get; set; } = "";

        // ── App settings ─────────────────────────────────────────────────────
        public string  Language           { get; set; } = "en";
        public string  LogLevelSetting    { get; set; } = "normal";
        /// <summary>Clear the activity log on each start. Default true (the classic behaviour).
        /// When false, the log persists to a file across restarts (trimmed to <see cref="MaxLogSizeKB"/>).</summary>
        public bool    ClearLogOnStart    { get; set; } = true;
        /// <summary>Max size of the persisted log file in KB; oldest lines are dropped past it.
        /// 0 = unlimited.</summary>
        public int     MaxLogSizeKB       { get; set; } = 512;
        // Performance. The setters clamp, so a hand-edited config.json or an imported preset can't
        // spin the UI thread (0 s) or freeze the chart (hours).
        public const int ChartRefreshIdleMin = 5,   ChartRefreshIdleMax = 60,  ChartRefreshIdleDefault = 10;
        public const int ChartRefreshActiveMin = 1, ChartRefreshActiveMax = 10, ChartRefreshActiveDefault = 2;
        private int _chartRefreshIdleSec   = ChartRefreshIdleDefault;
        private int _chartRefreshActiveSec = ChartRefreshActiveDefault;
        /// <summary>Seconds between chart redraws while no tunnel is connected (5-60).</summary>
        public int     ChartRefreshIdleSec
        {
            get => _chartRefreshIdleSec;
            set => _chartRefreshIdleSec = Math.Clamp(value, ChartRefreshIdleMin, ChartRefreshIdleMax);
        }
        /// <summary>Seconds between chart redraws while a tunnel is connected (1-10).</summary>
        public int     ChartRefreshActiveSec
        {
            get => _chartRefreshActiveSec;
            set => _chartRefreshActiveSec = Math.Clamp(value, ChartRefreshActiveMin, ChartRefreshActiveMax);
        }
        /// <summary>Give memory back to Windows when the window is hidden to the tray (default on).</summary>
        public bool    TrimMemoryInTray   { get; set; } = true;
        public bool    ShowTrayPopupOnSwitch { get; set; } = true;
        public int     NotificationDurationSeconds { get; set; } = 5;
        public bool    SuppressPortableUpdatePrompt { get; set; } = false;
        /// <summary>"onstart" | "daily" | "weekly" | "monthly" | "never"</summary>
        public string  UpdateCheckFrequency { get; set; } = "weekly";
        /// <summary>Version string of the last run that completed the wizard. Used to detect upgrades.</summary>
        public string? LastRunVersion { get; set; } = null;

        // ── Feature modules ───────────────────────────────────────────────────
        // MasselGUARD's two top-level features can each be turned on/off (wizard + Settings),
        // so it can run as a full tunnel manager, a DNS-only resolver switcher, or both.
        // Both may be off (the main window then shows only whatever other sections are enabled).
        // Both default true → upgraders keep tunnels AND see the DNS section (DnsAutomationEnabled
        // still gates whether DNS automation actually runs). See docs/dev/Reference.md section 47.

        /// <summary>Show/run the WireGuard tunnel feature (tunnel list, connect, kill switch,
        /// auto-reconnect, split, caps, Mode, tunnel rules/timeline).</summary>
        public bool EnableTunnels { get; set; } = true;

        /// <summary>Show the DNS-automation feature (Settings section, rule DNS pickers, engine).
        /// <see cref="DnsAutomationEnabled"/> remains the runtime on/off within it.</summary>
        public bool EnableDns { get; set; } = true;

        /// <summary>Activity-log feature master. When false the app stops writing to the activity log
        /// (and the panel is hidden). When true the panel can still be individually hidden via
        /// <see cref="ShowActivityLog"/>. Set false by the top-bar toggle only when
        /// <see cref="LogToggleDisables"/> is on.</summary>
        public bool ActivityLogEnabled { get; set; } = true;

        /// <summary>Charts/history feature master. When false the app stops recording connection,
        /// WiFi and DNS history (and the charts panel is hidden). When true the panel can still be
        /// individually hidden via <see cref="ChartsSectionVisible"/>. Set false by the top-bar
        /// toggle only when <see cref="ChartsToggleDisables"/> is on.</summary>
        public bool ChartsEnabled { get; set; } = true;

        // ── Top-bar section toggles (Tunnels / DNS / Charts show-hide buttons) ──
        /// <summary>Current show/hide state of each main-window section, driven by the top-bar toggle
        /// buttons. Persisted so the layout is remembered across restarts.</summary>
        public bool TunnelsSectionVisible { get; set; } = true;
        public bool DnsSectionVisible     { get; set; } = true;
        public bool ChartsSectionVisible  { get; set; } = true;

        /// <summary>Top-bar toggle behaviour. false = hide only (the module keeps running, just the UI
        /// hides); true = hide AND disable the module (EnableTunnels/EnableDns) when toggled off.</summary>
        public bool TunnelToggleDisables { get; set; } = false;
        public bool DnsToggleDisables    { get; set; } = false;

        /// <summary>WiFi-rules top-bar toggle behaviour. false = hide only; true = also enable
        /// Manual mode (disable WiFi automation) when toggled off.</summary>
        public bool WifiToggleDisables { get; set; } = false;

        /// <summary>Activity-log / charts top-bar toggle behaviour. false = hide only (feature keeps
        /// working, panel hidden); true = disable the feature (stop writing the log / recording
        /// history) when toggled off.</summary>
        public bool LogToggleDisables    { get; set; } = false;
        public bool ChartsToggleDisables { get; set; } = false;

        /// <summary>Whether each top-bar toggle button is shown at all.</summary>
        public bool ShowTunnelToggleButton { get; set; } = true;
        public bool ShowDnsToggleButton    { get; set; } = true;
        public bool ShowWifiToggleButton   { get; set; } = true;
        public bool ShowChartsToggleButton { get; set; } = true;
        public bool ShowLogToggleButton    { get; set; } = true;

        // ── Font override ────────────────────────────────────────────────────
        /// <summary>When true the user-chosen font replaces the theme's own font.</summary>
        public bool   FontOverrideEnabled { get; set; } = false;
        /// <summary>Font family name. Empty string = use the Windows UI system font.</summary>
        public string FontOverrideFamily  { get; set; } = "";
        /// <summary>Base font size in points. 0 = use theme default (11 pt).</summary>
        public double FontOverrideSize    { get; set; } = 0.0;

        // ── Theme ────────────────────────────────────────────────────────────
        /// <summary>Active theme folder name, or "__system__" for Windows system colours.</summary>
        public string ActiveTheme { get; set; } = "__system__";
        /// <summary>"auto" (follow Windows) | "light" | "dark"</summary>
        public string SystemThemeMode  { get; set; } = "auto";
        /// <summary>The official shared-themes repository - the default value and the
        /// target of the Settings "Default" button.</summary>
        public const string DefaultSharedThemesRepoUrl = "https://github.com/masselink/MasselGUARD-themes";

        /// <summary>Git/HTTPS repo URL the "Download shared themes" button fetches from
        /// (a GitHub repo URL or a direct .zip archive URL). Defaults to the official repo.</summary>
        public string SharedThemesRepoUrl { get; set; } = DefaultSharedThemesRepoUrl;
        /// <summary>The official DNS server list repository (Settings > DNS > Browse DNS servers reads its latest release).</summary>
        public const string DefaultDnsListRepoUrl = "https://github.com/masselink/MasselGUARD-dnslist";
        /// <summary>GitHub repository the DNS server picker downloads the list from (https://github.com/owner/repo).</summary>
        public string DnsListRepoUrl { get; set; } = DefaultDnsListRepoUrl;
        /// <summary>The host name the "Test speed" button of the DNS server picker resolves (plain host name; the user can change it there).</summary>
        public string DnsTestName { get; set; } = "masselink.net";
        /// <summary>When true (default) clicking ✕ shows a confirm dialog before closing.</summary>
        public bool   ConfirmOnClose   { get; set; } = true;

        public string? InstalledPath    { get; set; } = null;

        // ── Auto-reconnect ────────────────────────────────────────────────────
        /// <summary>
        /// Controls when auto-reconnect is active.
        /// "off"        - disabled globally.
        /// "per-tunnel" - each tunnel controls its own toggle.
        /// "always"     - every tunnel reconnects regardless of the per-tunnel toggle.
        /// </summary>
        public string AutoReconnectMode { get; set; } = "always";

        // ── DNS leak indicator ────────────────────────────────────────────────
        /// <summary>
        /// When true (default), a DNS leak status badge (🔒/⚠/ⓘ) is shown
        /// inline next to each active tunnel's status.
        /// </summary>
        public bool ShowDnsIndicator { get; set; } = true;
        /// <summary>Offer "use this DNS profile for 10 s / 1 / 5 / 15 min" (right-click a profile, the tray
        /// DNS menu, Shift+Enter). The override reverts by itself. Optional: off removes the menu items.</summary>
        public bool DnsTempOverrideEnabled { get; set; } = true;
        /// <summary>Show a "DNS bypass" cascade in Windows Explorer's right-click menu (desktop and folders).
        /// Per-user registry entries that run the CLI; off by default.</summary>
        public bool ShellBypassMenuEnabled { get; set; } = false;
        /// <summary>The quick-bypass shortcut as text (see <see cref="Shortcut"/>): modifiers plus one key, e.g.
        /// "Ctrl+Alt+D". Empty = no shortcut. An unusable value falls back to the default (with a log line).</summary>
        public string BypassShortcut { get; set; } = Shortcut.DefaultText;

        public const int BypassSecondsMin = 5, BypassSecondsMax = 3600, BypassSecondsDefault = 60;
        private int _bypassDefaultSeconds = BypassSecondsDefault;
        /// <summary>How long the quick bypass stays on when no length is given (shortcut, tray and footer click,
        /// Shift+Enter, the right-click menu and CLI without a number): 5 to 3600 seconds, default 60.</summary>
        public int BypassDefaultSeconds
        {
            get => _bypassDefaultSeconds;
            set => _bypassDefaultSeconds = Math.Clamp(value, BypassSecondsMin, BypassSecondsMax);
        }
        /// <summary>Register the bypass shortcut system-wide (works in every app, also while the window is hidden
        /// in the tray). Off = it only works while the MasselGUARD window has focus.</summary>
        public bool BypassShortcutGlobal { get; set; } = false;

        // ── Possible-DNS-leak alerts ──────────────────────────────────────────
        // Three independent delivery channels for "this active tunnel may be leaking
        // DNS". The icon (ShowDnsIndicator above) is an always-on status badge; the
        // log + toast warnings are edge-triggered (once per leak episode) and only
        // fire while the leak is UNMITIGATED - i.e. smart name resolution is still
        // enabled. Turn all three off to disable DNS-leak surfacing entirely.

        /// <summary>Write a warning line to the activity log on a possible (unmitigated) DNS leak.</summary>
        public bool DnsLeakWarnLog { get; set; } = true;

        /// <summary>Show a tray toast on a possible (unmitigated) DNS leak.</summary>
        public bool DnsLeakWarnToast { get; set; } = true;

        // ── DNS automation ────────────────────────────────────────────────────
        // Rule-driven resolver policy, independent of tunnels (see
        // docs/dev/DnsAutomation-Design.md, Model C). All defaults keep existing behaviour:
        // the engine is off and no profiles exist until the user opts in.

        /// <summary>Master switch for the DNS rule engine (also gated by <see cref="ManualMode"/>).
        /// Off by default so upgrades change nothing.</summary>
        public bool DnsAutomationEnabled { get; set; } = false;

        /// <summary>Named resolver profiles; rules/config reference these by <see cref="DnsProfile.Id"/>.</summary>
        public List<DnsProfile> DnsProfiles { get; set; } = new();

        /// <summary>DNS profile id applied when no DNS rule matches. "" = leave alone;
        /// <see cref="DnsProfile.AutomaticId"/> = force DHCP on unmatched networks.</summary>
        public string DefaultDnsProfileId { get; set; } = "";

        /// <summary>DNS profile applied on an OPEN/unsecured network (parallels
        /// <see cref="OpenWifiTunnel"/>). Lets "any open Wi-Fi → encrypted DoH" work with no
        /// per-SSID rule.</summary>
        public string OpenWifiDnsProfileId { get; set; } = "";

        /// <summary>The "bypass profile": the one resolver you reach for to get past a DNS block (for example
        /// Google DNS to get around the ad-block). Used by the quick bypass action (tray DNS menu, Ctrl+Alt+D,
        /// Shift+Enter with nothing selected) for a timed override. "" = none marked.</summary>
        public string BypassDnsProfileId { get; set; } = "";

        /// <summary>Which address families a DNS profile touches: "both" | "v4" | "v6".
        /// Default both (setting only v4 leaves v6 resolving via the network resolver).</summary>
        public string DnsAddressFamilies { get; set; } = "both";

        // ── Network identity (wired + Wi-Fi rules; docs/dev/NetworkIdentity-Design.md) ──
        /// <summary>Which connected network decides the tunnel action: "windows" (best default route,
        /// default) | "wired" | "wifi". DNS is evaluated per adapter regardless.</summary>
        public string PrimaryNetworkMode { get; set; } = PrimaryNetworkModes.Windows;

        /// <summary>Debounce window (ms) for bursts of network-change events (dock plug-in, DHCP renew).</summary>
        public int NetworkSettleMs { get; set; } = 2000;

        /// <summary>Simple (classic) Wi-Fi mode: only Wi-Fi networks are considered (a docked cable never becomes
        /// "the network") and only rules that match a single Wi-Fi name (SSID) are used. Other network rules stay in
        /// the list but are not used; the rule dialog offers only the SSID. Off by default.</summary>
        public bool SimpleWifiMode { get; set; } = false;

        /// <summary>Issue #86: allow the "Wi-Fi network X is nearby" rule condition and <c>nearby:</c> trusted entries. The
        /// app then reads the list of Wi-Fi networks in range (a scan at most once a minute, only while a rule or trusted
        /// entry uses it). Recent Windows 11 only gives that list when Location is on; without it the condition is
        /// unknown and changes nothing. A hotspot can copy any name, so this is weaker proof than a router MAC.
        /// Off by default; while off, rules with the condition are not used and <c>nearby:</c> entries are ignored.</summary>
        public bool NearbyWifiEnabled { get; set; } = false;

        /// <summary>Issue #85: every tunnel group is its own automation scope. A rule, the default action or open-network
        /// protection that connects a tunnel stops only the other tunnels of THAT group, so tunnels of different groups
        /// can be up at the same time; a rule without a tunnel stops the group in its <c>TunnelRule.DisconnectGroup</c>
        /// (every automated group when null). Groups in <see cref="ManualGroups"/> are never touched by the automation.
        /// Tunnels without a group (or with a group that no longer exists) form one group. Off by default: then every
        /// automatic connect stops all other tunnels and every automatic disconnect stops them all, as before.</summary>
        public bool GroupAutomation { get; set; } = false;

        /// <summary>Issue #85: tunnel groups the automation leaves alone (only used with <see cref="GroupAutomation"/> on):
        /// no rule, schedule, default action or open-network protection connects or stops their tunnels. "" = the
        /// tunnels without a group.</summary>
        public List<string> ManualGroups { get; set; } = new();

        /// <summary>Issue #87: allow the "public IP address is X" rule condition and <c>publicip:</c> trusted entries. The
        /// app then asks <see cref="PublicIpLookupUrl"/> (and only that address) which address the internet sees, once
        /// per network, and only while no tunnel is up. Off by default; while off, nothing is sent and rules with the
        /// condition are not used.</summary>
        public bool PublicIpEnabled { get; set; } = false;

        /// <summary>Issue #87: the https address the user entered that answers with the caller's public IP as plain text
        /// (nothing is filled in by the app). Empty = the condition stays unknown.</summary>
        public string PublicIpLookupUrl { get; set; } = "";

        /// <summary>With the MasselGUARD service installed: keep applying the network rules (tunnel + DNS) from the
        /// service while no window is open, e.g. before sign-in. The window pushes its config to the service and
        /// the service hands control back when a window renews its lease. Off by default.</summary>
        public bool HeadlessAutomation { get; set; } = false;

        /// <summary>Pop-up when the primary network changes: "off" (default) | "nomatch" (only when no automation
        /// applied to the new network) | "always". Shows the network, whether it is open, the DNS in use and the
        /// tunnel state.</summary>
        public string NetworkChangeNotify { get; set; } = "off";

        // (No match-type priority setting: when several network rules match, the FIRST one in the rules
        //  table, top-down, wins. The user arranges the table by drag and drop.)

        // ── Info / statistics section ─────────────────────────────────────────
        /// <summary>Show the timeline/statistics panel above the footer.</summary>
        public bool ShowTimeline             { get; set; } = true;
        /// <summary>Record tunnel connection history (uptime, traffic).</summary>
        public bool StoreConnectionHistory   { get; set; } = true;
        /// <summary>Record WiFi SSID connection timestamps to ssid_history.json.</summary>
        public bool StoreWifiHistory         { get; set; } = true;
        /// <summary>Draw the WiFi SSID rows in the activity chart (requires StoreWifiHistory).</summary>
        public bool ShowWifiInChart          { get; set; } = true;
        /// <summary>Record which DNS profile is active over time to dns_history.json.</summary>
        public bool StoreDnsHistory          { get; set; } = true;
        /// <summary>Draw the active-DNS-profile band in the charts (requires StoreDnsHistory).</summary>
        public bool ShowDnsInChart           { get; set; } = true;
        /// <summary>1 = last 24 h, 7 = last 7 days, 31 = last 31 days.</summary>
        public int  InfoTimeRangeDays        { get; set; } = 1;
        /// <summary>Legacy single-view selector ("timeline"/"usage"); superseded by the two
        /// independent pane toggles below. Kept for one-time migration on load.</summary>
        public string InfoPanelMode          { get; set; } = "timeline";
        /// <summary>Info panel: show the Timeline pane. Timeline + Data-usage are independent -
        /// both on = the layered (stacked) view; both off = the panel is hidden.</summary>
        public bool ShowTimelinePane         { get; set; } = true;
        /// <summary>Info panel: show the Data-usage pane (see <see cref="ShowTimelinePane"/>).</summary>
        public bool ShowUsagePane            { get; set; } = false;
        /// <summary>Info panel: show the DNS pane (active DNS profile / server over time).</summary>
        public bool ShowDnsPane              { get; set; } = false;
        /// <summary>How per-tunnel data-cap usage is shown on the tunnel row:
        /// "bars" (slim horizontal progress bars, breakdown on hover - the default) or
        /// "rings" (compact concentric-style arcs).</summary>
        public string CapIndicatorStyle      { get; set; } = "bars";

        // Legacy - kept for JSON backwards-compat deserialization only; not used by code.
        // The setter migrates old configs to the two new bools.
        [System.Text.Json.Serialization.JsonInclude]
        public InfoSectionMode InfoSection
        {
            get => ShowTimeline ? InfoSectionMode.Show
                 : StoreConnectionHistory ? InfoSectionMode.Hide
                 : InfoSectionMode.HideAndNoStore;
            set
            {
                ShowTimeline           = value == InfoSectionMode.Show;
                StoreConnectionHistory = value != InfoSectionMode.HideAndNoStore;
            }
        }

        // ── Column widths (pixels; 0 = derive from proportional defaults) ────
        public double TunColNameW    { get; set; } = 0;
        public double TunColStatusW  { get; set; } = 0;
        public double TunColRulesW   { get; set; } = 0;
        public double TunColActionW  { get; set; } = 0;
        /// <summary>Column widths of the main-window lists as shares of the header width, per list and layout
        /// mode: keys "tun|dns|wif" + ".narrow" (list shares its row with another panel) or ".wide" (alone on
        /// its row); one value per column, hidden columns keep their last share. Replaces the pixel fields.</summary>
        public Dictionary<string, double[]> ColumnLayouts { get; set; } = new();
        /// <summary>Width of the Status part of the Status / Data usage column (the bars start after it).</summary>
        public double TunStatusInnerW { get; set; } = 120;
        public double WifiColNameW   { get; set; } = 0;
        public double WifiColSsidW   { get; set; } = 0;
        public double WifiColActionW { get; set; } = 0;
        public double WifiColCountW  { get; set; } = 0;
        public double WifiColTunnelW { get; set; } = 0;
        public double WifiColDnsW    { get; set; } = 0;
        public double DnsColNameW    { get; set; } = 0;
        public double DnsColTypeW    { get; set; } = 0;
        public double DnsColServerW  { get; set; } = 0;
        public double DnsColRulesW   { get; set; } = 0;
        public double DnsColEnableW  { get; set; } = 0;
        /// <summary>Bumped when the default tunnel/DNS column layout changes; a lower saved value
        /// discards those saved widths once so the new defaults apply (1 = 4.5.0 layout).</summary>
        public int    ColumnLayoutVersion { get; set; } = 0;

        // ── Kill switch ───────────────────────────────────────────────────────
        /// <summary>
        /// "per-tunnel" - each tunnel controls its own kill switch toggle (default).
        /// "always"     - kill switch is always active for every tunnel regardless of
        ///                the per-tunnel setting.
        /// </summary>
        public string KillSwitchMode { get; set; } = "per-tunnel";

        // ── Endpoint IP version ───────────────────────────────────────────────
        /// <summary>"default" | "ipv6" | "ipv6only" | "windows" - for tunnels set to "global".</summary>
        public string EndpointIpVersion { get; set; } = "default";

        /// <summary>Re-check the server address of a connected tunnel that stops answering.</summary>
        public bool EndpointRefresh { get; set; }

        // ── Validation ────────────────────────────────────────────────────────
        /// <summary>
        /// Bypass switch for pre-flight WireGuard config validation.
        /// <para>
        /// Default <c>false</c> = validation is ACTIVE. Setting it true bypasses
        /// validation for all tunnels - a last-resort escape hatch for a valid-but-unusual
        /// config the validator rejects. There is deliberately no per-tunnel equivalent.
        /// </para>
        /// </summary>
        public bool SkipTunnelValidation { get; set; } = false;

        // ── Update checker ───────────────────────────────────────────────────
        public DateTime LastUpdateCheck    { get; set; } = DateTime.MinValue;
        public string?  LatestKnownVersion { get; set; } = null;

        /// <summary>Set once the user picks "Don't remind me" on the startup notice that
        /// offers to switch an emulated x64 build to the native ARM64 build (shown only when
        /// running the x64 build on an ARM64 system). Suppresses the notice on later launches.</summary>
        public bool ArmSwitchDismissed { get; set; } = false;

        /// <summary>Ids of installed themes whose repo "version" was newer than the installed
        /// one, as of the last check. Checked at the same time as the app update (same
        /// frequency setting) - see MainWindow.CheckForUpdatesAsync.</summary>
        public List<string> ThemeUpdatesAvailable { get; set; } = new();

    }
}
