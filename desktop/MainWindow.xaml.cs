using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace LocalLink.Desktop;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly LocalServer _server;
    private readonly UsbDesktopManager _usb;
    private readonly ClipboardWatcher _clipWatcher;
    private readonly CallPopupWindow _callPopup;
    private readonly DesktopTaskbarWindow _taskbar;
    private readonly CameraOverlayWindow _camOverlay;
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly DispatcherTimer _statusTimer;

    private readonly ObservableCollection<NotificationItem> _notifs = new();
    private readonly ObservableCollection<ClipboardEntry> _clipHistory = new();
    private readonly ObservableCollection<FileTransferItem> _files = new();
    private readonly ObservableCollection<SmsThread> _smsThreads = new();
    private readonly ObservableCollection<SmsMessageItem> _activeThreadMsgs = new();
    private readonly ObservableCollection<DiscoveredPhone> _discoveredPhones = new();
    private List<SmsMessageItem> _allSms = new();
    private List<PhoneAppInfo> _allApps = new();
    private bool _scanningWifi;
    private int _renderScheduled;
    private byte[]? _pendingCamFrame;
    private bool _statusRefreshing;
    private bool _launchingDesktop;
    private bool _updatingAudioSliders;
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();

        // Fit cleanly on every laptop screen & DPI scaling (1024x600, 1366x768, 1536x864@125%, 1080p, 1440p, 4K)
        var work = SystemParameters.WorkArea;
        MinWidth = Math.Min(760, Math.Max(600, work.Width - 20));
        MinHeight = Math.Min(480, Math.Max(400, work.Height - 20));
        Width = Math.Min(1160, Math.Max(MinWidth, work.Width - 28));
        Height = Math.Min(700, Math.Max(MinHeight, work.Height - 28));

        _config = AppConfig.Load();
        _server = new LocalServer(_config);
        _usb = new UsbDesktopManager();
        _clipWatcher = new ClipboardWatcher();
        _callPopup = new CallPopupWindow();
        _taskbar = new DesktopTaskbarWindow(_usb, _config);
        _camOverlay = new CameraOverlayWindow(_usb, _config);
        _camOverlay.StatusUpdated += msg => Dispatcher.BeginInvoke(() => CamStatusText.Text = msg);

        NotifsList.ItemsSource = _notifs;
        ClipList.ItemsSource = _clipHistory;
        FilesList.ItemsSource = _files;
        SmsThreadsList.ItemsSource = _smsThreads;
        SmsMessagesList.ItemsSource = _activeThreadMsgs;
        DiscoveredPhonesList.ItemsSource = _discoveredPhones;
        RefreshPairedPhoneCombo();
        AutoClipCheck.IsChecked = _config.AutoSyncClipboard;
        NotifPopupCheck.IsChecked = _config.ShowNotificationPopups;
        RemoteInputCheck.IsChecked = _config.AllowRemoteInput;
        RemoteFilesCheck.IsChecked = _config.AllowRemoteFiles;
        RemoteTasksCheck.IsChecked = _config.AllowRemoteTasks;
        RemoteScreenCheck.IsChecked = _config.AllowRemoteScreen;
        RemotePowerCheck.IsChecked = _config.AllowRemotePower;
        RemotePortText.Text = _config.RemoteInputPort.ToString();
        ZtNetIdBox.Text = _config.ZeroTierNetworkId;
        LowBwCheck.IsChecked = _config.InternetLowBandwidth;
        CamRotateCombo.SelectedIndex = _config.CameraRotation switch { 90 => 1, 180 => 2, 270 => 3, _ => 0 };
        CamMirrorCheck.IsChecked = _config.CameraMirror;
        ApplyInWindowCameraTransform();
        if (!string.IsNullOrWhiteSpace(_config.LastPhoneIp))
            WifiConnectBox.Text = $"{_config.LastPhoneIp}:5555";
        ConnModeCombo.SelectedIndex = _config.PreferredDesktopMode switch
        {
            "UsbOnly" => 1,
            "WifiHotspot" => 2,
            _ => 0
        };

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "LocalLink (Zero-Telemetry Ecosystem)",
            Icon = LoadTrayIcon(),
            Visible = true
        };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open LocalLink", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add("Open Desktop Mode (USB)", null, (_, _) => Dispatcher.Invoke(() => { ShowFromTray(); ShowPage("Desktop"); }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(() => { _exiting = true; Close(); }));
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);

        WireEvents();
        RefreshNetworkDisplay();
        _server.Start();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusTimer.Tick += async (_, _) => await RefreshStatusTickAsync();
        _statusTimer.Start();

        ShowPage("Dashboard");
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _clipWatcher.Attach(this);
        await RefreshStatusTickAsync();
        await RefreshZeroTierStatusAsync();
        await RefreshAppsInternalAsync();
    }

    private void WireEvents()
    {
        _server.LogMessage += msg => Dispatcher.BeginInvoke(() => AppendLog(msg));
        _usb.LogMessage += msg => Dispatcher.BeginInvoke(() => AppendLog(msg));

        _usb.DesktopDisplayChanged += displayId => Dispatcher.BeginInvoke(() =>
        {
            if (displayId.HasValue && _usb.IsDesktopRunning && TaskbarCheck.IsChecked == true)
                _taskbar.ShowForDisplay(displayId.Value, _allApps);
            else
                _taskbar.HideTaskbar();
        });

        _usb.AudioStreamChanged += (active, desc) => Dispatcher.BeginInvoke(() =>
        {
            AudioStreamStatus.Text = desc;
            AudioStreamStatus.Foreground = active ? (Brush)FindResource("AccentGreen") : (Brush)FindResource("TextMuted");
        });

        _usb.DirectCameraChanged += (active, desc) => Dispatcher.BeginInvoke(() =>
        {
            CamStatusText.Text = desc;
            CamStatusText.Foreground = active ? (Brush)FindResource("AccentGreen") : (Brush)FindResource("TextMuted");
            if (active && (_usb.IsDirectCameraRunning || _usb.IsMirrorCameraRunning))
                _camOverlay.ShowForCamera(_usb.IsDirectCameraRecording, _usb.ActiveCameraFacing);
            else
                _camOverlay.HideOverlay();
        });

        _server.DevicePaired += info => Dispatcher.BeginInvoke(() =>
        {
            DashPhoneName.Text = _server.PairedDevices.Count > 1
                ? $"{_server.PairedDevices.Count} Phones Connected"
                : info.DeviceName;
            DashPhoneDetails.Text = $"{info.Model} • Android {info.AndroidVersion} • {info.RemoteIp}\nLast seen {info.LastSeen:HH:mm:ss}";
            WifiStatusLabel.Text = _server.PairedDevices.Count > 1
                ? $"Phones: {_server.PairedDevices.Count} paired"
                : $"Phone: {info.DeviceName}";
            WifiDot.Fill = (Brush)FindResource("AccentGreen");
            RefreshPairedPhoneCombo();
            if (!string.IsNullOrWhiteSpace(info.RemoteIp) && info.RemoteIp != "127.0.0.1")
            {
                _config.LastPhoneIp = info.RemoteIp;
                _config.Save();
                if (!WifiConnectBox.IsKeyboardFocusWithin)
                    WifiConnectBox.Text = $"{info.RemoteIp}:5555";
            }
        });

        _server.NotificationReceived += (item, removed) => Dispatcher.BeginInvoke(() =>
        {
            if (removed)
            {
                var existing = _notifs.FirstOrDefault(n => n.Id == item.Id);
                if (existing != null) _notifs.Remove(existing);
                return;
            }
            var old = _notifs.FirstOrDefault(n => n.Id == item.Id);
            if (old != null) _notifs.Remove(old);
            _notifs.Insert(0, item);
            while (_notifs.Count > 150) _notifs.RemoveAt(_notifs.Count - 1);

            if (_config.ShowNotificationPopups)
            {
                _trayIcon.ShowBalloonTip(3500, $"{item.AppName}: {item.Title}",
                    string.IsNullOrWhiteSpace(item.Text) ? "(notification)" : item.Text, Forms.ToolTipIcon.Info);
            }
        });

        _server.CallAlertReceived += alert => Dispatcher.BeginInvoke(() =>
        {
            if (alert.State == "RINGING")
            {
                ActiveCallState.Text = "INCOMING CALL";
                ActiveCallState.Foreground = (Brush)FindResource("AccentGreen");
                ActiveCallDetails.Text = $"{alert.DisplayCaller} • {alert.TimeText}";
                if (_config.ShowCallPopups) { _callPopup.UpdateAlert(alert); _callPopup.Show(); }
            }
            else if (alert.State == "OFFHOOK")
            {
                ActiveCallState.Text = "CALL ACTIVE";
                ActiveCallState.Foreground = (Brush)FindResource("AccentAmber");
                ActiveCallDetails.Text = $"{alert.DisplayCaller} • {alert.TimeText}";
                if (_config.ShowCallPopups) { _callPopup.UpdateAlert(alert); _callPopup.Show(); }
            }
            else
            {
                ActiveCallState.Text = "NO ACTIVE CALL";
                ActiveCallState.Foreground = (Brush)FindResource("TextMuted");
                ActiveCallDetails.Text = $"Last call ended at {alert.TimeText}";
                _callPopup.Hide();
            }
        });

        _server.SmsThreadsReceived += list => Dispatcher.BeginInvoke(() =>
        {
            _allSms = list;
            RebuildSmsThreads();
        });

        _server.IncomingSmsReceived += msg => Dispatcher.BeginInvoke(() =>
        {
            _allSms.Insert(0, msg);
            RebuildSmsThreads();
            if (_config.ShowNotificationPopups)
                _trayIcon.ShowBalloonTip(4000, $"SMS from {msg.DisplaySender}", msg.Body, Forms.ToolTipIcon.Info);
        });

        _server.AudioStatusReceived += st => Dispatcher.BeginInvoke(() =>
        {
            _updatingAudioSliders = true;
            MediaVolSlider.Maximum = st.MediaMax;
            MediaVolSlider.Value = Math.Min(st.MediaMax, st.MediaVol);
            MediaVolLabel.Text = st.Muted ? "MUTED" : $"{st.MediaVol}/{st.MediaMax}";

            RingVolSlider.Maximum = st.RingMax;
            RingVolSlider.Value = Math.Min(st.RingMax, st.RingVol);
            RingVolLabel.Text = $"{st.RingVol}/{st.RingMax}";

            AlarmVolSlider.Maximum = st.AlarmMax;
            AlarmVolSlider.Value = Math.Min(st.AlarmMax, st.AlarmVol);
            AlarmVolLabel.Text = $"{st.AlarmVol}/{st.AlarmMax}";
            _updatingAudioSliders = false;
        });

        _server.ClipboardReceived += text => Dispatcher.BeginInvoke(() =>
        {
            _clipWatcher.SetTextSuppressingEcho(text);
            _clipHistory.Insert(0, new ClipboardEntry { Direction = "Phone → PC", Text = text, Timestamp = DateTime.Now });
            while (_clipHistory.Count > 100) _clipHistory.RemoveAt(_clipHistory.Count - 1);
            AppendLog($"[{DateTime.Now:HH:mm:ss}] Clipboard received from phone ({text.Length} chars)");
        });

        _clipWatcher.ClipboardTextChanged += text =>
        {
            if (!_config.AutoSyncClipboard) return;
            _ = _server.SendClipboardToPhoneAsync(text);
            Dispatcher.BeginInvoke(() =>
            {
                _clipHistory.Insert(0, new ClipboardEntry { Direction = "PC → Phone", Text = text, Timestamp = DateTime.Now });
                while (_clipHistory.Count > 100) _clipHistory.RemoveAt(_clipHistory.Count - 1);
            });
        };

        _server.FileReceived += item => Dispatcher.BeginInvoke(() =>
        {
            _files.Insert(0, item);
            TransferBar.Visibility = Visibility.Collapsed;
            TransferStatusText.Text = $"Received {item.FileName} ({item.SizeText})";
            if (_config.ShowNotificationPopups)
                _trayIcon.ShowBalloonTip(3000, "File Received", $"{item.FileName} ({item.SizeText})", Forms.ToolTipIcon.Info);
        });

        _server.TransferProgress += (name, got, total) => Dispatcher.BeginInvoke(() =>
        {
            TransferBar.Visibility = Visibility.Visible;
            if (total > 0)
            {
                TransferBar.IsIndeterminate = false;
                TransferBar.Value = Math.Min(100, got * 100.0 / total);
                TransferStatusText.Text = $"Receiving {name}: {FileTransferItem.FormatBytes(got)} / {FileTransferItem.FormatBytes(total)}";
            }
            else
            {
                TransferBar.IsIndeterminate = true;
                TransferStatusText.Text = $"Receiving {name}: {FileTransferItem.FormatBytes(got)}";
            }
        });

        _server.OutboxFileAcked += id => Dispatcher.BeginInvoke(() =>
        {
            var match = _files.FirstOrDefault(f => f.Id == id);
            if (match != null) { match.Status = "Delivered"; FilesList.Items.Refresh(); }
        });

        _server.CameraFrameReceived += (jpeg, _, _) =>
        {
            // Drop stale frames instead of flooding the WPF UI dispatcher (prevents 600MB+ RAM leak & freeze!)
            System.Threading.Interlocked.Exchange(ref _pendingCamFrame, jpeg);
            if (System.Threading.Interlocked.CompareExchange(ref _renderScheduled, 1, 0) != 0) return;
            Task.Run(() =>
            {
                try
                {
                    var latest = System.Threading.Interlocked.Exchange(ref _pendingCamFrame, null);
                    if (latest == null) return;
                    using var ms = new MemoryStream(latest);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 960;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    Dispatcher.BeginInvoke(() =>
                    {
                        CamImage.Source = bmp;
                        CamPlaceholder.Visibility = Visibility.Collapsed;
                    }, DispatcherPriority.Render);
                }
                catch { }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _renderScheduled, 0);
                }
            });
        };

        _server.CameraStatusChanged += st => Dispatcher.BeginInvoke(() =>
        {
            if (!string.IsNullOrEmpty(st.Error)) CamStatusText.Text = $"Error: {st.Error}";
            else if (st.Active) CamStatusText.Text = st.Fps > 0 ? $"Live • {st.Fps:F1} FPS" : "Streaming…";
            else { CamStatusText.Text = "Idle"; CamPlaceholder.Visibility = Visibility.Visible; }
        });
    }

    private void RebuildSmsThreads()
    {
        var selectedAddr = (SmsThreadsList.SelectedItem as SmsThread)?.Address ?? SmsToBox.Text.Trim();
        var grouped = _allSms
            .GroupBy(m => m.Address)
            .Select(g =>
            {
                var latest = g.OrderByDescending(x => x.DateMs).First();
                return new SmsThread
                {
                    Address = g.Key,
                    Name = latest.Name,
                    LastBody = latest.Body,
                    LastDateMs = latest.DateMs
                };
            })
            .OrderByDescending(t => t.LastDateMs)
            .ToList();

        _smsThreads.Clear();
        foreach (var t in grouped) _smsThreads.Add(t);

        if (!string.IsNullOrEmpty(selectedAddr))
        {
            var match = _smsThreads.FirstOrDefault(t => t.Address == selectedAddr);
            if (match != null) SmsThreadsList.SelectedItem = match;
            ShowSmsThread(selectedAddr);
        }
    }

    private void ShowSmsThread(string address)
    {
        _activeThreadMsgs.Clear();
        foreach (var m in _allSms.Where(x => x.Address == address).OrderBy(x => x.DateMs))
            _activeThreadMsgs.Add(m);
    }

    private async Task RefreshStatusTickAsync()
    {
        if (_statusRefreshing) return; // Prevent overlapping adb calls from stalling the app
        _statusRefreshing = true;
        try
        {
            PrivacyReqCount.Text = _server.TotalLocalRequests.ToString();
            if (RemoteAcceptedText != null) RemoteAcceptedText.Text = _server.Remote.TotalPacketsAccepted.ToString();
            if (RemoteRejectedText != null) RemoteRejectedText.Text = _server.Remote.TotalPacketsRejected.ToString();
            var (connected, _, model, ver, isWifi) = await _usb.GetConnectedDeviceAsync();
            var adbList = await _usb.ListAllAdbDevicesAsync();
            if (AdbDeviceCombo != null)
            {
                var current = (AdbDeviceCombo.SelectedItem as AdbDeviceItem)?.Serial ?? _usb.PreferredSerial;
                var existingSerials = AdbDeviceCombo.Items.OfType<AdbDeviceItem>().Select(x => x.Serial).ToList();
                var newSerials = adbList.Select(x => x.Serial).ToList();
                if (!existingSerials.SequenceEqual(newSerials))
                {
                    AdbDeviceCombo.Items.Clear();
                    foreach (var d in adbList) AdbDeviceCombo.Items.Add(d);
                    var match = adbList.FirstOrDefault(x => x.Serial == current) ?? adbList.FirstOrDefault();
                    if (match != null) AdbDeviceCombo.SelectedItem = match;
                }
            }
            // Self-healing taskbar check: never leave the floating taskbar stranded after Desktop Mode closes
            if (!_usb.IsDesktopRunning && (_taskbar.IsVisible || _taskbar.IsSessionActive))
                _taskbar.HideTaskbar();

            if (connected)
            {
                UsbStatusLabel.Text = $"{(isWifi ? "Wi-Fi ADB" : "USB")}: {model} (A{ver})";
                UsbDot.Fill = (Brush)FindResource("AccentGreen");
            }
            else
            {
                UsbStatusLabel.Text = "ADB: Not connected";
                UsbDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            }

            WifiDot.Fill = _server.ConnectedClients == 0
                ? new SolidColorBrush(Color.FromRgb(100, 116, 139))
                : (Brush)FindResource("AccentGreen");

            // Update live transport status bar under LocalLink header (USB / Local Wi-Fi / VPN)
            UpdateHeaderConnStatus(connected, isWifi);

            // Auto-refresh VPN / LAN IPs on Dashboard every ~12 seconds
            if ((DateTime.UtcNow - _lastNetRefresh).TotalSeconds >= 12)
            {
                _lastNetRefresh = DateTime.UtcNow;
                RefreshNetworkDisplay();
            }
        }
        finally
        {
            _statusRefreshing = false;
        }
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "locallink.ico");
            if (File.Exists(path)) return new System.Drawing.Icon(path);
            var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/locallink.ico"))?.Stream;
            if (stream != null) return new System.Drawing.Icon(stream);
        }
        catch { }
        return System.Drawing.SystemIcons.Application;
    }

    private DateTime _lastNetRefresh = DateTime.MinValue;

    private void UpdateHeaderConnStatus(bool adbConnected, bool adbIsWifi)
    {
        if (HeaderConnText == null || HeaderConnDot == null) return;
        bool hasUsbAdb = adbConnected && !adbIsWifi;
        var pairedIps = _server.PairedDevices.Select(d => d.RemoteIp).ToList();
        bool hasUsbApp = pairedIps.Any(ip => ip == "127.0.0.1" || ip == "::1");
        bool hasVpnApp = pairedIps.Any(ZeroTierHelper.IsVpnIp);
        bool hasLanApp = pairedIps.Any(ip => ip != "127.0.0.1" && ip != "::1" && !ZeroTierHelper.IsVpnIp(ip));
        bool vpnAdapterUp = ZeroTierHelper.GetAllVpnIPv4Addresses().Count > 0;

        var modes = new List<string>();
        if (hasUsbAdb || hasUsbApp) modes.Add("USB");
        if (hasLanApp || adbIsWifi) modes.Add("Local Wi-Fi");
        if (hasVpnApp) modes.Add("VPN");

        if (modes.Count > 0)
        {
            HeaderConnText.Text = string.Join(" + ", modes);
            HeaderConnText.Foreground = hasVpnApp && !hasLanApp && modes.Count == 1
                ? new SolidColorBrush(Color.FromRgb(96, 165, 250))
                : (Brush)FindResource("AccentGreen");
            HeaderConnDot.Fill = HeaderConnText.Foreground;
        }
        else if (vpnAdapterUp)
        {
            HeaderConnText.Text = "VPN Ready • Waiting";
            HeaderConnText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            HeaderConnDot.Fill = HeaderConnText.Foreground;
        }
        else
        {
            HeaderConnText.Text = "Not Connected";
            HeaderConnText.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            HeaderConnDot.Fill = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        }
    }

    private void RefreshNetworkDisplay()
    {
        var ips = LocalServer.GetLocalIPv4Addresses();
        var vpns = ZeroTierHelper.GetAllVpnIPv4Addresses();
        var vpnSet = new HashSet<string>(vpns.Select(v => v.Ip), StringComparer.OrdinalIgnoreCase);
        var parts = ips.Where(ip => !vpnSet.Contains(ip)).Select(ip => $"LAN {ip}:{_config.ServerPort}").ToList();
        foreach (var (label, ip) in vpns)
        {
            parts.Add($"VPN ({label}) {ip}:{_config.ServerPort}");
        }
        DashIpsText.Text = parts.Count > 0
            ? string.Join("   |   ", parts)
            : $"No active Wi-Fi/hotspot IP (USB: 127.0.0.1:{_config.ServerPort})";
        DashTokenText.Text = _config.PairingToken;
    }

    private string? _lastZtIp;

    private async Task RefreshZeroTierStatusAsync()
    {
        if (ZtStatusBadge == null || ZtDetailsText == null || ZtNetworksText == null) return;
        var st = await ZeroTierHelper.GetStatusAsync();
        _lastZtIp = st.PrimaryIp;
        ZtDetailsText.Text = st.Message;
        if (st.PrimaryIp != null)
        {
            ZtStatusBadge.Text = $"● {st.PrimaryIp}";
            ZtStatusBadge.Foreground = (Brush)FindResource("AccentGreen");
        }
        else if (st.Installed)
        {
            ZtStatusBadge.Text = st.Online ? "Online (not joined)" : "Installed";
            ZtStatusBadge.Foreground = (Brush)FindResource("Accent");
        }
        else
        {
            ZtStatusBadge.Text = "Not installed";
            ZtStatusBadge.Foreground = (Brush)FindResource("TextMuted");
        }
        ZtNetworksText.Text = st.Networks.Count > 0
            ? string.Join(Environment.NewLine, st.Networks.Select(n => n.DisplayLine))
            : "";
        if (string.IsNullOrWhiteSpace(_config.ZeroTierNetworkId) && st.Networks.Count > 0)
        {
            _config.ZeroTierNetworkId = st.Networks[0].NetworkId;
            _config.Save();
            if (string.IsNullOrWhiteSpace(ZtNetIdBox.Text)) ZtNetIdBox.Text = _config.ZeroTierNetworkId;
        }
        RefreshNetworkDisplay();
    }

    private async void ZtJoin_Click(object sender, RoutedEventArgs e)
    {
        var id = ZtNetIdBox.Text.Trim();
        if (!ZeroTierHelper.IsValidNetworkId(id))
        {
            ZtDetailsText.Text = "Enter a valid 16-character hex ZeroTier Network ID (e.g. 8056c2e21c000001).";
            return;
        }
        _config.ZeroTierNetworkId = id.ToLowerInvariant();
        _config.Save();
        ZtDetailsText.Text = $"Joining {id}…";
        var (ok, msg) = await ZeroTierHelper.JoinNetworkAsync(id);
        ZtDetailsText.Text = msg;
        AppendLog($"[{DateTime.Now:HH:mm:ss}] [ZeroTier] {msg}");
        if (ok) await Task.Delay(1500);
        await RefreshZeroTierStatusAsync();
    }

    private async void ZtLeave_Click(object sender, RoutedEventArgs e)
    {
        var id = ZtNetIdBox.Text.Trim();
        var (ok, msg) = await ZeroTierHelper.LeaveNetworkAsync(id);
        ZtDetailsText.Text = msg;
        AppendLog($"[{DateTime.Now:HH:mm:ss}] [ZeroTier] {msg}");
        if (ok) await Task.Delay(1000);
        await RefreshZeroTierStatusAsync();
    }

    private async void ZtRefresh_Click(object sender, RoutedEventArgs e)
    {
        ZeroTierHelper.InvalidateVpnCache();
        await RefreshZeroTierStatusAsync();
    }

    private void ZtCopyIp_Click(object sender, RoutedEventArgs e)
    {
        var ip = _lastZtIp ?? ZeroTierHelper.GetZeroTierIPv4Addresses().FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(ip))
        {
            _clipWatcher.SetTextSuppressingEcho(ip);
            ZtDetailsText.Text = $"Copied ZeroTier IP: {ip}";
        }
        else
        {
            ZtDetailsText.Text = "No active ZeroTier IP yet — join and authorize your network first.";
        }
    }

    private async void ZtInstallPhoneApk_Click(object sender, RoutedEventArgs e)
    {
        ZtDetailsText.Text = "Installing bundled ZeroTier One APK on connected Android phone…";
        var res = await _usb.InstallBundledZeroTierApkAsync();
        ZtDetailsText.Text = res;
        AppendLog($"[{DateTime.Now:HH:mm:ss}] [ZeroTier] Phone APK: {res}");
    }

    private void ZtInstall_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.zerotier.com/download/") { UseShellExecute = true });
            ZtDetailsText.Text = "Opened ZeroTier official download page in your browser.";
        }
        catch (Exception ex)
        {
            ZtDetailsText.Text = $"Could not open browser: {ex.Message}";
        }
    }

    private void AppendLog(string msg)
    {
        LogsBox.AppendText(msg + Environment.NewLine);
        if (LogsBox.Text.Length > 40000) LogsBox.Text = LogsBox.Text[^25000..];
        LogsBox.ScrollToEnd();
        try
        {
            var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalLink");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, "locallink.log"), msg + Environment.NewLine);
        }
        catch { }
    }

    private void ShowFromTray() { Show(); WindowState = WindowState.Normal; Activate(); }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_exiting && _config.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(2000, "LocalLink is running in the background", "Double-click the tray icon to reopen.", Forms.ToolTipIcon.Info);
            return;
        }
        _statusTimer.Stop();
        _usb.StopDesktopDisplay();
        _usb.StopAudioRouting();
        _usb.StopDirectCamera();
        _usb.StopMirrorPhoneCamera();
        _camOverlay.HideOverlay();
        _camOverlay.Close();
        _taskbar.HideTaskbar();
        _taskbar.Close();
        _clipWatcher.Dispose();
        _callPopup.Close();
        _server.Dispose();
        _trayIcon.Dispose();
    }

    // Navigation
    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string tag) ShowPage(tag);
    }

    private void ShowPage(string tag)
    {
        PageDashboard.Visibility = tag == "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
        PageDesktop.Visibility = tag == "Desktop" ? Visibility.Visible : Visibility.Collapsed;
        PageSms.Visibility = tag == "Sms" ? Visibility.Visible : Visibility.Collapsed;
        PageAudio.Visibility = tag == "Audio" ? Visibility.Visible : Visibility.Collapsed;
        PageFiles.Visibility = tag == "Files" ? Visibility.Visible : Visibility.Collapsed;
        PageClipboard.Visibility = tag == "Clipboard" ? Visibility.Visible : Visibility.Collapsed;
        PageRemote.Visibility = tag == "Remote" ? Visibility.Visible : Visibility.Collapsed;
        PageCamera.Visibility = tag == "Camera" ? Visibility.Visible : Visibility.Collapsed;
        PageNotifications.Visibility = tag == "Notifications" ? Visibility.Visible : Visibility.Collapsed;
        PagePrivacy.Visibility = tag == "Privacy" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "Sms") _ = _server.RequestSmsSyncAsync();
        if (tag == "Audio") _ = _server.SendAudioCommandAsync("status");
    }

    // Dashboard actions
    private void CopyToken_Click(object sender, RoutedEventArgs e) => _clipWatcher.SetTextSuppressingEcho(_config.PairingToken);

    private void RegenToken_Click(object sender, RoutedEventArgs e)
    {
        _config.PairingToken = AppConfig.GenerateToken();
        _config.Save();
        DashTokenText.Text = _config.PairingToken;
        AppendLog($"[{DateTime.Now:HH:mm:ss}] Generated new pairing token: {_config.PairingToken}");
    }

    private async void UsbQuickPair_Click(object sender, RoutedEventArgs e)
    {
        var ip = LocalServer.GetLocalIPv4Addresses().FirstOrDefault() ?? "127.0.0.1";
        DashUsbActionStatus.Text = "Sending USB pairing config…";
        DashUsbActionStatus.Text = await _usb.QuickPairOverUsbAsync(_config, ip);
    }

    private async void InstallApk_Click(object sender, RoutedEventArgs e)
    {
        DashUsbActionStatus.Text = "Installing LocalLink.apk over USB/Wi-Fi…";
        DashUsbActionStatus.Text = await _usb.InstallCompanionApkAsync();
    }

    private void AddFirewallRules_Click(object sender, RoutedEventArgs e) => _usb.PromptAddFirewallRules(_config);

    private void RefreshPairedPhoneCombo()
    {
        if (ActivePhoneCombo == null) return;
        var prev = (ActivePhoneCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        ActivePhoneCombo.Items.Clear();
        ActivePhoneCombo.Items.Add(new ComboBoxItem { Content = "All Connected Phones", Tag = "" });
        foreach (var d in _server.PairedDevices)
            ActivePhoneCombo.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.DeviceId });
        var sel = ActivePhoneCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (i.Tag as string) == prev)
            ?? ActivePhoneCombo.Items.OfType<ComboBoxItem>().FirstOrDefault();
        if (sel != null) ActivePhoneCombo.SelectedItem = sel;
    }

    private void ActivePhoneCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_server == null || ActivePhoneCombo == null) return;
        var tag = (ActivePhoneCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        _server.ActiveTargetDeviceId = string.IsNullOrWhiteSpace(tag) ? null : tag;
    }

    private void ForgetPhone_Click(object sender, RoutedEventArgs e)
    {
        var tag = (ActivePhoneCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(tag))
        {
            DashUsbActionStatus.Text = "Select a specific phone in the Target dropdown to forget it.";
            return;
        }
        _server.DisconnectDevice(tag);
        RefreshPairedPhoneCombo();
        DashUsbActionStatus.Text = "Disconnected selected phone.";
    }

    private void AdbDeviceCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_usb == null || AdbDeviceCombo == null) return;
        if (AdbDeviceCombo.SelectedItem is AdbDeviceItem item)
        {
            _usb.PreferredSerial = item.Serial;
            _ = RefreshAppsInternalAsync();
        }
    }

    // Wi-Fi / Hotspot automatic device discovery
    private async void ScanWifi_Click(object sender, RoutedEventArgs e) => await RunWifiScanAsync();

    private async void ScanWifiAndShow_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("Dashboard");
        await RunWifiScanAsync();
    }

    private async Task RunWifiScanAsync()
    {
        if (_scanningWifi) return;
        _scanningWifi = true;
        DashScanBtn.IsEnabled = false;
        ScanStatusText.Text = "Scanning Wi-Fi / Hotspot…";
        WirelessStatusText.Text = "Scanning Wi-Fi / Hotspot…";
        try
        {
            var found = await _server.ScanWifiDevicesAsync(_config.LastPhoneIp);
            _discoveredPhones.Clear();
            foreach (var d in found) _discoveredPhones.Add(d);

            if (found.Count == 0)
            {
                ScanStatusText.Text = "No devices found. Open LocalLink on phone (or enable Wireless ADB) on the same Wi-Fi/hotspot.";
                WirelessStatusText.Text = ScanStatusText.Text;
            }
            else
            {
                ScanStatusText.Text = $"Found {found.Count} device(s) on your network.";
                var firstAdb = found.FirstOrDefault(x => x.HasWirelessAdb);
                if (firstAdb != null)
                {
                    WifiConnectBox.Text = $"{firstAdb.Ip}:5555";
                    WirelessStatusText.Text = $"Found {firstAdb.DisplayTitle} ({firstAdb.Ip}:5555) — see Dashboard or click Connect IP!";
                }
                else
                {
                    WirelessStatusText.Text = $"Found {found[0].DisplayTitle} ({found[0].Ip}) with LocalLink App!";
                }
            }
        }
        finally
        {
            DashScanBtn.IsEnabled = true;
            _scanningWifi = false;
        }
    }

    private async void InviteDiscoveredPhone_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string ip)
        {
            var msg = await _server.SendPairingInviteAsync(ip);
            ScanStatusText.Text = msg;
            DashUsbActionStatus.Text = msg;
        }
    }

    private async void ConnectDiscoveredDex_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string ip)
        {
            WifiConnectBox.Text = $"{ip}:5555";
            ConnModeCombo.SelectedIndex = 2; // Wi-Fi / Hotspot
            _config.LastPhoneIp = ip;
            _config.Save();
            var res = await _usb.ConnectWirelessHostAsync($"{ip}:5555");
            ScanStatusText.Text = res;
            WirelessStatusText.Text = res;
            await RefreshStatusTickAsync();
            ShowPage("Desktop");
        }
    }

    // Desktop Mode connection mode & wireless ADB actions
    private void ConnModeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_usb == null || ConnModeCombo == null) return;
        _usb.Mode = ConnModeCombo.SelectedIndex switch
        {
            1 => AdbConnectionMode.UsbOnly,
            2 => AdbConnectionMode.WifiHotspot,
            _ => AdbConnectionMode.Auto
        };
        if (_config != null)
        {
            _config.PreferredDesktopMode = _usb.Mode.ToString();
            _config.Save();
        }
        _ = RefreshStatusTickAsync();
    }

    private async void EnableWirelessAdb_Click(object sender, RoutedEventArgs e)
    {
        SetWirelessStatus("Enabling wireless ADB…", isWorking: true);
        var res = await _usb.EnableWirelessAdbFromUsbAsync();
        bool ok = res.StartsWith("Wireless ready", StringComparison.OrdinalIgnoreCase);
        SetWirelessStatus(res, isWarning: !ok);
        await RefreshStatusTickAsync();
    }

    private async void ConnectWireless_Click(object sender, RoutedEventArgs e)
    {
        SetWirelessStatus("Connecting…", isWorking: true);
        var res = await _usb.ConnectWirelessHostAsync(WifiConnectBox.Text);
        bool ok = res.Contains("connected", StringComparison.OrdinalIgnoreCase) && !res.Contains("cannot", StringComparison.OrdinalIgnoreCase) && !res.Contains("failed", StringComparison.OrdinalIgnoreCase);
        SetWirelessStatus(res, isWarning: !ok);
        await RefreshStatusTickAsync();
    }

    private async void PairWireless_Click(object sender, RoutedEventArgs e)
    {
        SetWirelessStatus("Pairing…", isWorking: true);
        var res = await _usb.PairWirelessDebuggingAsync(PairIpPortBox.Text, PairCodeBox.Text);
        bool ok = res.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase);
        SetWirelessStatus(res, isWarning: !ok);
    }

    // Desktop Mode actions
    private string GetSelectedRes() => (ResCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "1920x1080";
    private int GetSelectedDpi() => int.TryParse((DpiCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var d) ? d : 240;

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SidebarCol == null || DashTopGrid == null || DashCardsGrid == null) return;
        double w = ActualWidth;
        SidebarCol.Width = new GridLength(w < 900 ? 184 : 216);
        DashTopGrid.Columns = w < 900 ? 1 : 2;
        DashCardsGrid.Columns = w < 860 ? 1 : (w < 1080 ? 2 : 3);

        // Auto-fit flexible ListView columns so tables never clip or leave dead space
        double contentW = Math.Max(420, w - SidebarCol.Width.Value - 68);
        if (FilesColName != null) FilesColName.Width = Math.Max(140, contentW - 90 - 100 - 130 - 90 - 32);
        if (ClipColPreview != null) ClipColPreview.Width = Math.Max(180, contentW - 110 - 90 - 32);
        if (NotifColText != null) NotifColText.Width = Math.Max(150, contentW - 115 - 150 - 64 - 70 - 32);
        if (SmsColBody != null)
        {
            double smsListW = Math.Max(220, contentW * 0.67 - 48);
            SmsColBody.Width = Math.Max(140, smsListW - 76 - 105 - 24);
        }
    }

    private (int WindowX, int WindowY, int MaxWidthPx, int MaxHeightPx) GetDesktopWindowBoundsPx(string resolution)
    {
        var work = SystemParameters.WorkArea;
        var src = PresentationSource.FromVisual(this);
        double dpiX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        int workLeftPx = (int)(work.Left * dpiX);
        int workTopPx = (int)(work.Top * dpiY);
        int workWPx = (int)(work.Width * dpiX);
        int workHPx = (int)(work.Height * dpiY);

        int titleBarPx = (int)(38 * dpiY);
        int taskbarReservePx = (int)(74 * dpiY);
        int availWPx = Math.Max(480, workWPx - (int)(16 * dpiX));
        int availHPx = Math.Max(360, workHPx - titleBarPx - taskbarReservePx);

        // Preserve exact virtual display aspect ratio so zero black letterbox bars appear on ANY laptop ratio (16:9, 16:10, 3:2, ultrawide)
        double rw = 16, rh = 9;
        var parts = resolution.Split('x');
        if (parts.Length == 2 && double.TryParse(parts[0], out var pw) && double.TryParse(parts[1], out var ph) && ph > 0)
        {
            rw = pw;
            rh = ph;
        }
        double targetAspect = rw / rh;
        int winH = availHPx;
        int winW = (int)Math.Round(winH * targetAspect);
        if (winW > availWPx)
        {
            winW = availWPx;
            winH = (int)Math.Round(winW / targetAspect);
        }
        int winX = workLeftPx + Math.Max(0, (workWPx - winW) / 2);
        int winY = workTopPx + titleBarPx;
        return (winX, winY, winW, winH);
    }

    private void SetWirelessStatus(string text, bool isWarning = false, bool isWorking = false)
    {
        if (WirelessStatusText == null) return;
        WirelessStatusText.Text = text;
        WirelessStatusText.Foreground = isWarning
            ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
            : isWorking
                ? new SolidColorBrush(Color.FromRgb(96, 165, 250))
                : (Brush)FindResource("AccentGreen");
    }

    private async void QuickLaunchDesktop_Click(object sender, RoutedEventArgs e)
    {
        // Prevent stacked modal popups & overlapping adb connect attempts on rapid clicks
        if (_launchingDesktop) return;
        _launchingDesktop = true;
        try
        {
            // Always ensure we find ANY active USB or Wi-Fi ADB device cleanly, with visible feedback!
            var (connected, serial, model, _, isWifi) = await _usb.GetConnectedDeviceAsync();
            if (!connected && _usb.Mode == AdbConnectionMode.WifiHotspot)
            {
                var target = !string.IsNullOrWhiteSpace(WifiConnectBox.Text) ? WifiConnectBox.Text.Trim() : _config.LastPhoneIp;
                if (!string.IsNullOrWhiteSpace(target))
                {
                    SetWirelessStatus($"Connecting DeX over Wi-Fi/Hotspot → {target}…", isWorking: true);
                    var res = await _usb.ConnectWirelessHostAsync(target);
                    bool ok = res.Contains("connected", StringComparison.OrdinalIgnoreCase) && !res.Contains("cannot", StringComparison.OrdinalIgnoreCase) && !res.Contains("failed", StringComparison.OrdinalIgnoreCase);
                    SetWirelessStatus(res, isWarning: !ok);
                    (connected, serial, model, _, isWifi) = await _usb.GetConnectedDeviceAsync();
                }
            }

            if (!connected)
            {
                ShowPage("Desktop");
                var msg = _usb.Mode == AdbConnectionMode.WifiHotspot
                    ? "No wireless phone connected yet. Enter your phone's current LAN or VPN IP (e.g. 192.168.x.x:5555) and click Connect IP, click Scan Wi-Fi, or plug in USB once and click 'Enable Wireless (USB)'."
                    : "No phone detected via ADB. Plug in your phone via USB (with USB debugging enabled) or switch to Wi-Fi / Hotspot mode.";
                SetWirelessStatus(msg, isWarning: true);
                AppendLog($"[{DateTime.Now:HH:mm:ss}] [DeX] {msg}");
                System.Windows.MessageBox.Show(this, msg, "LocalLink Desktop Mode", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool showTaskbar = TaskbarCheck.IsChecked == true;
            bool lowBw = LowBwCheck?.IsChecked == true;
            _config.InternetLowBandwidth = lowBw;
            _config.Save();
            var resStr = GetSelectedRes();
            var bounds = GetDesktopWindowBoundsPx(resStr);
            SetWirelessStatus($"Starting Desktop Mode on {model} ({(isWifi ? "Wi-Fi/ZeroTier" : "USB")}: {serial}{(lowBw ? ", 3M/30fps" : "")})…");
            _usb.LaunchDesktopDisplay(resStr, GetSelectedDpi(), null, AudioCheck.IsChecked == true, AwakeCheck.IsChecked == true, UseLocalHomeCheck.IsChecked == true, showTaskbar, showTaskbar ? bounds.MaxHeightPx : 0, bounds.WindowX, bounds.WindowY, bounds.MaxWidthPx, lowBw);
        }
        finally
        {
            _launchingDesktop = false;
        }
    }

    private void StopDesktop_Click(object sender, RoutedEventArgs e) => _usb.StopDesktopDisplay();

    private async void RefreshApps_Click(object sender, RoutedEventArgs e) => await RefreshAppsInternalAsync();

    private async Task RefreshAppsInternalAsync()
    {
        var apps = await _usb.ListLaunchableAppsAsync();
        _allApps = apps;
        ApplyAppFilter();
        var (d, f, r) = await _usb.GetDesktopFlagsAsync();
        DesktopFlagsLabel.Text = $"Android flags → desktop:{(d ? "ON" : "off")}, freeform:{(f ? "ON" : "off")}, resizable:{(r ? "ON" : "off")}  •  Double-click any app to launch on the USB virtual display.";
    }

    private void ApplyAppFilter()
    {
        if (PhoneAppsList == null || AppSearchBox == null) return;
        var q = AppSearchBox.Text.Trim().ToLowerInvariant();
        PhoneAppsList.ItemsSource = string.IsNullOrEmpty(q)
            ? _allApps
            : _allApps.Where(a => a.Label.ToLowerInvariant().Contains(q) || a.PackageName.ToLowerInvariant().Contains(q)).ToList();
    }

    private void AppSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyAppFilter();

    private void LaunchSelectedApp_Click(object sender, RoutedEventArgs e)
    {
        if (PhoneAppsList.SelectedItem is PhoneAppInfo app)
        {
            bool showTaskbar = TaskbarCheck.IsChecked == true;
            bool lowBw = LowBwCheck?.IsChecked == true;
            var resStr = GetSelectedRes();
            var bounds = GetDesktopWindowBoundsPx(resStr);
            _usb.LaunchDesktopDisplay(resStr, GetSelectedDpi(), app.PackageName, AudioCheck.IsChecked == true, AwakeCheck.IsChecked == true, true, showTaskbar, showTaskbar ? bounds.MaxHeightPx : 0, bounds.WindowX, bounds.WindowY, bounds.MaxWidthPx, lowBw);
        }
    }

    private void PhoneAppsList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => LaunchSelectedApp_Click(sender, e);

    private async void ToggleDesktopFlags_Click(object sender, RoutedEventArgs e)
    {
        var (d, _, _) = await _usb.GetDesktopFlagsAsync();
        DesktopFlagsLabel.Text = await _usb.SetDesktopFlagsAsync(!d);
        await RefreshAppsInternalAsync();
    }

    // SMS Actions
    private async void SyncSms_Click(object sender, RoutedEventArgs e) => await _server.RequestSmsSyncAsync();

    private void SmsThreadsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SmsThreadsList.SelectedItem is SmsThread t)
        {
            SmsToBox.Text = t.Address;
            SmsContactLabel.Text = t.Name;
            ShowSmsThread(t.Address);
        }
    }

    private async void SendSms_Click(object sender, RoutedEventArgs e)
    {
        var to = SmsToBox.Text.Trim();
        var body = SmsBodyBox.Text.Trim();
        if (string.IsNullOrEmpty(to) || string.IsNullOrEmpty(body)) return;
        await _server.SendSmsAsync(to, body);
        _allSms.Add(new SmsMessageItem { Address = to, Body = body, Incoming = false, DateMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        SmsBodyBox.Clear();
        RebuildSmsThreads();
    }

    // Audio Routing Actions
    private string GetAudioCodec() => (AudioCodecCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "opus";
    private int GetAudioBuffer() => int.TryParse((AudioBufCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var b) ? b : 50;

    private void AudioStartOut_Click(object sender, RoutedEventArgs e)
        => _usb.StartAudioRouting("output", GetAudioCodec(), GetAudioBuffer(), AudioDupCheck.IsChecked == true);

    private void AudioStartMic_Click(object sender, RoutedEventArgs e)
        => _usb.StartAudioRouting("mic", GetAudioCodec(), GetAudioBuffer(), false);

    private void AudioStop_Click(object sender, RoutedEventArgs e) => _usb.StopAudioRouting();

    private async void AudioRefresh_Click(object sender, RoutedEventArgs e) => await _server.SendAudioCommandAsync("status");

    private void MediaVol_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingAudioSliders || _server == null) return;
        _ = _server.SendAudioCommandAsync("set_volume", "media", (int)e.NewValue);
    }

    private void RingVol_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingAudioSliders || _server == null) return;
        _ = _server.SendAudioCommandAsync("set_volume", "ring", (int)e.NewValue);
    }

    private void AlarmVol_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingAudioSliders || _server == null) return;
        _ = _server.SendAudioCommandAsync("set_volume", "alarm", (int)e.NewValue);
    }

    private async void MediaPrev_Click(object sender, RoutedEventArgs e) => await _server.SendAudioCommandAsync("media_key", key: "prev");
    private async void MediaPlayPause_Click(object sender, RoutedEventArgs e) => await _server.SendAudioCommandAsync("media_key", key: "play_pause");
    private async void MediaNext_Click(object sender, RoutedEventArgs e) => await _server.SendAudioCommandAsync("media_key", key: "next");
    private async void MediaMute_Click(object sender, RoutedEventArgs e) => await _server.SendAudioCommandAsync("toggle_mute");

    // Files
    private void SendFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Select file(s) to send to your phone" };
        if (dlg.ShowDialog() == true) QueueFiles(dlg.FileNames);
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop) ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            QueueFiles(files);
            ShowPage("Files");
        }
    }

    private void QueueFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths)
            if (File.Exists(p)) _files.Insert(0, _server.QueueFileForPhone(p));
    }

    private void OpenReceiveFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_config.ReceiveFolder);
        Process.Start(new ProcessStartInfo { FileName = _config.ReceiveFolder, UseShellExecute = true });
    }

    private void FilesList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FilesList.SelectedItem is FileTransferItem item && File.Exists(item.LocalPath))
            Process.Start(new ProcessStartInfo { FileName = item.LocalPath, UseShellExecute = true });
    }

    // Clipboard
    private void AutoClipCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_config == null || AutoClipCheck == null) return;
        _config.AutoSyncClipboard = AutoClipCheck.IsChecked == true;
        _config.Save();
    }

    private async void SendClipboardNow_Click(object sender, RoutedEventArgs e)
    {
        var txt = ManualClipBox.Text;
        if (string.IsNullOrEmpty(txt)) return;
        await _server.SendClipboardToPhoneAsync(txt);
        _clipHistory.Insert(0, new ClipboardEntry { Direction = "PC → Phone", Text = txt, Timestamp = DateTime.Now });
        ManualClipBox.Clear();
    }

    private void ClearClipboard_Click(object sender, RoutedEventArgs e) => _clipHistory.Clear();

    private void ClipList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ClipList.SelectedItem is ClipboardEntry entry) _clipWatcher.SetTextSuppressingEcho(entry.Text);
    }

    // Camera — direct scrcpy preview + MP4 recording with mic + full phone mirror + remote shutter + rotate/flip + in-window stream
    private string GetSelectedCamSize() => (CamSizeCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "1280x720";
    private int GetSelectedCamRotation() => (CamRotateCombo?.SelectedIndex) switch { 1 => 90, 2 => 180, 3 => 270, _ => 0 };
    private bool GetSelectedCamMirror() => CamMirrorCheck?.IsChecked == true;

    private void ApplyInWindowCameraTransform()
    {
        if (CamFlipTransform == null || CamRotateTransform == null) return;
        CamFlipTransform.ScaleX = GetSelectedCamMirror() ? -1 : 1;
        CamRotateTransform.Angle = GetSelectedCamRotation();
    }

    private void CamTransform_Changed(object sender, RoutedEventArgs e)
    {
        if (_config == null || CamRotateCombo == null || CamMirrorCheck == null) return;
        _config.CameraRotation = GetSelectedCamRotation();
        _config.CameraMirror = GetSelectedCamMirror();
        _config.Save();
        ApplyInWindowCameraTransform();
        if (_usb.IsDirectCameraRunning)
        {
            _usb.StartDirectCamera(_usb.ActiveCameraFacing, _usb.ActiveCameraSize, _usb.IsDirectCameraRecording, _config.RecordingFolder, _usb.ActiveCameraWithMic, _usb.ActiveCameraTorch, _config.CameraRotation, _config.CameraMirror);
        }
    }

    private void DirectCamBack_Click(object sender, RoutedEventArgs e)
        => _usb.StartDirectCamera("back", GetSelectedCamSize(), recordToPc: false, withMic: false, torch: CamTorchCheck.IsChecked == true, rotationDeg: GetSelectedCamRotation(), mirror: GetSelectedCamMirror());

    private void DirectCamFront_Click(object sender, RoutedEventArgs e)
        => _usb.StartDirectCamera("front", GetSelectedCamSize(), recordToPc: false, withMic: false, torch: false, rotationDeg: GetSelectedCamRotation(), mirror: GetSelectedCamMirror());

    private void RecordCamBack_Click(object sender, RoutedEventArgs e)
        => _usb.StartDirectCamera("back", GetSelectedCamSize(), recordToPc: true, recordFolder: _config.RecordingFolder, withMic: CamMicCheck.IsChecked == true, torch: CamTorchCheck.IsChecked == true, rotationDeg: GetSelectedCamRotation(), mirror: GetSelectedCamMirror());

    private void RecordCamFront_Click(object sender, RoutedEventArgs e)
        => _usb.StartDirectCamera("front", GetSelectedCamSize(), recordToPc: true, recordFolder: _config.RecordingFolder, withMic: CamMicCheck.IsChecked == true, torch: false, rotationDeg: GetSelectedCamRotation(), mirror: GetSelectedCamMirror());

    private async void MirrorPhoneCam_Click(object sender, RoutedEventArgs e)
    {
        CamStatusText.Text = "Opening full phone Camera app mirror…";
        await _usb.StartMirrorPhoneCameraAsync();
    }

    private async void CamShutter_Click(object sender, RoutedEventArgs e)
    {
        // Trigger Volume Up shutter on active DeX display if Camera is open there, else phone Display #0
        await _usb.TriggerCameraShutterAsync(_usb.ActiveDisplayId);
        CamStatusText.Text = "Sent Shutter (Vol+) to phone camera!";
    }

    private void OpenRecordingsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_config.RecordingFolder);
        Process.Start(new ProcessStartInfo("explorer.exe", _config.RecordingFolder) { UseShellExecute = true });
    }

    private void OpenSnapshotsFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_config.SnapshotFolder);
        Process.Start(new ProcessStartInfo("explorer.exe", _config.SnapshotFolder) { UseShellExecute = true });
    }

    private async void CamStartBack_Click(object sender, RoutedEventArgs e)
    {
        if (_server.ConnectedClients == 0)
        {
            CamStatusText.Text = "Phone app not connected — use 'Rear Camera' or 'Record Rear (MP4)' above, or click Quick-Pair on Dashboard!";
            return;
        }
        CamStatusText.Text = "Requesting rear camera…";
        await _server.SendCameraCommandAsync("start", "back");
    }

    private async void CamStartFront_Click(object sender, RoutedEventArgs e)
    {
        if (_server.ConnectedClients == 0)
        {
            CamStatusText.Text = "Phone app not connected — use 'Front Camera' or 'Record Front (MP4)' above, or click Quick-Pair on Dashboard!";
            return;
        }
        CamStatusText.Text = "Requesting front camera…";
        await _server.SendCameraCommandAsync("start", "front");
    }

    private async void CamStop_Click(object sender, RoutedEventArgs e)
    {
        bool wasRec = _usb.IsDirectCameraRecording;
        var lastPath = _usb.LastRecordingPath;
        _usb.StopDirectCamera();
        _usb.StopMirrorPhoneCamera();
        if (wasRec && !string.IsNullOrEmpty(lastPath))
            CamStatusText.Text = File.Exists(lastPath) ? $"Saved video → {Path.GetFileName(lastPath)}" : "Stopped recording";
        if (_server.ConnectedClients > 0)
            await _server.SendCameraCommandAsync("stop");
    }

    private void PhotoRear_Click(object sender, RoutedEventArgs e)
        => CapturePhotoForLens("back");

    private void PhotoFront_Click(object sender, RoutedEventArgs e)
        => CapturePhotoForLens("front");

    private void CapturePhotoForLens(string facing)
    {
        if ((_usb.IsDirectCameraRunning && _usb.ActiveCameraFacing.Equals(facing, StringComparison.OrdinalIgnoreCase))
            || _usb.IsMirrorCameraRunning)
        {
            CamSnapshot_Click(this, new RoutedEventArgs());
            return;
        }
        // Open that lens preview (floating bar has Photo + Rotate + Flip + Switch + Stop ready!)
        _usb.StartDirectCamera(facing, GetSelectedCamSize(), recordToPc: false, withMic: false, torch: facing == "back" && CamTorchCheck.IsChecked == true, rotationDeg: GetSelectedCamRotation(), mirror: GetSelectedCamMirror());
        CamStatusText.Text = $"Opened {(facing == "front" ? "front" : "rear")} camera — click '📸 Photo' on the floating bar to capture!";
    }

    private void CamSnapshot_Click(object sender, RoutedEventArgs e)
    {
        // Prefer direct/mirror scrcpy camera window if open, else companion app stream
        var directPath = _usb.CaptureDirectCameraWindowSnapshot(_config.SnapshotFolder);
        if (directPath != null)
        {
            CamStatusText.Text = $"Saved photo → {Path.GetFileName(directPath)}";
            AppendLog($"[{DateTime.Now:HH:mm:ss}] Saved camera photo: {directPath}");
            return;
        }
        var jpg = _server.LatestJpeg;
        if (jpg == null || jpg.Length == 0)
        {
            CamStatusText.Text = "No active camera preview — start Rear/Front Camera or Mirror Full Phone Camera first.";
            return;
        }
        Directory.CreateDirectory(_config.SnapshotFolder);
        var path = Path.Combine(_config.SnapshotFolder, $"LocalLink_{DateTime.Now:yyyyMMdd_HHmmss}.jpg");
        File.WriteAllBytes(path, jpg);
        CamStatusText.Text = $"Saved photo → {Path.GetFileName(path)}";
        AppendLog($"[{DateTime.Now:HH:mm:ss}] Saved camera snapshot: {path}");
    }

    // Notifications + Inline Reply
    private void PopupCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_config == null || NotifPopupCheck == null) return;
        _config.ShowNotificationPopups = NotifPopupCheck.IsChecked == true;
        _config.Save();
    }

    private void RemotePerm_Changed(object sender, RoutedEventArgs e)
    {
        if (_config == null || RemoteInputCheck == null || RemoteFilesCheck == null ||
            RemoteTasksCheck == null || RemoteScreenCheck == null || RemotePowerCheck == null) return;
        _config.AllowRemoteInput = RemoteInputCheck.IsChecked == true;
        _config.AllowRemoteFiles = RemoteFilesCheck.IsChecked == true;
        _config.AllowRemoteTasks = RemoteTasksCheck.IsChecked == true;
        _config.AllowRemoteScreen = RemoteScreenCheck.IsChecked == true;
        _config.AllowRemotePower = RemotePowerCheck.IsChecked == true;
        _config.Save();
    }

    private void ClearNotifs_Click(object sender, RoutedEventArgs e) => _notifs.Clear();

    private async void ReplyNotif_Click(object sender, RoutedEventArgs e)
    {
        if (NotifsList.SelectedItem is not NotificationItem item || !item.CanReply)
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] Select a notification marked '↩ Reply' first.");
            return;
        }
        var txt = NotifReplyBox.Text.Trim();
        if (string.IsNullOrEmpty(txt)) return;
        await _server.SendNotificationReplyAsync(item.Id, txt);
        NotifReplyBox.Clear();
    }
}
