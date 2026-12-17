using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MasselGUARD.Models;
using MasselGUARD.Services;

namespace MasselGUARD.Views
{
    /// <summary>
    /// "Advanced test": describe a network (or fetch the current one) and see which rule the automation would
    /// pick, with a step-by-step reasoning. Read-only: nothing is connected, changed or counted. The logic is the
    /// pure <see cref="RuleSimulator"/>; this window only collects the inputs and draws the steps.
    /// </summary>
    public partial class RuleSimulatorWindow : Window
    {
        private readonly MainWindow _main;

        public RuleSimulatorWindow(MainWindow main)
        {
            InitializeComponent();
            _main = main;
            Owner = main;
            KindBox.Items.Add(new ComboBoxItem { Content = Lang.T("DiagKindWifi"),  Tag = false });
            KindBox.Items.Add(new ComboBoxItem { Content = Lang.T("DiagKindWired"), Tag = true  });
            KindBox.SelectedIndex = 0;
            // Nearby Wi-Fi (#86) is only asked for while the setting is on.
            var nearbyVis = main.ConfigSvc.Config.NearbyWifiEnabled ? Visibility.Visible : Visibility.Collapsed;
            NearbyLabel.Visibility = nearbyVis; NearbyRow.Visibility = nearbyVis;
            // Public IP (#87) the same way.
            var ipVis = main.ConfigSvc.Config.PublicIpEnabled ? Visibility.Visible : Visibility.Collapsed;
            PublicIpLabel.Visibility = ipVis; PublicIpBox.Visibility = ipVis;
        }

        private bool IsWired => (KindBox.SelectedItem as ComboBoxItem)?.Tag is true;

        /// <summary>SSID and "open" only make sense for Wi-Fi.</summary>
        private void Kind_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (SsidBox == null || OpenCheck == null) return;
            bool wifi = !IsWired;
            SsidBox.IsEnabled = wifi; OpenCheck.IsEnabled = wifi;
        }

        private void Notice(string message) => _main.ShowThemedInfo(message, Lang.T("TestAdvTitle"), this);

        // ── Fetch the parameters from a connected network ─────────────────────────────

        private async void Fetch_Click(object sender, RoutedEventArgs e)
        {
            FetchBtn.IsEnabled = false;
            NetworkSnapshot snap;
            try { snap = await System.Threading.Tasks.Task.Run(_main.CaptureNetworkSnapshot); }
            catch { snap = NetworkSnapshot.Empty; }
            finally { FetchBtn.IsEnabled = true; }

            if (snap.IsEmpty) { Notice(Lang.T("TestAdvFetchNone")); return; }
            if (snap.Adapters.Count == 1) { FillFrom(snap.Adapters[0]); Run_Click(this, new RoutedEventArgs()); return; }

            var ordered = snap.Adapters.OrderByDescending(x => x.IsPrimary).ToList();
            var entries = ordered.Select((a, i) => FetchEntry.Item(
                $"{RuleTester.Label(a)}{(a.IsPrimary ? $" ({Lang.T("DiagPrimaryTag")})" : "")}", i.ToString())).ToList();
            FetchMenu.Show(FetchBtn, entries, idx =>
            {
                FillFrom(ordered[int.Parse(idx)]);
                Run_Click(this, new RoutedEventArgs());
            });
        }

        private void FillFrom(NetworkIdentity a)
        {
            KindBox.SelectedIndex = a.IsWired ? 1 : 0;
            SsidBox.Text   = a.Ssid ?? "";
            OpenCheck.IsChecked = a.IsOpen;
            SuffixBox.Text = a.DnsSuffix ?? "";
            MacBox.Text    = a.GatewayMac ?? "";
            SubnetsBox.Text = string.Join(", ", a.Subnets);
            AdapterNameBox.Text = a.AdapterName;
            AdapterDescBox.Text = a.AdapterDescription ?? "";
            AdapterMacBox.Text  = a.AdapterMac ?? "";
            NearbyBox.Text      = a.NearbySsids == null ? "" : string.Join(", ", a.NearbySsids);
            NearbyUnknownCheck.IsChecked = a.NearbySsids == null;
            PublicIpBox.Text    = a.PublicIp ?? "";
        }

