using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MasselGUARD.Infrastructure;
using MasselGUARD.Models;
using MasselGUARD.Services;

namespace MasselGUARD.ViewModels
{
    /// <summary>
    /// ViewModel for MainWindow.
    /// Coordinates: tunnel list, WiFi state, rule evaluation, logging.
    /// The View binds to properties and commands here - zero logic in code-behind.
    /// </summary>
    public class MainViewModel : ObservableObject, IDisposable
    {
        // ── Services ──────────────────────────────────────────────────────────
        private readonly ConfigService  _config;
        private readonly TunnelService  _tunnels;
        private readonly LogService     _log;
        private readonly WiFiService    _wifi;
        private readonly RuleEngine     _rules;
        private readonly HistoryService _history;
        private readonly IDnsOps        _dns;
        private readonly IDnsHoldOps?   _hold;   // service mode only: timed DNS override kept by the service
        /// <summary>The live DNS service (shared snapshot/restore state) - used by the diagnostics tester.</summary>
        public IDnsOps Dns => _dns;
        private readonly DispatcherTimer _timer;

        // ── Observable state ──────────────────────────────────────────────────
        public ObservableCollection<TunnelEntryViewModel> TunnelList { get; } = new();
        public ObservableCollection<LogEntryViewModel>    LogEntries { get; } = new();

        // ── Stats polling / auto-reconnect ────────────────────────────────────
        private int _statusTick = 0;
        private const int StatsPollEveryTicks = 5; // every 5 seconds
        private readonly HashSet<string> _reconnecting =
            new(StringComparer.OrdinalIgnoreCase);

        private string? _currentSsid;

        // ── DNS automation (parallel axis; see docs/DnsAutomation-Design.md §6) ──
        /// <summary>Last-evaluated DNS action PER ADAPTER (keyed by adapter GUID), re-applied when a
        /// tunnel releases ownership of resolution. DNS is evaluated per adapter so a switch between
        /// Wi-Fi and wired leaves no gap (docs/NetworkIdentity-Design.md 2.3).</summary>
        private readonly Dictionary<Guid, DnsPolicy.DnsResult> _pendingDnsByGuid = new();
        /// <summary>True while ≥1 tunnel is active - the tunnel's own DNS/NRPT supersedes, so the
        /// pending DNS action is held off the physical NIC until it drops.</summary>
        private bool _tunnelOwnsDns;

        public  string  CurrentSsidDisplay =>
            string.IsNullOrEmpty(_currentSsid) ? Lang.T("StatusNoWifi") : _currentSsid;

        private string _activeTunnelName = Lang.T("StatusDisconnected");
        public  string  ActiveTunnelName
        {
            get => _activeTunnelName;
            private set => SetField(ref _activeTunnelName, value);
        }

        // ── Combined live traffic (all active tunnels) - shown in the info-panel header ──
        private string _combinedTrafficDisplay = "";
        public string CombinedTrafficDisplay
        {
            get => _combinedTrafficDisplay;
            private set => SetField(ref _combinedTrafficDisplay, value);
        }

        private string _combinedTrafficTooltip = "";
        public string CombinedTrafficTooltip
        {
            get => _combinedTrafficTooltip;
            private set => SetField(ref _combinedTrafficTooltip, value);
        }

        private System.Windows.Visibility _combinedTrafficVisibility = System.Windows.Visibility.Collapsed;
        public System.Windows.Visibility CombinedTrafficVisibility
        {
            get => _combinedTrafficVisibility;
            private set => SetField(ref _combinedTrafficVisibility, value);
        }

        private TunnelEntryViewModel? _selectedTunnel;
        public  TunnelEntryViewModel? SelectedTunnel
        {
            get => _selectedTunnel;
            set
            {
                SetField(ref _selectedTunnel, value);
                EditTunnelCommand.RaiseCanExecuteChanged();
                DeleteTunnelCommand.RaiseCanExecuteChanged();
            }
        }

        // ── Column widths (pixel, bound by DataTemplate ColumnDefinitions) ─────
        private double _tunCol0W = 160; public double TunCol0W { get => _tunCol0W; set => SetField(ref _tunCol0W, value); }
        private double _tunCol1W = 180; public double TunCol1W { get => _tunCol1W; set => SetField(ref _tunCol1W, value); }
        private double _tunStatusW = 120;   public double TunStatusW { get => _tunStatusW; set => SetField(ref _tunStatusW, value); }
        private double _tunCol2W = 60;  public double TunCol2W { get => _tunCol2W; set => SetField(ref _tunCol2W, value); }
        private double _tunCol3W = 90;  public double TunCol3W { get => _tunCol3W; set => SetField(ref _tunCol3W, value); }
        private double _wifCol0W = 160; public double WifCol0W { get => _wifCol0W; set => SetField(ref _wifCol0W, value); }
        private double _wifCol1W = 120; public double WifCol1W { get => _wifCol1W; set => SetField(ref _wifCol1W, value); }
        private double _wifCol2W = 100; public double WifCol2W { get => _wifCol2W; set => SetField(ref _wifCol2W, value); }
        private double _wifCol3W = 40;  public double WifCol3W { get => _wifCol3W; set => SetField(ref _wifCol3W, value); }
        private double _wifCol4W = 120; public double WifCol4W { get => _wifCol4W; set => SetField(ref _wifCol4W, value); }
        private double _wifCol5W = 120; public double WifCol5W { get => _wifCol5W; set => SetField(ref _wifCol5W, value); }
        private double _dnsCol0W = 130; public double DnsCol0W { get => _dnsCol0W; set => SetField(ref _dnsCol0W, value); }
        private double _dnsCol1W = 70;  public double DnsCol1W { get => _dnsCol1W; set => SetField(ref _dnsCol1W, value); }
        private double _dnsCol2W = 190; public double DnsCol2W { get => _dnsCol2W; set => SetField(ref _dnsCol2W, value); }
        private double _dnsCol3W = 52;  public double DnsCol3W { get => _dnsCol3W; set => SetField(ref _dnsCol3W, value); }
        private double _dnsCol4W = 44;  public double DnsCol4W { get => _dnsCol4W; set => SetField(ref _dnsCol4W, value); }
        private double _dnsCol5W = 76;  public double DnsCol5W { get => _dnsCol5W; set => SetField(ref _dnsCol5W, value); }

        // ── Commands ──────────────────────────────────────────────────────────
        public RelayCommand AddTunnelCommand    { get; }
        public RelayCommand EditTunnelCommand   { get; }
        public RelayCommand DeleteTunnelCommand { get; }
        public RelayCommand QuickConnectCommand { get; }
        public RelayCommand OpenSettingsCommand { get; }
        public RelayCommand ExportLogCommand    { get; }

        // ── Constructor ───────────────────────────────────────────────────────
        public MainViewModel(
            ConfigService  config,
            TunnelService  tunnels,
            LogService     log,
            WiFiService    wifi,
            RuleEngine     rules,
            HistoryService history,
            IDnsOps?       dnsOps = null,
            IDnsHoldOps?   dnsHold = null)
        {
            _config  = config;
            _tunnels = tunnels;
            _log     = log;
            _wifi    = wifi;
            _rules   = rules;
            _history = history;
            _dns     = dnsOps ?? new DnsService(_log);
            _hold    = dnsHold;
            RecoverDnsFromPreviousRun();   // crash/reboot recovery - before any rule applies

            AddTunnelCommand    = new RelayCommand(DoAddTunnel);
            EditTunnelCommand   = new RelayCommand(DoEditTunnel,
                () => SelectedTunnel != null);
            DeleteTunnelCommand = new RelayCommand(DoDeleteTunnel,
                () => SelectedTunnel != null);
            QuickConnectCommand = new RelayCommand(DoQuickConnect);
            OpenSettingsCommand = new RelayCommand(DoOpenSettings);
            ExportLogCommand    = new RelayCommand(DoExportLog);

            // Status poll
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => { RefreshTunnelStatus(); CheckSchedules(); CheckDnsTemp(); CheckEndpoints(); CheckAutoConnectRetry(); CheckNearby(); CheckPublicIp(); StatusTick?.Invoke(); };
            _timer.Start();

            // WiFi events are handled by MainWindow which calls InitialWifiCheck()
            // for both startup queries and live SsidChanged events.
            _log.EntryAdded   += OnLogEntry;
            // Re-localize each tunnel row's status/button text on a live language switch.
            Lang.Instance.LanguageChanged += (_, _) =>
            {
                foreach (var t in TunnelList) t.RefreshLocalized();
            };
            // Initial state
            RebuildTunnelList();
            RefreshTunnelStatus();
        }

        // ── Tunnel list ───────────────────────────────────────────────────────

        private System.Threading.Timer? _disconnectDebounce;

        // ── Network identity (wired + Wi-Fi; docs/NetworkIdentity-Design.md) ─────────────────
        private NetworkWatcher? _netWatcher;
        private readonly object _captureLock = new();
        private NetworkSnapshot _lastSnapshot = NetworkSnapshot.Empty;
        private bool   _networkEvaluatedOnce;
        private string _lastPrimaryKey = "";
        private RuleEngine.RuleResult? _lastTunnelDecision;   // the tunnel decision last applied for the primary network (null = none yet / no network)
        private Dictionary<string, string> _lastAdapterKeys = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The connected networks as of the last evaluation (Wi-Fi + wired, primary flagged).</summary>
        public NetworkSnapshot CurrentNetwork => _lastSnapshot;

        /// <summary>Raised (UI thread) when the PRIMARY network really changed (kind, name or open flag;
        /// a resolving MAC or a renewed lease does not count). Null = no network. The history follows this.</summary>
        public event Action<NetworkIdentity?>? PrimaryNetworkChanged;
        private string _lastHistoryKey = "\0";   // sentinel so the very first snapshot always reports

        /// <summary>GUID of the primary network's adapter (the one shown in the DNS panel and diagnostics);
        /// falls back to the WLAN adapter before the first snapshot exists.</summary>
        public Guid PrimaryInterfaceGuid =>
            Guid.TryParse(_lastSnapshot.Primary?.AdapterId, out var g) ? g : _wifi.CurrentInterfaceGuid;

        /// <summary>Start watching Windows network-change events (debounced). Call once after startup.</summary>
        public void StartNetworkWatching()
        {
            if (_netWatcher != null) return;
            _netWatcher = new NetworkWatcher(() => _config.Config.NetworkSettleMs);
            _netWatcher.Settled += () =>
            {
                NetworkSnapshot snap;
                try { snap = CaptureSettledSnapshot(); }
                catch (Exception ex) { _log.Debug($"Network snapshot failed: {ex.Message}"); return; }
                Application.Current?.Dispatcher.BeginInvoke(new Action(() => ApplyOrLookUp(snap)));
            };
            _netWatcher.Start();
        }

