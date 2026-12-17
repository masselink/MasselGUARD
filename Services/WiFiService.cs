using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MasselGUARD.Services
{
    /// <summary>
    /// WiFi monitoring via wlanapi.dll.
    /// Fires SsidChanged(ssid, isOpen) on every network change.
    /// On ACM_CONNECTED the SSID is read from the notification payload first;
    /// if that fails it retries WlanQueryInterface up to 5 × 200 ms.
    /// </summary>
    public class WiFiService : IDisposable
    {
        // ── P/Invoke ──────────────────────────────────────────────────────────
        [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(
            uint dwClientVersion, IntPtr pReserved,
            out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

        [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(
            IntPtr hClientHandle, IntPtr pReserved);

        [DllImport("wlanapi.dll")] private static extern uint WlanRegisterNotification(
            IntPtr hClientHandle, uint dwNotifSource, bool bIgnoreDuplicate,
            WlanNotifCallback funcCallback, IntPtr pCallbackContext,
            IntPtr pReserved, out uint pdwPrevNotifSource);

        [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(
            IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

        [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(
            IntPtr hClientHandle, ref Guid pInterfaceGuid, uint OpCode,
            IntPtr pReserved, out uint pdwDataSize, out IntPtr ppData,
            IntPtr pWlanOpcodeValueType);

        [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr p);

        [DllImport("wlanapi.dll")] private static extern uint WlanScan(
            IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pDot11Ssid, IntPtr pIeData, IntPtr pReserved);

        [DllImport("wlanapi.dll")] private static extern uint WlanGetAvailableNetworkList(
            IntPtr hClientHandle, ref Guid pInterfaceGuid, uint dwFlags, IntPtr pReserved, out IntPtr ppAvailableNetworkList);

        private delegate void WlanNotifCallback(IntPtr pData, IntPtr pCtx);

        // ── ACM notification codes ────────────────────────────────────────────
        private const uint WLAN_NOTIFICATION_SOURCE_ACM = 8;
        private const int  ACM_CONNECTED          = 9;
        private const int  ACM_DISCONNECTED        = 10;
        private const int  ACM_CONNECTION_COMPLETE = 20;
        private const uint WLAN_INTF_OPCODE_CURRENT_CONNECTION = 7;

        // ── WLAN_NOTIFICATION_DATA layout (offsets in bytes) ──────────────────
        // +0  NotificationSource (DWORD)
        // +4  NotificationCode   (DWORD)
        // +8  InterfaceGuid      (GUID, 16 bytes)
        // +24 dwDataSize         (DWORD)
        // +28 pData              (POINTER - points to WLAN_MSM_NOTIFICATION_DATA or similar)
        // For ACM_CONNECTED the pData pointer holds WLAN_CONNECTION_NOTIFICATION_DATA:
        //   +0  wlanConnectionMode (DWORD)
        //   +4  strProfileName[256] (512 bytes of WCHARs)
        //   +516 dot11Ssid:
        //     +516 uSSIDLength (DWORD)
        //     +520 ucSSID[32]
        //   +552 dot11BssType (DWORD)
        //   +556 bSecurityEnabled (BOOL)
        //   +560 wlanReasonCode (DWORD)
        // Total WLAN_CONNECTION_NOTIFICATION_DATA = 564 bytes

        // ── State ─────────────────────────────────────────────────────────────
        private IntPtr _handle = IntPtr.Zero;
        private WlanNotifCallback? _cb; // must be field - GC must not collect it
        private string? _lastFiredSsid = "##INIT##"; // sentinel so first event always fires

        public string? CurrentSsid   { get; private set; }
        public bool    IsOpenNetwork { get; private set; }
        /// <summary>GUID of the currently connected WLAN adapter (Guid.Empty when none).
        /// Used by DNS automation to target this exact interface.</summary>
        public Guid    CurrentInterfaceGuid { get; private set; }

        /// <summary>Fired on a thread-pool thread. Handlers must marshal to UI if needed.</summary>
        public event Action<string?, bool>? SsidChanged;

        // ── Start ─────────────────────────────────────────────────────────────
        public void Start()
        {
            if (_handle != IntPtr.Zero) return;
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out _handle) != 0)
            {
                _handle = IntPtr.Zero;
                return;
            }
            _cb = OnNotification;
            WlanRegisterNotification(_handle, WLAN_NOTIFICATION_SOURCE_ACM,
                true, _cb, IntPtr.Zero, IntPtr.Zero, out _);
        }

        // ── Notification handler (runs on WLAN thread pool) ───────────────────
        private void OnNotification(IntPtr pData, IntPtr pCtx)
        {
            try
            {
                int code = Marshal.ReadInt32(pData, 4);

                if (code == ACM_DISCONNECTED)
                {
                    FireIfChanged(null, false);
                    return;
                }

                if (code is ACM_CONNECTED or ACM_CONNECTION_COMPLETE)
                {
                    string? ssid   = null;
                    bool    isOpen = false;
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        if (attempt > 0) System.Threading.Thread.Sleep(200);
                        var (q, o) = ReadCurrentSsidFromApi();
                        if (!string.IsNullOrEmpty(q)) { ssid = q; isOpen = o; break; }
                    }

                    if (!string.IsNullOrEmpty(ssid))
                        FireIfChanged(ssid, isOpen);
                }
            }
            catch { }
        }

        /// <summary>
        /// Only fires SsidChanged when the SSID actually changes.
        /// Prevents duplicate events from ACM_CONNECTED + ACM_CONNECTION_COMPLETE
        /// or multiple rapid notifications for the same network.
        /// </summary>
        private void FireIfChanged(string? ssid, bool isOpen)
        {
            // Normalise null and empty to null
            if (string.IsNullOrEmpty(ssid)) ssid = null;

            // Same SSID as last fired - swallow the duplicate
            if (ssid == _lastFiredSsid) return;

            _lastFiredSsid = ssid;
            CurrentSsid    = ssid;
            IsOpenNetwork  = isOpen;
            SsidChanged?.Invoke(ssid, isOpen);
        }

        // ── Public query ──────────────────────────────────────────────────────
        public (string? ssid, bool isOpen) QueryCurrentSsid()
        {
            if (_handle == IntPtr.Zero) return (null, false);
            var r = ReadCurrentSsidFromApi();
            if (!string.IsNullOrEmpty(r.ssid))
            {
                CurrentSsid   = r.ssid;
                IsOpenNetwork = r.isOpen;
            }
            return r;
        }

        // ── Core WlanQueryInterface reader ────────────────────────────────────
        private (string? ssid, bool isOpen) ReadCurrentSsidFromApi()
        {
            if (_handle == IntPtr.Zero) return (null, false);

            if (WlanEnumInterfaces(_handle, IntPtr.Zero, out var ifList) != 0)
                return (null, false);

            try
            {
                int count = Marshal.ReadInt32(ifList, 0);
                for (int i = 0; i < count; i++)
                {
                    IntPtr entry = ifList + 8 + i * 532;
                    var    guid  = Marshal.PtrToStructure<Guid>(entry);

                    if (WlanQueryInterface(_handle, ref guid,
                        WLAN_INTF_OPCODE_CURRENT_CONNECTION,
                        IntPtr.Zero, out _, out var data, IntPtr.Zero) != 0)
                        continue;

                    try
                    {
                        // WLAN_CONNECTION_ATTRIBUTES
                        // +0   isState (1 = connected)
                        // +520 uSSIDLength
                        // +524 ucSSID[32]
                        // +556 BSS type, +560 BSSID, +568 PHY type, +572 PHY index, +576 signal quality, +580 rx, +584 tx
                        // +588 bSecurityEnabled, +592 bOneXEnabled, +596 auth algorithm, +600 cipher algorithm
                        int isState = Marshal.ReadInt32(data, 0);
                        if (isState != 1) { WlanFreeMemory(data); continue; }

                        int    len = Math.Clamp(Marshal.ReadInt32(data, 520), 0, 32);
                        byte[] buf = new byte[len];
                        if (len > 0) Marshal.Copy(data + 524, buf, 0, len);
                        string ssid   = Encoding.UTF8.GetString(buf).TrimEnd('\0');
                        // open = no security. (Offset 576 is the signal quality, non-zero whenever connected: every network looked secured.)
                        bool   isOpen = Marshal.ReadInt32(data, 588) == 0
                                        || (Marshal.ReadInt32(data, 596) == 1 && Marshal.ReadInt32(data, 600) == 0);   // 802.11 open auth, no cipher
                        WlanFreeMemory(data);

                        if (!string.IsNullOrEmpty(ssid))
                        {
                            // Remember the connected adapter's GUID so DNS automation can target
                            // this exact interface (see DnsService). Stable across SSID changes
                            // on the same radio.
                            CurrentInterfaceGuid = guid;
                            return (ssid, isOpen);
                        }
                    }
                    catch { WlanFreeMemory(data); }
                }
            }
            finally { WlanFreeMemory(ifList); }

            return (null, false);
        }

        // ── Nearby networks (issue #86) ───────────────────────────────────────

        /// <summary>Result of <see cref="ScanNearby"/>: the SSIDs in range, or null with the reason when the list
        /// cannot be read (then a "nearby" condition is unknown, not "absent").</summary>
        public sealed record NearbyScan(IReadOnlyList<string>? Ssids, string? Problem, bool LocationBlocked = false);

        private const uint ERROR_ACCESS_DENIED = 5;
        private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(60);
        private DateTime _lastScanRequest = DateTime.MinValue;
        private readonly object _scanLock = new();

        /// <summary>The Wi-Fi networks in range on every WLAN adapter (connected or not). Asks Windows for a fresh scan
        /// at most once a minute (<c>WlanScan</c> is asynchronous: its result shows up in a later read); the list itself
        /// comes from <c>WlanGetAvailableNetworkList</c>. Recent Windows 11 refuses both with "access denied" when
        /// Location is off for apps; that is reported as <see cref="NearbyScan.LocationBlocked"/>. No WLAN service,
        /// no Wi-Fi adapter or an adapter that is not ready (radio off) give a null list too.</summary>
        public NearbyScan ScanNearby()
        {
            lock (_scanLock)
            {
                if (_handle == IntPtr.Zero) Start();
                if (_handle == IntPtr.Zero) return new(null, "the WLAN service is not available");

                if (WlanEnumInterfaces(_handle, IntPtr.Zero, out var ifList) != 0)
                    return new(null, "the Wi-Fi adapters could not be listed");
                var ssids = new List<string>();
                bool anyRead = false, denied = false;
                try
                {
                    bool rescan = DateTime.UtcNow - _lastScanRequest >= ScanInterval;
                    int count = Marshal.ReadInt32(ifList, 0);
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr entry = ifList + 8 + i * 532;
                        var guid  = Marshal.PtrToStructure<Guid>(entry);
                        int state = Marshal.ReadInt32(entry, 16 + 512);   // WLAN_INTERFACE_STATE; 0 = not ready (radio off)
                        if (state == 0 || RadioOff(guid)) continue;

                        if (rescan && WlanScan(_handle, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == ERROR_ACCESS_DENIED)
                            denied = true;

                        uint rc = WlanGetAvailableNetworkList(_handle, ref guid, 0, IntPtr.Zero, out var list);
                        if (rc == ERROR_ACCESS_DENIED) { denied = true; continue; }
                        if (rc != 0) continue;
                        try
                        {
                            // WLAN_AVAILABLE_NETWORK_LIST: DWORD count, DWORD index, then WLAN_AVAILABLE_NETWORK[count],
                            // 628 bytes each: +0 profile name (512), +512 uSSIDLength, +516 ucSSID[32].
                            int n = Marshal.ReadInt32(list, 0);
                            for (int k = 0; k < n; k++)
                            {
                                IntPtr net = list + 8 + k * 628;
                                int len = Math.Clamp(Marshal.ReadInt32(net, 512), 0, 32);
                                if (len == 0) continue;                       // hidden network
                                var buf = new byte[len];
                                Marshal.Copy(net + 516, buf, 0, len);
                                var ssid = Encoding.UTF8.GetString(buf).TrimEnd('\0');
                                if (ssid.Length > 0 && !ssids.Contains(ssid)) ssids.Add(ssid);
                            }
                            anyRead = true;
                        }
                        finally { WlanFreeMemory(list); }
                    }
                    if (rescan) _lastScanRequest = DateTime.UtcNow;
                }
                catch (Exception ex) { return new(null, "the scan failed: " + ex.Message); }
                finally { WlanFreeMemory(ifList); }

                if (anyRead) return new(ssids, null);
                if (denied)  return new(null, "Windows refused the list of nearby networks; Location is probably off " +
                                              "(Settings > Privacy & security > Location)", LocationBlocked: true);
                return new(null, "no Wi-Fi adapter is ready (none present, or the radio is off)");
            }
        }

        private const uint WLAN_INTF_OPCODE_RADIO_STATE = 4;

        /// <summary>True when every radio of this adapter is switched off (software or hardware switch, e.g. flight
        /// mode). An empty scan from a radio that is off says nothing about what is nearby.</summary>
        private bool RadioOff(Guid guid)
        {
            if (WlanQueryInterface(_handle, ref guid, WLAN_INTF_OPCODE_RADIO_STATE,
                    IntPtr.Zero, out _, out var data, IntPtr.Zero) != 0)
                return false;                                   // unknown: let the scan decide
            try
            {
                // WLAN_RADIO_STATE: DWORD count, then WLAN_PHY_RADIO_STATE[64] of 12 bytes:
                //   +0 phy index, +4 software state, +8 hardware state (1 = on, 2 = off).
                int n = Math.Clamp(Marshal.ReadInt32(data, 0), 0, 64);
                if (n == 0) return false;
                for (int i = 0; i < n; i++)
                {
                    IntPtr phy = data + 4 + i * 12;
                    if (Marshal.ReadInt32(phy, 4) == 1 && Marshal.ReadInt32(phy, 8) == 1) return false;
                }
                return true;
            }
            catch { return false; }
            finally { WlanFreeMemory(data); }
        }

        // ── IDisposable ───────────────────────────────────────────────────────
        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
            {
                try { WlanCloseHandle(_handle, IntPtr.Zero); } catch { }
                _handle = IntPtr.Zero;
            }
        }
    }
}