        // ── Run the test ──────────────────────────────────────────────────────────────

        private void Run_Click(object sender, RoutedEventArgs e)
        {
            string mac = MacBox.Text.Trim();
            if (mac.Length > 0 && NetworkMatcher.NormalizeMac(mac) == null) { Notice(Lang.T("RuleMacInvalid")); MacBox.Focus(); return; }

            List<string> subnets = new();
            string rawSubnets = SubnetsBox.Text.Trim();
            if (rawSubnets.Length > 0)
            {
                var norm = NetworkMatcher.NormalizeCidrList(rawSubnets);
                if (norm == null) { Notice(Lang.T("RuleSubnetInvalid")); SubnetsBox.Focus(); return; }
                subnets = NetworkMatcher.SplitCidrs(norm);
            }

            string adMac = AdapterMacBox.Text.Trim();
            if (adMac.Length > 0 && NetworkMatcher.NormalizeMac(adMac) == null) { Notice(Lang.T("RuleMacInvalid")); AdapterMacBox.Focus(); return; }

            string pip = PublicIpBox.Text.Trim();
            if (pip.Length > 0 && PublicIpProbe.ParseAnswer(pip) == null) { Notice(Lang.T("RulePublicIpInvalid")); PublicIpBox.Focus(); return; }

            var net = RuleSimulator.Describe(IsWired, SsidBox.Text, OpenCheck.IsChecked == true,
                                             SuffixBox.Text, mac, subnets,
                                             AdapterNameBox.Text, AdapterDescBox.Text, adMac,
                                             NearbyUnknownCheck.IsChecked == true ? null : NetworkMatcher.SplitAlternatives(NearbyBox.Text),
                                             pip.Length == 0 ? null : pip);
            var result = RuleSimulator.Run(_main.ConfigSvc.Config, net, DateTime.Now);
            Render(result);
        }

        private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

        private string _reportText = "";

        /// <summary>Copies the result as plain text (what is shown, with the indentation), for a bug report or a chat.</summary>
        private async void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (_reportText.Length == 0) return;
            try { Clipboard.SetText(_reportText); }
            catch { return; }   // the clipboard can be locked by another program: try again
            var old = CopyBtn.Content;
            CopyBtn.Content = Lang.T("AboutCopied");
            await System.Threading.Tasks.Task.Delay(1500);
            CopyBtn.Content = old;
        }

        private void Render(SimResult result)
        {
            _reportText = string.Join(Environment.NewLine, result.Steps.Select(s =>
                new string(' ', s.Indent * 2) + (s.Indent > 0 && s.Level != SimLevel.Info ? "- " : "") + s.Text));
            CopyBtn.IsEnabled = _reportText.Length > 0;
            StepsHost.Children.Clear();
            foreach (var s in result.Steps)
            {
                var brush = s.Level switch
                {
                    SimLevel.Good   => Res("Success",     Brushes.LightGreen),
                    SimLevel.Bad    => Res("Danger",      Brushes.IndianRed),
                    SimLevel.Muted  => Res("TextMuted",   Brushes.Gray),
                    SimLevel.Result => Res("Accent",      Brushes.CornflowerBlue),
                    _               => Res("TextPrimary", Brushes.White),
                };
                bool heading = s.Level == SimLevel.Info && s.Indent == 0 && s.Text.Length > 1 && char.IsDigit(s.Text[0]);
                StepsHost.Children.Add(new TextBlock
                {
                    Text         = (s.Indent > 0 && s.Level != SimLevel.Info ? "• " : "") + s.Text,
                    Foreground   = brush,
                    FontFamily   = TryFindResource("Theme.FontFamily") as FontFamily ?? new FontFamily("Segoe UI"),
                    FontSize     = 11,
                    FontWeight   = heading || s.Level == SimLevel.Result ? FontWeights.Bold : FontWeights.Normal,
                    TextWrapping = TextWrapping.Wrap,
                    Margin       = new Thickness(s.Indent * 16, heading ? 10 : 1, 0, 1),
                });
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private void Title_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        }
    }
}