        /// <summary>True when a rule or trusted entry needs the gateway MAC, so the ARP lookup is only
        /// paid for by users who actually match on it.</summary>
        private bool NeedsGatewayMac()
        {
            var cfg = _config.Config;
            return cfg.Rules.Any(r => r.Enabled && r.IsNetworkKind
                                      && r.EffectiveConditions.Any(c => c.By == NetworkMatchBy.GatewayMac))
                || cfg.TrustedNetworks.Any(t => t.TrimStart().StartsWith("mac:", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Live snapshot (SSID from the WLAN service). May block on ARP when a MAC rule exists.</summary>
        public NetworkSnapshot CaptureNetwork(bool forceMac = false) =>
            WithCachedPublicIp(NetworkMonitor.Capture(_config.Config.PrimaryNetworkMode,
                guid => guid == _wifi.CurrentInterfaceGuid
                    ? (_wifi.CurrentSsid, _wifi.IsOpenNetwork)
                    : (null, false),
                resolveGatewayMac: forceMac || NeedsGatewayMac(),
                wifiOnly: _config.Config.SimpleWifiMode,
                nearbySsids: ReadNearby()));

        // ── Public IP (issue #87) ─────────────────────────────────────────────
        // The answer is kept per primary network (NetworkMatcher.PublicIpKey) and only ever asked while no tunnel is up,
        // so a full tunnel never makes the VPN's address look like the network's. Capture only READS the cache (it runs
        // under _captureLock, also on the UI thread); the lookup runs first, off the UI thread, and then re-evaluates.
        private sealed record PublicIpAnswer(string? Ip, string? Problem, DateTime AtUtc);
        private readonly Dictionary<string, PublicIpAnswer> _publicIp = new(StringComparer.Ordinal);
        private readonly object _publicIpLock = new();
        private bool    _publicIpBusy;           // UI thread only
        private string? _publicIpProblem;        // last reported problem (logged once per change)
        private static readonly TimeSpan PublicIpRetry = TimeSpan.FromSeconds(60);

        private NetworkSnapshot WithCachedPublicIp(NetworkSnapshot snap)
        {
            var cfg = _config.Config;
            if (!cfg.PublicIpEnabled || snap.Primary == null) return snap;
            PublicIpAnswer? a;
            lock (_publicIpLock) _publicIp.TryGetValue(NetworkMatcher.PublicIpKey(snap.Primary), out a);
            return NetworkMatcher.WithPublicIp(snap, a?.Ip);
        }

        /// <summary>A tunnel is up or on its way up: the public IP must not be asked now.</summary>
        private bool AnyTunnelUp => TunnelList.Any(t => t.IsActive || t.IsConnecting);

        /// <summary>Should the public IP of this snapshot's primary network be asked before deciding? (UI thread)</summary>
        private bool PublicIpLookupDue(NetworkSnapshot snap)
        {
            var cfg = _config.Config;
            if (snap.Primary == null || !NetworkMatcher.PublicIpInUse(cfg) || PublicIpProbe.CheckUrl(cfg.PublicIpLookupUrl) != null) return false;
            if (AnyTunnelUp) return false;
            PublicIpAnswer? a;
            lock (_publicIpLock) _publicIp.TryGetValue(NetworkMatcher.PublicIpKey(snap.Primary), out a);
            return a == null || (a.Ip == null && DateTime.UtcNow - a.AtUtc >= PublicIpRetry);   // a failure is asked again after a minute
        }

        /// <summary>Apply a snapshot, or first ask the public IP (max 5 s) and then capture again and apply.</summary>
        private void ApplyOrLookUp(NetworkSnapshot snap)
        {
            if (_publicIpBusy) return;                      // the running lookup re-evaluates when it ends
            if (PublicIpLookupDue(snap)) { StartPublicIpLookup(snap.Primary!); return; }
            ApplyNetworkSnapshot(snap);
        }

        private void StartPublicIpLookup(NetworkIdentity primary)
        {
            _publicIpBusy = true;
            string key = NetworkMatcher.PublicIpKey(primary);
            string url = _config.Config.PublicIpLookupUrl;
            _log.Debug($"Public IP: asking {url} for {NetworkMatcher.HistoryLabel(primary)}.");
            System.Threading.Tasks.Task.Run(async () =>
            {
                PublicIpProbe.Result r;
                try { r = await PublicIpProbe.RunAsync(url); }
                catch (Exception ex) { r = new(null, ex.Message); }
                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    _publicIpBusy = false;
                    // A tunnel that came up meanwhile may have carried the request: do not keep that answer.
                    if (AnyTunnelUp) _log.Debug("Public IP: a tunnel came up during the lookup, answer not used.");
                    else RecordPublicIp(key, r);
                    EvaluateNetworkNow();
                }));
            });
        }

        private void RecordPublicIp(string key, PublicIpProbe.Result r)
        {
            lock (_publicIpLock)
            {
                _publicIp.TryGetValue(key, out var old);
                if (_publicIp.Count >= 16 && old == null)   // keep a handful of networks, drop the oldest
                    _publicIp.Remove(_publicIp.OrderBy(kv => kv.Value.AtUtc).First().Key);
                _publicIp[key] = new PublicIpAnswer(r.Ip, r.Problem, DateTime.UtcNow);
                if (r.Ip != null && old?.Ip != r.Ip) _log.Info($"Public IP: this network is seen as {r.Ip}.");
            }
            if (r.Ip == null && r.Problem != _publicIpProblem)
                _log.Warn($"Public IP: {r.Problem}. Rules that use the public IP do not match until it can be asked (again in a minute).");
            else if (r.Ip != null && _publicIpProblem != null)
                _log.Info("Public IP: the lookup works again.");
            _publicIpProblem = r.Ip == null ? r.Problem : null;
            PublicIpStatusChanged?.Invoke();
        }

        /// <summary>Forget every kept answer (the lookup address changed, or the feature was switched).</summary>
        public void ForgetPublicIp()
        {
            lock (_publicIpLock) _publicIp.Clear();
            _publicIpProblem = null;
        }

        /// <summary>The last public-IP problem (null = none): shown under the setting.</summary>
        public string? PublicIpProblem => _publicIpProblem;

        /// <summary>The public IP of the current primary network, when known.</summary>
        public string? CurrentPublicIp => _lastSnapshot.Primary?.PublicIp;

        public event Action? PublicIpStatusChanged;

        /// <summary>Called every second: once a minute, ask again for a network whose lookup failed (a captive portal that
        /// was passed, the internet back), while no tunnel is up.</summary>
        private int _publicIpTick;
        private void CheckPublicIp()
        {
            if (++_publicIpTick % 60 != 30 || _publicIpBusy || !_networkEvaluatedOnce) return;
            if (PublicIpLookupDue(_lastSnapshot)) StartPublicIpLookup(_lastSnapshot.Primary!);
        }

        // ── Nearby Wi-Fi (issue #86) ──────────────────────────────────────────
        private string? _nearbyProblem;          // last reported scan problem (logged once per change)
        private int     _nearbyTick;
        private int     _nearbyBusy;             // 1 while a periodic capture runs off the UI thread

        /// <summary>The nearby SSIDs that rules and trusted entries ask about, or null (unknown) when the setting is off,
        /// nothing uses it, or the scan cannot run. A scan problem is logged once (Normal level) until it changes.</summary>
        private IReadOnlyList<string>? ReadNearby()
        {
            var cfg = _config.Config;
            var inUse = NetworkMatcher.NearbySsidsInUse(cfg);
            if (!cfg.NearbyWifiEnabled || inUse.Count == 0) { _nearbyProblem = null; return null; }

            var scan = _wifi.ScanNearby();
            if (scan.Ssids == null)
            {
                if (scan.Problem != _nearbyProblem)
                {
                    _nearbyProblem = scan.Problem;
                    _log.Warn($"Nearby Wi-Fi: {scan.Problem}. Rules and trusted entries that use nearby Wi-Fi " +
                              "are unknown and change nothing until the list can be read.");
                }
                return null;
            }
            if (_nearbyProblem != null) { _nearbyProblem = null; _log.Info("Nearby Wi-Fi: the list of nearby networks can be read again."); }
            return NetworkMatcher.FilterNearby(scan.Ssids, inUse);
        }

        /// <summary>The full list of Wi-Fi networks in range, for the rule dialog's Fetch button. Null when unknown.</summary>
        public IReadOnlyList<string>? ScanAllNearby() => _wifi.ScanNearby().Ssids;

        /// <summary>The last nearby-scan problem (null = none / not in use): shown under the setting.</summary>
        public string? NearbyProblem => _nearbyProblem;

        /// <summary>Called every second: once a minute, while nearby Wi-Fi is in use, re-read the networks in range off
        /// the UI thread. Networks coming into or out of range raise no Windows network event, so without this a
        /// nearby rule would only be re-checked at the next real network change.</summary>
        private void CheckNearby()
        {
            if (++_nearbyTick % 60 != 0) return;
            var cfg = _config.Config;
            if (!cfg.NearbyWifiEnabled || NetworkMatcher.NearbySsidsInUse(cfg).Count == 0) return;
            if (System.Threading.Interlocked.Exchange(ref _nearbyBusy, 1) == 1) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    NetworkSnapshot snap;
                    lock (_captureLock) snap = CaptureNetwork();
                    Application.Current?.Dispatcher.BeginInvoke(new Action(() => ApplyOrLookUp(snap)));
                }
                catch (Exception ex) { _log.Debug($"Nearby Wi-Fi check failed: {ex.Message}"); }
                finally { System.Threading.Interlocked.Exchange(ref _nearbyBusy, 0); }
            });
        }

        /// <summary>Snapshot for the settle path: when a MAC rule exists and a gateway MAC is still
        /// unresolved right after a link came up, retry at +1 s and +3 s before deciding (design 6.3).</summary>
        private NetworkSnapshot CaptureSettledSnapshot()
        {
            lock (_captureLock)
            {
                var snap = CaptureNetwork();
                if (!NeedsGatewayMac()) return snap;
                foreach (int wait in new[] { 1000, 2000 })
                {
                    if (!snap.Adapters.Any(a => a.Gateway != null && a.GatewayMac == null)) break;
                    System.Threading.Thread.Sleep(wait);
                    snap = CaptureNetwork();
                }
                return snap;
            }
        }

        /// <summary>Capture and apply right now on the calling (UI) thread. Used at startup and by the
        /// Wi-Fi path, which has already debounced.</summary>
        public void EvaluateNetworkNow()
        {
            NetworkSnapshot snap;
            try { lock (_captureLock) snap = CaptureNetwork(); }
            catch (Exception ex) { _log.Debug($"Network snapshot failed: {ex.Message}"); return; }
            ApplyOrLookUp(snap);
        }

        /// <summary>
        /// One decision point for every network change. The tunnel action follows the PRIMARY network
        /// only (one global decision) and runs only when the primary identity changed; DNS is
        /// evaluated per adapter and re-applied only for adapters whose identity changed. A snapshot
        /// identical to the previous one does nothing.
        /// </summary>
        public void ApplyNetworkSnapshot(NetworkSnapshot snap)
        {
            // Associated to Wi-Fi but no usable address yet (DHCP pending): not a disconnect. The
            // address-changed event re-evaluates once the network is really usable.
            if (snap.IsEmpty && !string.IsNullOrEmpty(_wifi.CurrentSsid)) return;

            var prev = _lastSnapshot;
            if (_networkEvaluatedOnce && snap.SameAs(prev)) return;

            bool firstEvaluation = !_networkEvaluatedOnce;
            _lastSnapshot = snap;
            _networkEvaluatedOnce = true;

            string histKey = NetworkMatcher.HistoryKey(snap.Primary);
            bool primaryChanged = histKey != _lastHistoryKey;     // the network we are "on" really changed
            if (primaryChanged)
            {
                _lastHistoryKey = histKey;
                if (!firstEvaluation) _tunnels.NoteNetworkChanged();
                try { PrimaryNetworkChanged?.Invoke(snap.Primary); } catch { /* history must never break rules */ }
            }

            var cfg     = _config.Config;
            var oldKeys = _lastAdapterKeys;
            var newKeys = snap.Adapters.ToDictionary(a => a.AdapterId, a => a.Fingerprint(), StringComparer.OrdinalIgnoreCase);
            _lastAdapterKeys = newKeys;

            // Log the adapter layout only when it is more than the single Wi-Fi the classic log already shows.
            bool layoutChanged = !oldKeys.Keys.OrderBy(k => k).SequenceEqual(newKeys.Keys.OrderBy(k => k), StringComparer.OrdinalIgnoreCase)
                                 || snap.Primary?.AdapterId != prev.Primary?.AdapterId;
            if (layoutChanged && !snap.IsEmpty && !(snap.Adapters.Count == 1 && snap.Adapters[0].IsWifi))
            {
                var others = snap.Adapters.Where(a => !a.IsPrimary).Select(RuleTester.Label).ToList();
                _log.Info($"Network: {RuleTester.Label(snap.Primary)} is the primary network" +
                          (others.Count > 0 ? $"; also connected: {string.Join(", ", others)}" : ""));
            }

            // Coalesce the tunnel + DNS toasts from this one network change into a single pop-up.
            _coalesceToasts = true;
            try
            {
                // ── Tunnel: follows the primary network ─────────────────────────────
                string primaryKey = snap.Primary?.Fingerprint() ?? "";
                RuleEngine.RuleResult? tunnelResult = null;
                if (snap.IsEmpty)
                {
                    // Was connected, now nothing: the classic "on disconnect" default action.
                    if (!firstEvaluation && !prev.IsEmpty)
                    {
                        if (prev.Primary is { IsWifi: false })
                            _log.Info($"Network: {RuleTester.Label(prev.Primary)} disconnected");
                        ApplyRuleResult(_rules.EvaluateWifiDisconnected(cfg));
                    }
                    _lastPrimaryKey = "";
                    _lastTunnelDecision = null;
                }
                else if (firstEvaluation || primaryKey != _lastPrimaryKey)
                {
                    _lastPrimaryKey = primaryKey;
                    // Same network, only its details moved (a DHCP renew, the router's MAC resolving late, an extra
                    // address): decide on a COPY first. When the decision is the one already applied there is
                    // nothing to announce or count, so no repeated "disconnect" toast and no extra rule hit.
                    bool sameNetwork = !firstEvaluation && !primaryChanged && _lastTunnelDecision != null;
                    if (sameNetwork)
                    {
                        var probe = _rules.EvaluateNetwork(cfg.DeepClone(), snap.Primary);
                        if (probe.Action == _lastTunnelDecision!.Action && probe.TunnelName == _lastTunnelDecision.TunnelName
                            && probe.Reason == _lastTunnelDecision.Reason)
                        {
                            _log.Info("Network details changed; the automation decision is the same, nothing to do.");
                            goto dnsStep;
                        }
                    }
                    var r = _rules.EvaluateNetwork(cfg, snap.Primary);
                    _lastTunnelDecision = r;
                    tunnelResult = r;
                    ApplyRuleResult(r);
                    if (r.Details != null)
                        foreach (var line in r.Details) _log.Info(line);
                    LogSecondaryRuleMatches(snap);
                }
                dnsStep:

                // ── DNS: per adapter, only for adapters that changed or appeared ─────
                var changed = new List<Guid>();
                foreach (var a in snap.Adapters)
                {
                    if (!Guid.TryParse(a.AdapterId, out var g)) continue;
                    if (!firstEvaluation && oldKeys.TryGetValue(a.AdapterId, out var k) && k == newKeys[a.AdapterId]) continue;
                    _pendingDnsByGuid[g] = _rules.EvaluateDns(cfg, a);
                    changed.Add(g);
                }

                // Adapters that left: hand back their own resolver (a static DNS written by netsh persists
                // on the adapter even while it is unplugged) and forget the pending action.
                foreach (var gone in oldKeys.Keys.Where(k => !newKeys.ContainsKey(k)))
                {
                    if (!Guid.TryParse(gone, out var g)) continue;
                    _pendingDnsByGuid.Remove(g);
                    try { if (_dns.HasOverride(g)) _dns.Restore(g); } catch { /* adapter gone entirely */ }
                }

                if (changed.Count > 0) ApplyPendingDns(changed);

                // ── Optional pop-up: "you are now on network X" (never at startup) ───
                if (primaryChanged && !firstEvaluation && snap.Primary != null)
                    MaybeNotifyNetworkChange(snap.Primary, tunnelResult);
            }
            finally
            {
                _coalesceToasts = false;
                FlushCoalescedToasts();
            }
        }

        /// <summary>
        /// Settings > Notifications > "Notify on network changes" ("off" default | "nomatch" | "always"). Shows the
        /// network you just joined (name, open or not), the DNS in use, the tunnel state and which automation, if any,
        /// applied. "nomatch" only fires when NO automation applied to the new network (no tunnel rule/default and no
        /// DNS rule), which is exactly the case where nothing else would have told you the network changed.
        /// </summary>
        private void MaybeNotifyNetworkChange(NetworkIdentity primary, RuleEngine.RuleResult? tunnelResult)
        {
            string mode = _config.Config.NetworkChangeNotify;
            if (mode is not ("nomatch" or "always")) return;

            DnsPolicy.DnsResult? dnsResult = null;
            if (Guid.TryParse(primary.AdapterId, out var g) && _pendingDnsByGuid.TryGetValue(g, out var d)) dnsResult = d;

            bool automationApplied = (tunnelResult != null && tunnelResult.Action != RuleEngine.ActionKind.None)
                                  || (dnsResult != null && dnsResult.Action != DnsPolicy.DnsActionKind.None);
            if (mode == "nomatch" && automationApplied) return;

            string icon = NetworkIdentity.KindIcon(primary.Kind);
            var lines = new List<string>();
            if (primary.IsOpen) lines.Add("⚠ " + Lang.T("ToastNetOpen"));

            // DNS in use: the applied profile (or "network default") plus the servers the adapter really uses.
            string profile = _appliedDnsProfileId != null
                ? _config.Config.DnsProfiles.FirstOrDefault(p => p.Id == _appliedDnsProfileId)?.Name ?? Lang.T("ToastNetDnsDefault")
                : Lang.T("ToastNetDnsDefault");
            string servers = CurrentInterfaceDnsServers(primary);
            lines.Add(Lang.T("ToastNetDns", servers.Length > 0 ? $"{profile} ({servers})" : profile));

            var active = TunnelList.Where(t => t.IsActive).Select(t => t.Name).ToList();
            lines.Add(active.Count > 0 ? Lang.T("ToastNetTunnel", string.Join(", ", active)) : Lang.T("ToastNetNoTunnel"));

            lines.Add(automationApplied
                ? LocalizeReason(tunnelResult is { Action: not RuleEngine.ActionKind.None } ? tunnelResult.Reason : dnsResult!.Reason)
                : Lang.T("ToastNetNoRule"));

            EmitToast(new Views.ToastNotification
            {
                Category   = Lang.T("ToastCatNetwork"),
                Primary    = $"{icon} {NetworkMatcher.HistoryLabel(primary)}",
                Secondary  = string.Join("\n", lines),
                StripColor = primary.IsOpen ? "Warning" : "Accent",
                DurationMs = _config.Config.NotificationDurationSeconds * 1000,
            });
        }

        /// <summary>The DNS servers the primary adapter currently uses (first two), "" when unknown.</summary>
        private static string CurrentInterfaceDnsServers(NetworkIdentity primary)
        {
            try
            {
                var ni = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => string.Equals(n.Id, primary.AdapterId, StringComparison.OrdinalIgnoreCase));
                return ni == null ? "" : string.Join(", ", ni.GetIPProperties().DnsAddresses.Select(a => a.ToString()).Take(2));
            }
            catch { return ""; }
        }

        /// <summary>A rule that matches a secondary network is ignored for the tunnel (the primary decides);
        /// say so once per decision so a "why didn't it fire?" question answers itself.</summary>
        private void LogSecondaryRuleMatches(NetworkSnapshot snap)
        {
            var cfg  = _config.Config;
            foreach (var other in snap.Adapters.Where(a => !a.IsPrimary))
            {
                var hit = NetworkMatcher.MatchingRules(cfg.Rules, other,
                    r => !DnsPolicy.IsDnsOnly(r) && NetworkMatcher.IsRuleUsed(cfg, r)).FirstOrDefault();
                if (hit != null)
                    _log.Info($"Rule \"{hit.RuleName}\" matches {RuleTester.Label(other)} but " +
                              $"{RuleTester.Label(snap.Primary)} is the primary network; the tunnel follows the primary network");
            }
        }

        /// <summary>Apply WiFi state from a known SSID (e.g. from a SsidChanged event).</summary>
        public void ApplyWifiState(string? ssid, bool isOpen)
        {
            if (ssid == null && _currentSsid == null) return;

            if (ssid == null)
            {
                // Debounce disconnects: wait 1.5 s before treating as real disconnect.
                // If a new connect fires within that window, the timer is cancelled.
                _disconnectDebounce?.Dispose();
                _disconnectDebounce = new System.Threading.Timer(_ =>
                {
                    var (live, liveOpen) = _wifi.QueryCurrentSsid();
                    if (!string.IsNullOrEmpty(live))
                    {
                        // Got a SSID - transient disconnect (VPN blip or network switch).
                        // Only apply if we haven't already handled this SSID via a connect event.
                        if (live != _currentSsid)
                            Application.Current?.Dispatcher.Invoke(
                                () => ApplyWifiState(live, liveOpen));
                        return;
                    }

                    // Genuinely disconnected
                    _currentSsid = null;
                    OnPropertyChanged(nameof(CurrentSsidDisplay));
                    _log.Info("WiFi disconnected");
                    // Re-evaluate from a fresh snapshot: nothing left = the classic on-disconnect default
                    // action; a wired network still up = its rules apply instead.
                    Application.Current?.Dispatcher.Invoke(EvaluateNetworkNow);
                }, null, 2000, System.Threading.Timeout.Infinite);
                return;
            }

            // Cancel any pending disconnect debounce
            _disconnectDebounce?.Dispose();
            _disconnectDebounce = null;

            // Already on this SSID - swallow the duplicate
            if (ssid == _currentSsid) return;

            _currentSsid = ssid;
            OnPropertyChanged(nameof(CurrentSsidDisplay));
            _log.Info($"WiFi: {ssid}{(isOpen ? " (open)" : "")}");
            // Rules + DNS run from a fresh snapshot of ALL connected networks (Wi-Fi + wired); if the new
            // Wi-Fi has no usable address yet, the address-changed event evaluates it once it does.
            EvaluateNetworkNow();
        }

        /// <summary>Query current SSID and apply state - used on startup only.</summary>
        public void InitialWifiCheck()
        {
            var (ssid, isOpen) = _wifi.QueryCurrentSsid();
            ApplyWifiState(ssid, isOpen);
            EvaluateNetworkNow();   // wired-only machines have no SSID event to trigger the first evaluation
        }

        public System.Windows.Visibility RulesColumnVisibility =>
            _config.Config.ShowTunnelRulesColumn && !_config.Config.ManualMode
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public void NotifyRulesColumnChanged() =>
            OnPropertyChanged(nameof(RulesColumnVisibility));

        public void RebuildTunnelList()
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                // Snapshot connect-times before destroying the existing VMs so that
                // tunnels which were already active keep their uptime counter running.
                var connectedAt = TunnelList
                    .Where(t => t.IsActive && t.ConnectedAt.HasValue)
                    .ToDictionary(t => t.Name, t => t.ConnectedAt!.Value,
                                  StringComparer.OrdinalIgnoreCase);

                // Snapshot UserDisconnected flags so auto-reconnect suppression survives rebuilds.
                var userDisconnected = TunnelList
                    .Where(t => t.UserDisconnected)
                    .Select(t => t.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                TunnelList.Clear();
                foreach (var s in _config.Config.Tunnels)
                {
                    var vm = new TunnelEntryViewModel(s, _tunnels, _log, _config);
                    TunnelList.Add(vm);
                }

                // Restore connect-times and UserDisconnected flags on tunnels still active
                // after rebuild. RefreshStatus sets IsActive first so RestoreConnectedAt works.
                foreach (var vm in TunnelList)
                {
                    vm.RefreshStatus();
                    if (connectedAt.TryGetValue(vm.Name, out var t0))
                        vm.RestoreConnectedAt(t0);
                    if (userDisconnected.Contains(vm.Name))
                        vm.UserDisconnected = true;
                }
            });
        }


        // ── DNS leak warning ──────────────────────────────────────────────────

        /// <summary>Tunnels currently in a warned PotentialLeak episode (re-armed on recovery/disconnect).</summary>
        private readonly HashSet<string> _dnsLeakWarned = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Keys "tunnel|yyyy-MM" already warned about exceeding the monthly data cap.</summary>
        private readonly HashSet<string> _dataCapWarned = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Edge-triggered data-usage warnings for the day / week / month caps. Each
        /// fires a one-time tray toast + log line the first time the tunnel's
        /// period-to-date total crosses that period's configured cap, and re-arms at
        /// the next period boundary (the dedupe key encodes the period). Warnings
        /// only - nothing is disconnected.
        /// </summary>
        private void MaybeWarnDataCaps(TunnelEntryViewModel t, long dayBytes, long weekBytes, long monthBytes, DateTime now)
        {
            // Skip the warning for periods that enforce (Kill): the kill toast supersedes
            // it, so we don't flash a warn toast a beat before the disconnect toast.
            if (!t.StoredTunnel.DailyCapKill)
                WarnCap(t, t.StoredTunnel.DailyUserCapMB,   dayBytes,
                        $"{t.Name}|D|{now:yyyy-MM-dd}", "Daily", "today", "D");
            if (!t.StoredTunnel.WeeklyCapKill)
                WarnCap(t, t.StoredTunnel.WeeklyUserCapMB,  weekBytes,
                        $"{t.Name}|W|{System.Globalization.ISOWeek.GetYear(now)}W{System.Globalization.ISOWeek.GetWeekOfYear(now):00}", "Weekly", "this week", "W");
            if (!t.StoredTunnel.MonthlyCapKill)
                WarnCap(t, t.StoredTunnel.MonthlyUserCapMB, monthBytes,
                        $"{t.Name}|M|{now:yyyy-MM}", "Monthly", "this month", "M");
        }

        private void WarnCap(TunnelEntryViewModel t, int capMB, long usedBytes,
                             string dedupeKey, string label, string when, string letter)
        {
            if (capMB <= 0) return;                                  // period cap off
            if (usedBytes < (long)capMB * 1_048_576L) return;        // under cap
            if (!_dataCapWarned.Add(dedupeKey)) return;              // already warned this period

            _log.Warn($"{label} data cap reached for {t.Name}: {capMB} MB used {when}.");
            if (_config.Config.ShowTrayPopupOnSwitch)
                (Application.Current as App)?.ShowTrayNotification(
                    new Views.ToastNotification
                    {
                        Category   = Lang.T("ToastCatDataCap"),
                        Primary    = Lang.T("CapWarnPrimary" + letter, t.Name),
                        Secondary  = Lang.T("CapWarnUsed" + letter, capMB),
                        StripColor = "Warning",
                        DurationMs = _config.Config.NotificationDurationSeconds * 1000,
                    });
        }

        // ── Cap enforcement (kill at cap) ─────────────────────────────────────
        /// <summary>Periods (name|letter|instance) the user chose to keep using past the cap.</summary>
        private readonly HashSet<string> _capOverridden = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Periods already auto-disconnected this instance (avoids a double kill/toast).</summary>
        private readonly HashSet<string> _capKilled = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>An over-budget, kill-enabled period that isn't currently overridden.</summary>
        public sealed record CapKillInfo(string Letter, string PeriodWord, long UsedBytes, long CapBytes, string OverrideKey);

        // Historical average per tunnel (bytes/day over the last 365 days, or all history when
        // shorter), cached for a few minutes - it scans the whole history, and a typical day
        // doesn't move second by second.
        private readonly Dictionary<string, (DateTime At, double? Avg, double Span)> _baselineCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan BaselineRefresh = TimeSpan.FromMinutes(5);

        private (double? avg, double span) HistoryBaseline(string name, DateTime nowUtc)
        {
            if (_baselineCache.TryGetValue(name, out var c) && nowUtc - c.At < BaselineRefresh)
                return (c.Avg, c.Span);
            var avg = _history.GetAverageBytesPerDay(name, nowUtc, out var span);
            _baselineCache[name] = (nowUtc, avg, span);
            return (avg, span);
        }

        /// <summary>The tunnel's typical usage per day / week / month in MB (historical average,
        /// rounded up), or null when it has no history - shown in the tunnel editor's greyed cap
        /// boxes while "Use history" is ticked, and used as the starting cap when it's unticked.</summary>
        public (int day, int week, int month)? HistoricalReferenceMB(string name)
        {
            var avg = _history.GetAverageBytesPerDay(name, DateTime.UtcNow, out _);
            if (avg is not double v) return null;
            static int Mb(double bytes) => (int)Math.Ceiling(bytes / 1_048_576.0);
            return (Mb(v), Mb(v * 7), Mb(v * 365.25 / 12));
        }

        private (long day, long week, long month) PeriodUsage(TunnelEntryViewModel vm, DateTime now)
        {
            var dayStart   = now.Date;
            var weekStart  = dayStart.AddDays(-(((int)dayStart.DayOfWeek + 6) % 7));
            var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            long live = vm.IsActive ? vm.SessionBytes : 0;
            var (drx, dtx) = _history.GetUsageInRange(vm.Name, dayStart,   dayStart.AddDays(1));
            var (wrx, wtx) = _history.GetUsageInRange(vm.Name, weekStart,  weekStart.AddDays(7));
            var (mrx, mtx) = _history.GetUsageInRange(vm.Name, monthStart, monthStart.AddMonths(1));
            return (drx + dtx + live, wrx + wtx + live, mrx + mtx + live);
        }

        /// <summary>
        /// Returns the first period whose Kill is on and cap is reached (and not
        /// already overridden this period), or null. Used to gate connects and to
        /// auto-disconnect a running tunnel that crosses the line.
        /// </summary>
        public CapKillInfo? CapKillState(TunnelEntryViewModel vm)  => CapKillCore(vm, respectOverride: true);
        /// <summary>Over-budget kill period ignoring the "ignore this period" override (for diagnostics).</summary>
        private CapKillInfo? CapOverBudget(TunnelEntryViewModel vm) => CapKillCore(vm, respectOverride: false);

        private CapKillInfo? CapKillCore(TunnelEntryViewModel vm, bool respectOverride)
        {
            var st  = vm.StoredTunnel;
            if (!st.DailyCapKill && !st.WeeklyCapKill && !st.MonthlyCapKill) return null;

            var now = DateTime.UtcNow;
            var (day, week, month) = PeriodUsage(vm, now);

            CapKillInfo? Check(bool kill, int capMB, long used, string letter, string word, string instance)
            {
                if (!kill || capMB <= 0) return null;
                long cap = (long)capMB * 1_048_576L;
                if (used < cap) return null;
                string key = $"{vm.Name}|{letter}|{instance}";
                return (respectOverride && _capOverridden.Contains(key)) ? null
                    : new CapKillInfo(letter, word, used, cap, key);
            }

            return Check(st.DailyCapKill,   st.DailyUserCapMB,   day,   "d", "daily",   $"{now:yyyy-MM-dd}")
                ?? Check(st.WeeklyCapKill,  st.WeeklyUserCapMB,  week,  "w", "weekly",  $"{System.Globalization.ISOWeek.GetYear(now)}W{System.Globalization.ISOWeek.GetWeekOfYear(now):00}")
                ?? Check(st.MonthlyCapKill, st.MonthlyUserCapMB, month, "m", "monthly", $"{now:yyyy-MM}");
        }

        /// <summary>Forget any "ignore this period" override and kill marker for a tunnel - called
        /// when its caps are edited, so reconfiguring re-arms enforcement.</summary>
        public void ResetCapEnforcement(string name)
        {
            string prefix = name + "|";
            _capOverridden.RemoveWhere(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            _capKilled.RemoveWhere(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            _capIgnoredLogged.RemoveWhere(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
        private readonly HashSet<string> _capIgnoredLogged = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Mark every currently-over kill period for this tunnel as overridden (ignore the limit).</summary>
        public void OverrideCap(TunnelEntryViewModel vm)
        {
            var now = DateTime.UtcNow;
            var (day, week, month) = PeriodUsage(vm, now);
            var st = vm.StoredTunnel;
            void Maybe(bool kill, int capMB, long used, string letter, string instance)
            {
                if (kill && capMB > 0 && used >= (long)capMB * 1_048_576L)
                    _capOverridden.Add($"{vm.Name}|{letter}|{instance}");
            }
            Maybe(st.DailyCapKill,   st.DailyUserCapMB,   day,   "d", $"{now:yyyy-MM-dd}");
            Maybe(st.WeeklyCapKill,  st.WeeklyUserCapMB,  week,  "w", $"{System.Globalization.ISOWeek.GetYear(now)}W{System.Globalization.ISOWeek.GetWeekOfYear(now):00}");
            Maybe(st.MonthlyCapKill, st.MonthlyUserCapMB, month, "m", $"{now:yyyy-MM}");
        }

        /// <summary>Disconnect an active tunnel that has crossed a kill-enabled cap.</summary>
        private void MaybeKillOnCap(TunnelEntryViewModel t)
        {
            if (!t.IsActive) return;
            var kill = CapKillState(t);
            if (kill == null)
            {
                // Over a kill cap but kept up (the user chose to ignore it this period) - note it
                // once so an "over budget yet connected" tunnel is never a silent mystery.
                var over = CapOverBudget(t);
                if (over != null && _capIgnoredLogged.Add(over.OverrideKey))
                    _log.Info($"{t.Name}: over the {over.PeriodWord} cap but kept connected - limit ignored for this period.");
                return;
            }

            // Enforce the disconnect on every poll while over budget. A WireGuard-for-Windows
            // companion tunnel can be re-activated externally after we drop it, so a one-shot
            // kill would let it drift back up; re-issuing the disconnect keeps it down. The
            // warning + sticky toast still fire only once per period (below).
            t.DisconnectCommand.Execute(null);   // marks intentional → no auto-reconnect
            t.RefreshStatus();                   // reflect the drop in the row immediately
            t.CapKilled = true;                  // row shows a stop marker until the next start

            if (!_capKilled.Add(kill.OverrideKey)) return;   // already announced this period

            _log.Warn($"Data cap reached - disconnecting {t.Name}: {kill.PeriodWord} " +
                      $"{FmtBytes(kill.UsedBytes)} / {FmtBytes(kill.CapBytes)}.");

            // Sticky, interactive confirmation - offer to ignore the cap and reconnect.
            (Application.Current as App)?.ShowTrayNotification(new Views.ToastNotification
            {
                Category     = Lang.T("ToastCatDataCap"),
                Primary      = Lang.T("CapKillPrimary" + kill.Letter.ToUpperInvariant(), t.Name),
                Secondary    = Lang.T("CapUsedThisPeriod", FmtBytes(kill.UsedBytes), FmtBytes(kill.CapBytes)),
                StripColor   = "Danger",
                Interactive  = true,
                ConfirmLabel = Lang.T("CapBtnIgnoreReconnect"),
                CancelLabel  = Lang.T("BtnDismiss"),
                OnConfirm    = () =>
                {
                    OverrideCap(t);
                    t.PendingConnectSource = "Reconnected (cap ignored)";
                    t.ConnectCommand.Execute(null);
                    _log.Info($"Reconnected {t.Name} - {kill.PeriodWord} cap ignored for this period.");
                },
            });
        }

        /// <summary>Interactive toast for an automatic connect blocked by a reached cap.</summary>
        public void ShowCapConnectToast(TunnelEntryViewModel vm, CapKillInfo kill, Action onConnect)
        {
            _log.Info($"Auto-connect held: {vm.Name} is over the {kill.PeriodWord} cap " +
                      $"({FmtBytes(kill.UsedBytes)} / {FmtBytes(kill.CapBytes)}).");
            (Application.Current as App)?.ShowTrayNotification(new Views.ToastNotification
            {
                Category     = Lang.T("ToastCatDataCap"),
                Primary      = Lang.T("CapOverPrimary" + kill.Letter.ToUpperInvariant(), vm.Name),
                Secondary    = Lang.T("CapUsedConnectAnyway", FmtBytes(kill.UsedBytes), FmtBytes(kill.CapBytes)),
                StripColor   = "Danger",
                Interactive  = true,
                ConfirmLabel = Lang.T("BtnConnect"),
                CancelLabel  = Lang.T("BtnCancel"),
                OnConfirm    = () => { OverrideCap(vm); onConnect(); },
                OnCancel     = () => _log.Info($"Auto-connect cancelled for {vm.Name} (over {kill.PeriodWord} cap)."),
            });
        }

        internal static string FmtBytes(long b)
        {
            if (b < 1_048_576)     return $"{b / 1024.0:F0} KB";
            if (b < 1_073_741_824) return $"{b / 1_048_576.0:F1} MB";
            return $"{b / 1_073_741_824.0:F2} GB";
        }

        /// <summary>
        /// Edge-triggered "possible DNS leak" warning. Fires a one-time tray toast + log
        /// line when a tunnel's DNS status first becomes PotentialLeak - but only while the
        /// leak is unmitigated (smart name resolution still enabled). It stays silent once
        /// the machine policy contains the leak, on Secure/NotConfigured/Unknown, and after
        /// the first warning until the status recovers (tracked in <see cref="_dnsLeakWarned"/>).
        /// </summary>
        private void MaybeWarnDnsLeak(TunnelEntryViewModel t, TunnelDll.DnsLeakStatus dns, bool mitigated)
        {
            if (dns != TunnelDll.DnsLeakStatus.PotentialLeak)
            {
                _dnsLeakWarned.Remove(t.Name);   // episode over - re-arm for next time
                return;
            }
            bool wantLog   = _config.Config.DnsLeakWarnLog;
            bool wantToast = _config.Config.DnsLeakWarnToast;
            if (!wantLog && !wantToast)          return;   // both warning channels off
            if (_dnsLeakWarned.Contains(t.Name)) return;   // already warned this episode
            if (mitigated) return;                         // prevention active → contained → no message

            _dnsLeakWarned.Add(t.Name);
            if (wantLog)
                _log.Warn($"Possible DNS leak on {t.Name}: another network adapter has DNS servers. " +
                          "Enable DNS leak protection in Settings → DNS.");
            if (wantToast)
                (Application.Current as App)?.ShowTrayNotification(
                    new Views.ToastNotification
                    {
                        Category   = Lang.T("ToastCatDnsLeak"),
                        Primary    = Lang.T("DnsLeakToastPrimary", t.Name),
                        Secondary  = Lang.T("DnsLeakToastSecondary"),
                        StripColor = "Warning",
                        DurationMs = _config.Config.NotificationDurationSeconds * 1000,
                    });
        }

        // ── Status refresh ────────────────────────────────────────────────────

        public void RefreshTunnelStatus()
        {
            _statusTick++;
            bool doStatsPoll = (_statusTick % StatsPollEveryTicks == 0);

            foreach (var t in TunnelList)
            {
                t.RefreshStatus();
                bool nowActive = t.IsActive;

                if (!nowActive) _dnsLeakWarned.Remove(t.Name);   // re-arm the DNS-leak warning

                if (doStatsPoll)
                {
                    TunnelDll.TunnelStats stats = default;
                    if (nowActive)
                    {
                        // Prefer the WireGuard UAPI pipe (accurate bytes + last handshake);
                        // falls back to the NetworkInterface reading when the pipe isn't readable.
                        stats = TunnelDll.GetStats(t.Name);
                        t.UpdateStats(stats);
                        var dns = TunnelDll.CheckDnsLeak(t.Name);
                        // Prevention state (machine-wide) - a set leak becomes "contained".
                        bool dnsMitigated = Services.DnsLeakService.IsSmartNameResolutionDisabled();
                        t.UpdateDnsStatus(dns, dnsMitigated);
                        MaybeWarnDnsLeak(t, dns, dnsMitigated);
                    }

                    // Data usage per period = closed-session history for the calendar
                    // day / week / month + the current live session. Computed for EVERY
                    // tunnel (not just active) so the row's cap rings stay visible -
                    // greyed - while disconnected, still showing real usage-to-date.
                    var now        = DateTime.UtcNow;
                    var dayStart   = now.Date;                                              // UTC midnight
                    var weekStart  = dayStart.AddDays(-(((int)dayStart.DayOfWeek + 6) % 7)); // Monday
                    var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                    long live = nowActive ? t.SessionBytes : 0;
                    var (drx, dtx) = _history.GetUsageInRange(t.Name, dayStart,   dayStart.AddDays(1));
                    var (wrx, wtx) = _history.GetUsageInRange(t.Name, weekStart,  weekStart.AddDays(7));
                    var (mrx, mtx) = _history.GetUsageInRange(t.Name, monthStart, monthStart.AddMonths(1));
                    long dayTotal   = drx + dtx + live;
                    long weekTotal  = wrx + wtx + live;
                    long monthTotal = mrx + mtx + live;
                    t.UpdateUsage(dayTotal, weekTotal, monthTotal);
                    var (avg, span) = HistoryBaseline(t.Name, now);
                    t.UpdateHistoryBaseline(avg, span);

                    if (nowActive)
                    {
                        MaybeWarnDataCaps(t, dayTotal, weekTotal, monthTotal, now);
                        MaybeKillOnCap(t);   // disconnect if a kill-enabled cap is reached

                        // Local tunnel: if the kernel adapter is gone but we still think
                        // it's connected (IsRunning checks in-memory HashSet only),
                        // the adapter must have dropped (e.g. after sleep/wake).
                        bool localDrop = t.IsLocal && !stats.AdapterFound
                            && t.ConnectedAt.HasValue
                            && (DateTime.UtcNow - t.ConnectedAt.Value).TotalSeconds > 30;
                        if (localDrop && !IsIntentionalDrop(t)
                            && TunnelService.ShouldAutoReconnect(t.StoredTunnel, _config.Config))
                        {
                            TunnelDll.ForceMarkDisconnected(t.Name);
                            t.RefreshStatus(); // now shows disconnected
                            _ = AutoReconnectAsync(t);
                        }
                    }
                }
            }

            var active = TunnelList.FirstOrDefault(t => t.IsActive);
            ActiveTunnelName = active?.Name ?? Lang.T("StatusDisconnected");

            // DNS resolver ownership (§6): while any tunnel is up, its own DNS/NRPT supersedes,
            // so DNS rules are held off the physical NIC. On the falling edge (tunnel released),
            // re-assert the current network's DNS rule.
            bool tunnelOwns = active != null;
            if (tunnelOwns != _tunnelOwnsDns)
            {
                _tunnelOwnsDns = tunnelOwns;
                // Re-assert DNS on either edge: on release the network's rule/default resumes; on
                // connect a manually-forced profile must be re-applied so it wins over the tunnel's
                // own DNS (ApplyPendingDns no-ops back to the tunnel when no profile is forced).
                ApplyPendingDns();
            }

            if (doStatsPoll) UpdateCombinedTraffic();
        }

        /// <summary>
        /// Sums live upload/download bytes across all active tunnels for the combined figure in
        /// the info-panel header; the tooltip lists the per-tunnel breakdown. Hidden when nothing
        /// is active or no traffic has moved yet.
        /// </summary>
        private void UpdateCombinedTraffic()
        {
            long totalTx = 0, totalRx = 0;
            var sb = new System.Text.StringBuilder();
            foreach (var t in TunnelList)
            {
                if (!t.IsActive) continue;
                totalTx += t.TxBytesLive;
                totalRx += t.RxBytesLive;
                sb.AppendLine($"{t.Name}:  ↑ {TunnelEntryViewModel.FormatBytes(t.TxBytesLive)}" +
                              $"  ↓ {TunnelEntryViewModel.FormatBytes(t.RxBytesLive)}");
            }

            if (totalTx > 0 || totalRx > 0)
            {
                CombinedTrafficDisplay = $"↑ {TunnelEntryViewModel.FormatBytes(totalTx)}" +
                                         $"  ↓ {TunnelEntryViewModel.FormatBytes(totalRx)}";
                CombinedTrafficTooltip = sb.ToString().TrimEnd();
                CombinedTrafficVisibility = System.Windows.Visibility.Visible;
            }
            else
            {
                CombinedTrafficVisibility = System.Windows.Visibility.Collapsed;
            }
        }

        /// <summary>
        /// Returns true when the tunnel drop was caused by MasselGUARD itself
        /// (user click, WiFi rule, CLI) - suppresses auto-reconnect in those cases.
        /// Checks the TunnelService intentional-disconnect registry first, then falls
        /// back to the ViewModel's UserDisconnected flag.
        /// </summary>
        private bool IsIntentionalDrop(TunnelEntryViewModel vm) =>
            _tunnels.ConsumeIntentionalDisconnect(vm.Name) || vm.UserDisconnected;

        private int  _endpointTick;
        private bool _checkingEndpoints;
        private readonly HashSet<string> _endpointUnreadable = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Every 5 s: a connected tunnel that stopped answering gets another server address
        /// (setting "EndpointRefresh"). The work blocks, so it runs off the UI thread.</summary>
        private async void CheckEndpoints()
        {
            if (!_config.Config.EndpointRefresh || ++_endpointTick % 5 != 0 || _checkingEndpoints) return;
            if (_lastSnapshot.IsEmpty) return;   // no network at all: nothing to try, and no reason to reconnect
            _checkingEndpoints = true;
            try
            {
                var cfg = _config.Config;
                foreach (var t in TunnelList.Where(x => x.IsActive && x.IsLocal && _tunnels.IsWatchingEndpoint(x.Name)).ToList())
                {
                    var outcome = await System.Threading.Tasks.Task.Run(() => _tunnels.CheckEndpoint(t.StoredTunnel, cfg));
                    if (outcome == EndpointRefresher.Outcome.Unreadable && _endpointUnreadable.Add(t.Name))
                        _log.Warn($"{t.Name}: cannot read the running tunnel, so its server address is not re-checked.");
                    if (outcome != EndpointRefresher.Outcome.NeedsReconnect || !t.IsActive) continue;

                    // Last resort. A reconnect takes the tunnel (and a kill switch) down for a moment: only
                    // with auto-reconnect on, and never when the kill switch is on.
                    bool killSwitch = cfg.KillSwitchMode == "always" || t.StoredTunnel.KillSwitch;
                    if (killSwitch || !TunnelService.ShouldAutoReconnect(t.StoredTunnel, cfg))
                    {
                        _log.Warn($"{t.Name}: the server does not answer on any known address. Disconnect and connect again " +
                                  (killSwitch ? "(not done automatically while the kill switch is on)." : "(auto-reconnect is off)."));
                        continue;
                    }
                    _log.Warn($"{t.Name}: the server does not answer on any known address; reconnecting.");
                    _tunnels.Disconnect(t.StoredTunnel, cfg);
                    _tunnels.ConsumeIntentionalDisconnect(t.Name);
                    t.RefreshStatus();
                    t.PendingConnectSource = "Auto-reconnect";
                    await t.ConnectAsync();
                    if (!t.IsActive) _ = AutoReconnectAsync(t);
                }
            }
            catch (Exception ex) { _log.Debug($"Endpoint check: {ex.Message}"); }
            finally { _checkingEndpoints = false; }
        }

        private const int AutoReconnectMaxAttempts = 3;

        private async System.Threading.Tasks.Task AutoReconnectAsync(TunnelEntryViewModel vm)
        {
            // Guard against concurrent reconnect attempts for the same tunnel.
            lock (_reconnecting)
            {
                if (_reconnecting.Contains(vm.Name)) return;
                _reconnecting.Add(vm.Name);
            }

            try
            {
                for (int attempt = 1; attempt <= AutoReconnectMaxAttempts; attempt++)
                {
                    int delaySec = attempt * 5;   // 5 s, 10 s, 15 s
                    _log.Info($"[AutoReconnect] '{vm.Name}' dropped - reconnecting in {delaySec}s (attempt {attempt}/{AutoReconnectMaxAttempts})…");

                    await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(delaySec));

                    var dispatcher = Application.Current?.Dispatcher;
                    if (dispatcher == null) return;

                    bool abort     = false;
                    bool connected = false;
                    await dispatcher.InvokeAsync(() =>
                    {
                        // Abort if the tunnel came back up on its own, or user disconnected.
                        if (vm.IsActive || IsIntentionalDrop(vm)) { abort = true; connected = vm.IsActive; return; }
                        // Also abort if the setting was switched off while waiting.
                        if (!TunnelService.ShouldAutoReconnect(vm.StoredTunnel, _config.Config)) { abort = true; return; }
                        // Don't auto-reconnect a tunnel that's over a kill-enabled cap.
                        if (CapKillState(vm) != null)
                        {
                            abort = true;
                            _log.Info($"[AutoReconnect] '{vm.Name}' is over its data cap - not reconnecting.");
                            return;
                        }
                    });

                    if (abort)
                    {
                        if (connected)
                            _log.Ok($"[AutoReconnect] '{vm.Name}' reconnected successfully.");
                        return;
                    }

                    // Run the connect on the UI thread and wait for it to actually finish -
                    // firing ConnectCommand and reading IsActive immediately made every
                    // attempt report failure while the connect was still in flight.
                    await await dispatcher.InvokeAsync(() =>
                    {
                        vm.PendingConnectSource = "Auto-reconnect";
                        return vm.ConnectAsync();
                    });
                    connected = vm.IsActive;

                    if (connected)
                    {
                        _log.Ok($"[AutoReconnect] '{vm.Name}' reconnected successfully.");
                        return;
                    }

                    _log.Warn($"[AutoReconnect] '{vm.Name}' - attempt {attempt} failed.");
                }

                _log.Warn($"[AutoReconnect] '{vm.Name}' - giving up after {AutoReconnectMaxAttempts} attempts.");
            }
            finally
            {
                lock (_reconnecting) { _reconnecting.Remove(vm.Name); }
            }
        }

        // ── WiFi ──────────────────────────────────────────────────────────────

        private void OnSsidChanged(string? ssid, bool isOpen)
        {
            _currentSsid = ssid;
            OnPropertyChanged(nameof(CurrentSsidDisplay));

            if (!string.IsNullOrEmpty(ssid))
                _log.Info($"WiFi: {ssid}{(isOpen ? " (open)" : "")}");
            else
                _log.Info("WiFi disconnected");

            var result = _rules.EvaluateWifi(_config.Config, ssid, isOpen);
            ApplyRuleResult(result);
        }

        // ── Toast coalescing ─────────────────────────────────────────────────
        // During a single WiFi-state apply the tunnel action and the DNS action can each want a
        // toast (e.g. on startup: "connected X" then "DNS Y"). While coalescing is on they buffer
        // and FlushCoalescedToasts merges them into ONE notification instead of two stacked pop-ups.
        private bool _coalesceToasts;
        private readonly List<Views.ToastNotification> _toastBuffer = new();

        private void EmitToast(Views.ToastNotification n)
        {
            if (_coalesceToasts) { _toastBuffer.Add(n); return; }
            (Application.Current as App)?.ShowTrayNotification(n);
        }

        private void FlushCoalescedToasts()
        {
            if (_toastBuffer.Count == 0) return;
            Views.ToastNotification n;
            if (_toastBuffer.Count == 1)
            {
                n = _toastBuffer[0];
            }
            else
            {
                // Header = the first (tunnel) toast; append each other toast as a "Category: Primary"
                // line so a startup connect + DNS apply reads as one message.
                var first = _toastBuffer[0];
                var extra = string.Join("\n", _toastBuffer.Skip(1).Select(t => $"{t.Category}: {t.Primary}"));
                n = new Views.ToastNotification
                {
                    Category   = first.Category,
                    Primary    = first.Primary,
                    Secondary  = string.IsNullOrWhiteSpace(first.Secondary) ? extra : first.Secondary + "\n" + extra,
                    StripColor = first.StripColor,
                    DurationMs = first.DurationMs,
                };
            }
            _toastBuffer.Clear();
            (Application.Current as App)?.ShowTrayNotification(n);
        }

        private string? _lastAnnouncedReason;   // the automation decision last shown as a toast: the same one again, with nothing changing, stays quiet

        private void ApplyRuleResult(RuleEngine.RuleResult result)
        {
            if (result.Action == RuleEngine.ActionKind.None) return;
            var cfg = _config.Config;
            // A new decision replaces a retry of the old one; with automation per group (#85) only in its own scope.
            if (!cfg.GroupAutomation || !_autoRetry.IsPending || RetryInScope(cfg, result)) CancelAutomationRetry();

            _log.Info($"Automation: {result.Reason}");

            // Automation per tunnel group (#85): a group marked "not automated" is left alone.
            if (result.Action == RuleEngine.ActionKind.Activate && !GroupScope.MayActivate(cfg, result))
            {
                _log.Info($"Automation: {result.TunnelName} is in group \"{GroupScope.Label(GroupScope.GroupOf(cfg, result.TunnelName))}\", " +
                          "which the automation does not touch - nothing changes.");
                return;
            }

            if (result.Action == RuleEngine.ActionKind.Disconnect)
            {
                // Only the tunnels in the decision's scope (all of them unless automation per group is on, #85).
                var stop = GroupScope.TunnelsToStop(cfg, result, TunnelList.Where(t => t.IsActive).Select(t => t.Name));
                var wasActive = TunnelList.Where(t => t.IsActive && stop.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).ToList();
                foreach (var t in wasActive)
                    t.DisconnectCommand.Execute(null);

                // Same decision again with nothing to do (e.g. the same network back after the PC woke from sleep): no repeat toast.
                bool repeat = wasActive.Count == 0 && result.Reason == _lastAnnouncedReason;
                _lastAnnouncedReason = result.Reason;

                if (_config.Config.ShowTrayPopupOnSwitch && !repeat)
                {
                    int ms = _config.Config.NotificationDurationSeconds * 1000;
                    // Determine category and strip colour from reason
                    bool isRule    = result.Reason.StartsWith("Rule:");
                    bool isOpen    = result.Reason.StartsWith("Open network");
                    bool isDefault = result.Reason.StartsWith("Default");
                    string category  = isRule    ? Lang.T("ToastCatRule")
                                     : isOpen    ? Lang.T("SettingsSectionOpenWifi")
                                     : isDefault ? Lang.T("SettingsSectionDefaultAction")
                                     :             Lang.T("SettingsTabAutomation");
                    string stripKey  = isOpen    ? "Success"
                                     : isDefault ? "Warning"
                                     :             "Accent";
                    EmitToast(
                        new Views.ToastNotification
                        {
                            Category   = category,
                            Primary    = Lang.T("StatusDisconnected"),
                            Secondary  = LocalizeReason(result.Reason),
                            StripColor = stripKey,
                            DurationMs = ms,
                        });
                }
                return;
            }

            // Activate
            var target = TunnelList.FirstOrDefault(t =>
                string.Equals(t.Name, result.TunnelName,
                    StringComparison.OrdinalIgnoreCase));

            if (target == null)
            {
                _log.Warn($"Tunnel not found: {result.TunnelName}");
                return;
            }

            // If a kill-enabled cap is already reached, hold the auto-connect and ask
            // via an interactive toast (Connect / Cancel; defaults to Cancel if ignored).
            var capKill = CapKillState(target);
            if (capKill != null && !target.IsActive)
            {
                ShowCapConnectToast(target, capKill, () => ActivateTarget(target, result.Reason));
                return;
            }

            ActivateTarget(target, result.Reason);
        }

        /// <summary>Stop other tunnels, connect <paramref name="target"/>, and toast the switch.</summary>
        private void ActivateTarget(TunnelEntryViewModel target, string reason)
        {
            // Stop the other tunnels: all of them, or with automation per group (#85) only those of the target's group.
            var cfg = _config.Config;
            var stop = GroupScope.TunnelsToStop(cfg, new RuleEngine.RuleResult(RuleEngine.ActionKind.Activate, target.Name, reason),
                                                TunnelList.Where(t => t.IsActive).Select(t => t.Name));
            var others = TunnelList.Where(t => t.IsActive && t != target && stop.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).ToList();
            // Same decision again and the tunnel is already the only one up in its scope (e.g. the same network back after sleep): no repeat toast.
            bool repeat = target.IsActive && others.Count == 0 && reason == _lastAnnouncedReason;
            _lastAnnouncedReason = reason;
            foreach (var t in others)
                t.DisconnectCommand.Execute(null);

            if (!target.IsActive)
                _ = AutoConnectAsync(target, reason);

            if (_config.Config.ShowTrayPopupOnSwitch && !repeat)
            {
                int ms = _config.Config.NotificationDurationSeconds * 1000;
                bool isRule    = reason.StartsWith("Rule:");
                bool isOpen    = reason.StartsWith("Open network");
                bool isDefault = reason.StartsWith("Default");
                string category = isRule    ? Lang.T("ToastCatRule")
                                : isOpen    ? Lang.T("SettingsSectionOpenWifi")
                                : isDefault ? Lang.T("SettingsSectionDefaultAction")
                                :             Lang.T("SettingsTabAutomation");
                string stripKey = isOpen    ? "Success"
                                : isDefault ? "Warning"
                                :             "Accent";
                EmitToast(
                    new Views.ToastNotification
                    {
                        Category   = category,
                        Primary    = target.Name,
                        Secondary  = LocalizeReason(reason),
                        StripColor = stripKey,
                        DurationMs = ms,
                    });
            }
        }

        // ── Retry of a failed automatic connect (issue #75) ─────────────────────

        private readonly ConnectRetry _autoRetry = new();
        private int  _autoRetryGen;    // bumped by every new decision and manual action: a connect still in flight for an older one must not plan a retry
        private bool _autoRetryBusy;

        /// <summary>Ends a pending retry. Called for every new automation decision and when the user connects or
        /// disconnects a tunnel by hand (their choice wins over the automation's).</summary>
        public void CancelAutomationRetry()
        {
            _autoRetryGen++;
            if (_autoRetry.IsPending) _log.Info($"Automation: no longer retrying {_autoRetry.Tunnel}.");
            _autoRetry.Clear();
        }

        /// <summary>Automation per group (#85): does a new decision concern the tunnel of the pending retry? A connect in the
        /// retry's group, or a disconnect whose scope holds it, replaces the retry; a decision for another group does not.</summary>
        private bool RetryInScope(AppConfig cfg, RuleEngine.RuleResult r) => r.Action switch
        {
            RuleEngine.ActionKind.Activate   => GroupScope.SameGroup(cfg, r.TunnelName, _autoRetry.Tunnel),
            RuleEngine.ActionKind.Disconnect => GroupScope.InDisconnectScope(cfg, r.DisconnectGroup, _autoRetry.Tunnel),
            _                                => false,
        };

        /// <summary>The automatic connect of <paramref name="target"/>; a failure is tried again with growing waits.</summary>
        private async System.Threading.Tasks.Task AutoConnectAsync(TunnelEntryViewModel target, string reason)
        {
            if (!target.IsAvailable) return;
            int gen = _autoRetryGen;
            target.PendingConnectSource = reason;   // tag source for history
            await target.ConnectAsync();
            if (target.IsActive || gen != _autoRetryGen) return;
            PlanAutoRetry(target.Name, reason);
        }

        private void PlanAutoRetry(string tunnel, string reason)
        {
            var wait = _autoRetry.Failed(tunnel, reason, NetworkMatcher.HistoryKey(_lastSnapshot.Primary), DateTime.UtcNow);
            _log.Warn($"Automation: could not connect {tunnel}; trying again in {(int)wait.TotalSeconds} s (attempt {_autoRetry.Failures + 1}).");
        }

        /// <summary>Every second: the next attempt of a failed automatic connect, while its decision still stands.</summary>
        private async void CheckAutoConnectRetry()
        {
            if (_autoRetryBusy || !_autoRetry.IsDue(DateTime.UtcNow)) return;
            var cfg = _config.Config;
            var target = TunnelList.FirstOrDefault(t => string.Equals(t.Name, _autoRetry.Tunnel, StringComparison.OrdinalIgnoreCase));
            // Manual mode, another network (it brings its own decision), the tunnel gone or unavailable, or a tunnel
            // already up (this one after all, or another one): nothing left to retry.
            if (cfg.ManualMode || !_autoRetry.SameNetwork(NetworkMatcher.HistoryKey(_lastSnapshot.Primary)) || _lastSnapshot.IsEmpty
                || target == null || !target.IsAvailable
                || TunnelList.Any(t => (t.IsActive || t.IsConnecting) && GroupScope.SameGroup(cfg, t.Name, target.Name)))   // per group with #85
            { _autoRetry.Clear(); return; }
            if (CapKillState(target) != null)
            {
                _log.Info($"Automation: {target.Name} is over its data cap - not retrying.");
                _autoRetry.Clear();
                return;
            }

            int gen = _autoRetryGen;
            string reason = _autoRetry.Reason;
            _autoRetryBusy = true;
            try
            {
                _log.Info($"Automation: connecting {target.Name} again (attempt {_autoRetry.Failures + 1}).");
                target.PendingConnectSource = reason;
                await target.ConnectAsync();
            }
            finally { _autoRetryBusy = false; }
            if (gen != _autoRetryGen) return;   // a new decision or a manual action came in meanwhile
            if (target.IsActive) { _log.Ok($"Automation: connected {target.Name} after {_autoRetry.Failures} failed attempt(s)."); _autoRetry.Clear(); }
            else PlanAutoRetry(target.Name, reason);
        }

        // ── DNS automation (parallel axis) ────────────────────────────────────

        /// <summary>
        /// Startup crash/reboot recovery: netsh DNS writes persist across an app crash or a
        /// reboot, so restore any override recorded in <c>dns_state.json</c> to its captured
        /// original before we evaluate the current rules. No-op when nothing was left behind.
        /// The matching exit-restore is <see cref="RestoreDnsOverrides"/> (called from App.OnExit).
        /// </summary>
        private void RecoverDnsFromPreviousRun()
        {
            try
            {
                if (_hold != null)
                {
                    // Service mode: a timed override started by an earlier window may still be running in the
                    // service. Pick it up again (countdown + "manual profile" state) and restore the rest.
                    var h = _hold.GetHold();
                    if (h.active && _config.Config.DnsProfiles.Any(p => p.Id == h.profileId))
                    {
                        _manualDnsProfileId = h.profileId;
                        _dnsTemp = TempOverride.Start(h.profileId, TimeSpan.FromSeconds(h.remainingSeconds), DateTime.UtcNow);
                        _log.Info($"DNS: timed override still running in the service ({h.remainingSeconds} s left) - continuing it.");
                    }
                    else if (h.active) _hold.CancelHold();
                    _hold.ReleaseExceptHeld();
                    return;
                }
                int n = _dns.OverrideCount;
                if (n > 0)
                    _log.Warn($"DNS: restoring {n} interface(s) left overridden by a previous run.");
                _dns.RestoreAll();
            }
            catch (Exception ex) { _log.Warn($"DNS: startup restore failed - {ex.Message}"); }
        }

        /// <summary>Restore every DNS override to its captured original. Called from App.OnExit
        /// (the process can exit without <see cref="Dispose"/> running). Idempotent.</summary>
        public void RestoreDnsOverrides()
        {
            // Service mode: a running timed override stays in force (the service ends it on time).
            try { if (_hold != null) _hold.ReleaseExceptHeld(); else _dns.RestoreAll(); } catch { }
        }

        /// <summary>Ends the timed override state, and in service mode the service's hold with it.</summary>
        private void ClearDnsTemp()
        {
            bool wasSet = _dnsTemp.IsSet;
            _dnsTemp = TempOverride.None;
            if (wasSet) { try { _hold?.CancelHold(); } catch { } }
        }

        // Runtime manual DNS override (DNS panel Enable / Disable / Revert-to-default):
        //   null                      → follow automation (rules).
        //   a profile Id              → force that profile (outranks the rule engine AND an active
        //                               tunnel's own DNS - a manual profile wins while connected).
        // (Revert-to-default is a one-shot action - see ManualRevertToDefault - that restores the
        //  interface's pre-override snapshot and clears the override; it isn't a persistent state.)
        // Survives network changes. Runtime-only (resets to automation on restart).
        private string? _manualDnsProfileId;
        /// <summary>The manually-forced DNS profile id, or null when following automation.
        /// Used by the DNS panel to mark the active row.</summary>
        public string? ManualDnsProfileId => _manualDnsProfileId;

        /// <summary>Identity of the DNS resolver last applied by <em>automation</em> (a profile name,
        /// or the "automatic"/"restored" sentinels). Used to fire a tray toast only when automation
        /// actually changes the resolver - even with no tunnel active - and never on every poll.</summary>
        private string? _lastDnsAutoToast;

        // ── Active DNS profile (drives the tray pip + panel/tray "active" marker) ──
        private string? _appliedDnsProfileId;
        /// <summary>Id of the DNS <em>profile</em> currently applied to the active interface -
        /// whether manually enabled OR applied by an automation rule. Null when no MasselGUARD
        /// profile is applied (automatic/DHCP, tunnel-owned DNS, or nothing). The tray submenu and
        /// the main-window DNS panel mark this profile as active.</summary>
        public string? ActiveDnsProfileId => _appliedDnsProfileId;

        /// <summary>True while any MasselGUARD DNS profile is applied. Drives the tray DNS shield.</summary>
        public bool DnsActive => _appliedDnsProfileId != null;

        /// <summary>Record which profile is applied and, on a real change, refresh the tray shield
        /// and the main-window DNS panel so the "active" marker tracks automation, not just manual.</summary>
        private void SetActiveDns(string? profileId)
        {
            if (string.Equals(_appliedDnsProfileId, profileId, StringComparison.Ordinal)) return;
            _appliedDnsProfileId = profileId;
            if (profileId != null)   // a hit, like a rule's counter: the profile became the applied one
            {
                var p = _config.Config.DnsProfiles.FirstOrDefault(x => x.Id == profileId);
                if (p != null) { p.ActivationCount++; try { _config.Save(); } catch { /* best-effort */ } }
            }
            (Application.Current as App)?.OnDnsStateChanged();
        }

        /// <summary>Enable: manually force a DNS profile (sticky, overrides rules AND any active
        /// tunnel's own DNS) until Disable / Revert-to-default.</summary>
        public bool ManualApplyDns(DnsProfile profile)
        {
            ClearDnsTemp();   // a plain Enable is sticky: it cancels any running timed override
            _manualDnsProfileId = profile.Id;
            _log.Ok($"DNS: manually enabled '{profile.Name}' (overrides tunnel).");
            ApplyPendingDns();
            return true;
        }

        // ── Timed DNS override ("use Google for 1 minute") ────────────────────
        // A manual Enable that reverts by itself. Runtime only, absolute UTC end time (Models.TempOverride).
        private TempOverride _dnsTemp = TempOverride.None;

        /// <summary>True while a timed DNS override is running.</summary>
        public bool DnsTempActive => _dnsTemp.IsActive(DateTime.UtcNow);

        /// <summary>Id of the profile under a timed override, or null.</summary>
        public string? DnsTempProfileId => DnsTempActive ? _dnsTemp.Id : null;

        /// <summary>"0:42" - the time left, for the footer chip.</summary>
        public string DnsTempRemainingText => _dnsTemp.FormatRemaining(DateTime.UtcNow);

        /// <summary>Use <paramref name="profile"/> for <paramref name="duration"/>, then return to what
        /// automation would apply. Same effect as Enable (overrides rules and a tunnel's DNS) plus the timer.
        /// Does nothing when the option is switched off in Settings.</summary>
        public bool UseDnsTemporarily(DnsProfile profile, TimeSpan duration)
        {
            if (!_config.Config.DnsTempOverrideEnabled || !_config.Config.EnableDns) return false;
            if (!ManualApplyDns(profile)) return false;   // (this clears any earlier timer)
            _dnsTemp = TempOverride.Start(profile.Id, duration, DateTime.UtcNow);
            // Service mode: the service also holds it, so it ends on time even if this window closes.
            try { _hold?.RegisterHold(profile.Id, DnsTargets().Where(g => g != Guid.Empty).ToList(), (int)Math.Ceiling(duration.TotalSeconds)); } catch { }
            _log.Ok($"DNS: using '{profile.Name}' for {FormatDuration(duration)} (until {DateTime.Now.Add(duration):HH:mm:ss}), then back to automatic.");
            ToastBypass(profile.Name, Lang.T("ToastBypassUntil", DateTime.Now.Add(duration).ToString("HH:mm:ss")));
            return true;
        }

        /// <summary>Called every second: ends an expired timed override by clearing the manual choice, which
        /// restores the interface and lets automation re-apply its own profile.</summary>
        private void CheckDnsTemp()
        {
            if (!_dnsTemp.HasExpired(DateTime.UtcNow)) return;
            var name = _config.Config.DnsProfiles.FirstOrDefault(p => p.Id == _dnsTemp.Id)?.Name ?? "profile";
            ManualDisable(announce: false);   // also clears _dnsTemp; the "ended" message below replaces the "stopped" one
            _log.Ok($"DNS: temporary override of '{name}' ended, back to automatic.");
            ToastBypass(Lang.T("ToastBypassEnded"), Lang.T("ToastBypassBack"));
            (Application.Current as App)?.OnDnsStateChanged();
        }

        private static string FormatDuration(TimeSpan d) =>
            d.TotalSeconds < 60 ? $"{(int)d.TotalSeconds} seconds"
            : d.TotalMinutes < 2 ? "1 minute"
            : $"{(int)d.TotalMinutes} minutes";

        /// <summary>Disable: clear the manual override so automation takes back over (or, when
        /// automation is off, restores the network's own resolver).</summary>
        public void ManualDisable(bool announce = true)
        {
            bool wasTimed = _dnsTemp.IsSet;
            ClearDnsTemp();
            _manualDnsProfileId = null;
            _log.Ok("DNS: manual override cleared - following automation.");
            // Undo what the manual override wrote to the physical NIC first - it forces a static
            // resolver even while a tunnel owns DNS, and ApplyPendingDns alone can't clear it (it
            // returns early when a tunnel owns resolution or when no rule result is pending, e.g.
            // right after Revert-to-default). Clearing the marker here is what makes ONE click
            // enough; automation then re-applies its own profile below if it has one.
            foreach (var guid in DnsTargets())
                if (guid != Guid.Empty && _dns.HasOverride(guid)) _dns.Restore(guid);
            RecordDnsDefaultResolver();
            SetActiveDns(null);
            _lastDnsAutoToast = null;   // let automation announce whatever it re-applies
            ApplyPendingDns();
            if (announce && wasTimed) ToastBypass(Lang.T("ToastBypassStopped"), Lang.T("ToastBypassBack"));
        }

        /// <summary>The tray message for the timed DNS override (started, stopped, ended): it is something the user did,
        /// so it confirms the action. Follows the same "pop-up on switch" preference as the automation messages.</summary>
        private void ToastBypass(string primary, string secondary)
        {
            if (!_config.Config.ShowTrayPopupOnSwitch) return;
            EmitToast(new Views.ToastNotification
            {
                Category   = Lang.T("ToastCatDnsBypass"),
                Primary    = primary,
                Secondary  = secondary,
                StripColor = "Accent",
                DurationMs = _config.Config.NotificationDurationSeconds * 1000,
            });
        }

        /// <summary>Revert to default: undo any DNS override and restore the interface to the exact
        /// settings captured before MasselGUARD first touched it (so a NIC that was on "obtain DNS
        /// automatically" goes back to DHCP, not a forced static server). Clears the manual override
        /// and any pending rule action so nothing re-applies. Runs even while a tunnel is connected -
        /// a manually-enabled profile may have written a static resolver to the physical NIC, and that
        /// override must be undone regardless of tunnel ownership.</summary>
        public void ManualRevertToDefault()
        {
            ClearDnsTemp();
            _manualDnsProfileId = null;   // stop forcing anything
            _pendingDnsByGuid.Clear();    // and don't let a stale rule result re-apply on the next poll
            foreach (var guid in DnsTargets())
                if (guid != Guid.Empty) _dns.Restore(guid);   // put back exactly what was there before
            RecordDnsDefaultResolver();
            SetActiveDns(null);           // no MasselGUARD profile applied any more - clear the marker
            _log.Ok("DNS: reverted to previous settings.");
        }

        /// <summary>Adapters DNS actions are written to: every connected adapter of the last snapshot
        /// (Wi-Fi and wired), or the WLAN adapter before the first snapshot exists.</summary>
        private List<Guid> DnsTargets()
        {
            var list = new List<Guid>();
            foreach (var a in _lastSnapshot.Adapters)
                if (Guid.TryParse(a.AdapterId, out var g) && g != Guid.Empty) list.Add(g);
            if (list.Count == 0)
            {
                var w = _wifi.CurrentInterfaceGuid;
                if (w != Guid.Empty) list.Add(w);
            }
            return list;
        }

        private string AdapterName(Guid guid) =>
            _lastSnapshot.Adapters.FirstOrDefault(a => Guid.TryParse(a.AdapterId, out var g) && g == guid)?.AdapterName
            ?? guid.ToString("B");

        /// <summary>
        /// Write the last-evaluated DNS action to each connected adapter (or just <paramref name="only"/>)
        /// - unless a tunnel currently owns resolution (its own DNS/NRPT supersedes), in which case the
        /// action is held and re-asserted from <see cref="RefreshTunnelStatus"/> when the tunnel drops.
        /// "None" restores any prior override so an unmatched network gets its own DNS back. The marker,
        /// toast and history follow the PRIMARY adapter; the others are applied quietly.
        /// </summary>
        private void ApplyPendingDns(IReadOnlyCollection<Guid>? only = null)
        {
            var targets = DnsTargets();
            if (only != null) targets = targets.Where(only.Contains).ToList();
            if (targets.Count == 0) return;   // no connected interface to target right now

            var primary = PrimaryInterfaceGuid;
            string families = _config.Config.DnsAddressFamilies;

            // A manually-forced PROFILE (Enable) outranks everything, including an active tunnel's
            // own DNS - the user explicitly picked this resolver, so honour it even while connected.
            if (_manualDnsProfileId != null && _manualDnsProfileId != DnsProfile.AutomaticId)
            {
                var mp = _config.Config.DnsProfiles.FirstOrDefault(p =>
                    string.Equals(p.Id, _manualDnsProfileId, StringComparison.Ordinal));
                if (mp != null)
                {
                    foreach (var g in targets) _dns.ApplyProfile(g, mp, families);
                    RecordDnsHistory(mp.Name);
                    _lastDnsAutoToast = null;   // manual override in force - re-announce when automation resumes
                    SetActiveDns(mp.Id);
                    return;
                }
                _manualDnsProfileId = null;   // referenced profile was deleted - drop it, fall through
            }

            // Otherwise an active tunnel owns resolution - its DNS/NRPT supersedes, so the rule action
            // is held and re-asserted on the tunnel's falling edge. (A manual profile above already
            // won; Revert-to-default is handled separately in ManualRevertToDefault, not here.)
            if (_tunnelOwnsDns)
            {
                RecordDnsHistory(null);   // tunnel owns resolution - no profile band
                _lastDnsAutoToast = null; // tunnel owns DNS - re-announce automation on its falling edge
                SetActiveDns(null);       // the tunnel's own DNS isn't a MasselGUARD profile - no marker
                return;                   // hold the rule action
            }

            // No tunnel: a forced system/DHCP default (legacy AutomaticId state) applies.
            if (_manualDnsProfileId == DnsProfile.AutomaticId)
            {
                foreach (var g in targets) _dns.SetAutomatic(g, families);   // forced system/DHCP default
                RecordDnsDefaultResolver();          // show the actual server (e.g. 1.1.1.1)
                _lastDnsAutoToast = null;            // manual default in force - re-announce on resume
                SetActiveDns(null);                  // "automatic/DHCP" is not a profile - no marker
                return;
            }

            foreach (var guid in targets)
            {
                if (!_pendingDnsByGuid.TryGetValue(guid, out var result)) continue;
                // The marker / toast / history follow the primary adapter; with a single target that is it.
                bool lead   = targets.Count == 1 || guid == primary;
                string who  = _lastSnapshot.Adapters.Count > 1 ? $" ({AdapterName(guid)})" : "";

                switch (result.Action)
                {
                    case DnsPolicy.DnsActionKind.Apply:
                        var profile = _config.Config.DnsProfiles.FirstOrDefault(p =>
                            string.Equals(p.Id, result.ProfileId, StringComparison.Ordinal));
                        if (profile == null) { _log.Warn($"DNS: profile '{result.ProfileId}' not found."); continue; }
                        _log.Info($"DNS{who}: {result.Reason}");
                        _dns.ApplyProfile(guid, profile, families);
                        if (!lead) break;
                        RecordDnsHistory(profile.Name);
                        MaybeToastDnsAuto($"prof:{profile.Name}", profile.Name, result.Reason);
                        SetActiveDns(profile.Id);
                        break;

                    case DnsPolicy.DnsActionKind.Automatic:
                        _log.Info($"DNS{who}: {result.Reason}");
                        _dns.SetAutomatic(guid, families);
                        if (!lead) break;
                        RecordDnsDefaultResolver();   // show the actual server in use
                        MaybeToastDnsAuto("auto", Lang.T("DnsSystemDefaultDhcp"), result.Reason);
                        SetActiveDns(null);
                        break;

                    default: // None - hand the network back its own resolver if we had overridden it.
                        if (_dns.HasOverride(guid))
                        {
                            _log.Info($"DNS{who}: no matching rule - restoring the network's own resolver.");
                            _dns.Restore(guid);
                            if (lead) MaybeToastDnsAuto("restored", Lang.T("DnsNetworkDefaultRestored"), result.Reason);
                        }
                        else if (lead)
                        {
                            // Nothing was overridden - the network's own resolver already stands. Record
                            // the state so a later automation change is what triggers the next toast.
                            _lastDnsAutoToast = "none";
                        }
                        if (!lead) break;
                        RecordDnsDefaultResolver();   // show the network's own DNS server (e.g. 1.1.1.1)
                        SetActiveDns(null);
                        break;
                }
            }
        }

        /// <summary>Translate a RuleEngine / DnsPolicy reason for display. Reasons are built in English
        /// ("&lt;head&gt;[: subject][ → tail]") and stay English in the log and history; the known head
        /// and tail phrases are swapped here, names (SSID, tunnel, profile) are kept as-is.</summary>
        internal static string LocalizeReason(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return reason;
            // Automation per group (#85): GroupScope.ScopeSuffix adds " (group X)" / " (tunnels without a group)" at the end.
            string scope = "";
            var sm = System.Text.RegularExpressions.Regex.Match(reason, @" \((group (?<g>.+)|tunnels without a group)\)$");
            if (sm.Success)
            {
                scope = " (" + (sm.Groups["g"].Success ? Lang.T("ReasonScopeGroup", sm.Groups["g"].Value) : Lang.T("ReasonScopeNoGroup")) + ")";
                reason = reason[..sm.Index];
            }
            return LocalizeReasonCore(reason) + scope;
        }

        private static string LocalizeReasonCore(string reason)
        {
            string head = reason, tail = null!;
            int arrow = reason.LastIndexOf(" → ", StringComparison.Ordinal);
            if (arrow >= 0) { head = reason[..arrow]; tail = reason[(arrow + 3)..]; }

            head = head switch
            {
                "Default action: disconnect"        => Lang.T("ReasonDefaultDisconnect"),
                "Default action on WiFi disconnect" => Lang.T("ReasonDefaultOnWifiLost"),
                "Schedule window ended"             => Lang.T("ReasonScheduleEnded"),
                "Open network protection"           => Lang.T("BehaviourOpenProtection"),
                "Open network"                      => Lang.T("ReasonOpenNetwork"),
                "Default DNS"                       => Lang.T("ReasonDefaultDns"),
                "No matching rule"                  => Lang.T("ReasonNoMatch"),
                _ => head.StartsWith("Default action: activate ", StringComparison.Ordinal)
                        ? Lang.T("ReasonDefaultActivate", head["Default action: activate ".Length..])
                   : head.StartsWith("Rule: ", StringComparison.Ordinal)
                        ? Lang.T("ReasonRule") + ": " + head["Rule: ".Length..]
                   : head.StartsWith("Schedule: ", StringComparison.Ordinal)
                        ? Lang.T("ReasonSchedule") + ": " + head["Schedule: ".Length..]
                   : head.StartsWith("Untrusted network: ", StringComparison.Ordinal)
                        ? Lang.T("ReasonUntrusted") + ": " + head["Untrusted network: ".Length..]
                   : head.StartsWith("Trusted network: ", StringComparison.Ordinal)
                        ? Lang.T("ReasonTrusted") + ": " + head["Trusted network: ".Length..]
                   : head,
            };
            if (tail == null) return head;
            tail = tail switch
            {
                "disconnect"       => Lang.T("ReasonTailDisconnect"),
                "no DNS change"    => Lang.T("ReasonTailNoDnsChange"),
                "automatic (DHCP)" => Lang.T("DnsSystemDefaultDhcp"),
                _                  => tail,
            };
            return head + " → " + tail;
        }

        /// <summary>Fire a tray toast when <em>automation</em> changes the active DNS resolver - even
        /// with no tunnel active. Deduped on <paramref name="identity"/> so it announces a change once,
        /// not on every network poll, and gated by the same "notify on switch" setting as tunnel toasts.</summary>
        private void MaybeToastDnsAuto(string identity, string primary, string reason)
        {
            if (_lastDnsAutoToast == identity) return;   // no change since the last automation apply
            _lastDnsAutoToast = identity;

            if (!_config.Config.ShowTrayPopupOnSwitch) return;

            bool isOpen    = reason.StartsWith("Open network");
            bool isDefault = reason.StartsWith("Default");
            string category = reason.StartsWith("Rule:")            ? Lang.T("ToastCatDnsRule")
                            : isOpen                                 ? "DNS · " + Lang.T("ReasonOpenNetwork")
                            : reason.StartsWith("Schedule:")         ? Lang.T("ToastCatDnsSchedule")
                            : reason.StartsWith("Trusted network")   ? "DNS · " + Lang.T("ReasonTrusted")
                            : reason.StartsWith("Untrusted network") ? "DNS · " + Lang.T("ReasonUntrusted")
                            : isDefault                              ? Lang.T("ToastCatDnsDefault")
                            :                                          Lang.T("WizSumDnsAutomation");
            string stripKey = isOpen ? "Success" : isDefault ? "Warning" : "Accent";

            EmitToast(
                new Views.ToastNotification
                {
                    Category   = category,
                    Primary    = primary,
                    Secondary  = LocalizeReason(reason),
                    StripColor = stripKey,
                    DurationMs = _config.Config.NotificationDurationSeconds * 1000,
                });
        }

        /// <summary>Record which DNS profile is active (or none) for the in-chart history band,
        /// when <see cref="AppConfig.StoreDnsHistory"/> is on.</summary>
        private void RecordDnsHistory(string? name)
        {
            if (!_config.Config.StoreDnsHistory) return;
            if (string.IsNullOrEmpty(name)) _history.RecordDnsDeactivate();
            else                            _history.RecordDnsActivate(name);
        }

        /// <summary>Record the interface's *actual* resolver (e.g. "1.1.1.1") for the band when no
        /// MasselGUARD profile is active - so the DNS layer always shows the real server in use.
        /// Falls back to deactivate if the resolver can't be read.</summary>
        private void RecordDnsDefaultResolver()
        {
            if (!_config.Config.StoreDnsHistory) return;
            var ip = CurrentInterfaceResolver();
            if (string.IsNullOrEmpty(ip)) _history.RecordDnsDeactivate();
            else                          _history.RecordDnsActivate(ip);
        }

        /// <summary>The current WiFi interface's primary DNS server address, or null.</summary>
        private string? CurrentInterfaceResolver()
        {
            try
            {
                var id = PrimaryInterfaceGuid.ToString("B");
                var ni = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
                return ni?.GetIPProperties().DnsAddresses.FirstOrDefault()?.ToString();
            }
            catch { return null; }
        }

        // ── Schedule (time-based rules) ───────────────────────────────────────

        private string? _scheduleActiveTunnel;
        private int     _lastScheduleMinute = -1;

        /// <summary>
        /// Time-rule scheduler. Invoked every second from the status poll but acts
        /// only when the wall-clock minute changes. Activates a schedule rule's tunnel
        /// when its window opens, and disconnects the schedule-driven tunnel when the
        /// window closes. Explicit WiFi rules and manual actions can still override.
        /// </summary>
        public void CheckSchedules()
        {
            var now = DateTime.Now;
            if (now.Minute == _lastScheduleMinute) return;
            _lastScheduleMinute = now.Minute;

            if (_config.Config.ManualMode) return;

            var r = _rules.EvaluateSchedules(_config.Config, now);

            switch (r.Action)
            {
                case RuleEngine.ActionKind.Activate:
                    if (!string.Equals(_scheduleActiveTunnel, r.TunnelName,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        _scheduleActiveTunnel = r.TunnelName;
                        ApplyRuleResult(r);
                    }
                    break;

                case RuleEngine.ActionKind.Disconnect:
                    _scheduleActiveTunnel = null;
                    ApplyRuleResult(r);
                    break;

                default: // None - no schedule window currently open
                    if (_scheduleActiveTunnel != null)
                    {
                        // With automation per group (#85) only the group of the tunnel the schedule brought up.
                        var cfg = _config.Config;
                        string? scope = cfg.GroupAutomation ? GroupScope.GroupOf(cfg, _scheduleActiveTunnel) : null;
                        _scheduleActiveTunnel = null;
                        ApplyRuleResult(new RuleEngine.RuleResult(
                            RuleEngine.ActionKind.Disconnect, null, "Schedule window ended" + GroupScope.ScopeSuffix(cfg, scope), null, scope));
                    }
                    break;
            }
        }

        // ── Log ───────────────────────────────────────────────────────────────

        private void OnLogEntry(LogEntry entry)
        {
            Application.Current?.Dispatcher.Invoke(() =>
                LogEntries.Add(new LogEntryViewModel(entry)));
        }

        // ── Command implementations ───────────────────────────────────────────

        private void DoAddTunnel()
        {
            // Request raised to View via event / dialog service
            AddTunnelRequested?.Invoke();
        }

        private void DoEditTunnel()
        {
            if (SelectedTunnel == null) return;
            EditTunnelRequested?.Invoke(SelectedTunnel.StoredTunnel);
        }

        private void DoDeleteTunnel()
        {
            if (SelectedTunnel == null) return;
            DeleteTunnelRequested?.Invoke(SelectedTunnel.StoredTunnel);
        }

        private void DoQuickConnect()  => QuickConnectRequested?.Invoke();
        private void DoOpenSettings()  => OpenSettingsRequested?.Invoke();

        private void DoExportLog()
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title      = Lang.T("ExportLogDialogTitle"),
                Filter     = Lang.T("TextFilesFilter") + " (*.txt)|*.txt",
                FileName   = $"MasselGUARD-log-{DateTime.Now:yyyyMMdd}",
                DefaultExt = ".txt",
            };
            if (dlg.ShowDialog() == true)
                _log.ExportToFile(dlg.FileName);
        }

        // ── Events raised to View ─────────────────────────────────────────────
        public event Action?                 AddTunnelRequested;
        public event Action<StoredTunnel>?   EditTunnelRequested;
        public event Action<StoredTunnel>?   DeleteTunnelRequested;
        public event Action?                 QuickConnectRequested;
        public event Action?                 OpenSettingsRequested;
        /// <summary>Fires every second on the UI thread - MainWindow uses this to update status bar labels.</summary>
        public event Action?                 StatusTick;

        // ── IDisposable ───────────────────────────────────────────────────────
        public void Dispose()
        {
            _timer.Stop();
            _disconnectDebounce?.Dispose();
            // Never leave a DNS override stranded on an interface after we exit.
            try { _dns.RestoreAll(); } catch { }
            _log.EntryAdded -= OnLogEntry;
        }
    }
}
