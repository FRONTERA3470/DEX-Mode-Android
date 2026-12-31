using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;

namespace LocalLink.Desktop;

public partial class DesktopTaskbarWindow : Window
{
    private readonly UsbDesktopManager _usb;
    private readonly AppConfig _config;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _visibilityTimer;
    private List<PhoneAppInfo> _running = new();
    private int _displayId = -1;
    private bool _refreshing;
    private bool _sessionActive;
    private DateTime _shownAtUtc = DateTime.MinValue;
    private DateTime _lastBatteryCheck = DateTime.MinValue;
    private double _lastDockedLeft = double.NaN;
    private double _lastDockedTop = double.NaN;
    private double _lastDockedWidth = double.NaN;
    private int _lastWidthTier = -1;

    public bool IsSessionActive => _sessionActive;

    private const uint GA_ROOTOWNER = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    public DesktopTaskbarWindow(UsbDesktopManager usb, AppConfig config)
    {
        InitializeComponent();
        _usb = usb;
        _config = config;

        PositionAtBottomCenter();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += async (_, _) => await RefreshStatusAsync();
        _timer.Start();

        _visibilityTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _visibilityTimer.Tick += (_, _) => SyncVisibilityWithDesktopWindow();
        UpdateClock();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _lastDockedLeft = double.NaN;
            PositionAtBottomCenter(_usb.DesktopWindowHandle);
            RebuildRunningPills();
        });
    }

    private void PositionAtBottomCenter(IntPtr scrcpyHwnd = default)
    {
        var work = SystemParameters.WorkArea;
        double targetLeft, targetTop, targetWidth;

        if (scrcpyHwnd != IntPtr.Zero && TryGetWindowClientDipRect(scrcpyHwnd, out var cLeft, out var cTop, out var cWidth, out var cHeight))
        {
            double cBottom = cTop + cHeight;
            targetWidth = cWidth >= 436
                ? Math.Max(420, Math.Min(1180, cWidth - 16))
                : Math.Max(300, cWidth - 8);
            targetLeft = cLeft + (cWidth - targetWidth) / 2.0;

            // Keep horizontally within desktop work area bounds
            if (targetLeft < work.Left + 4) targetLeft = work.Left + 4;
            if (targetLeft + targetWidth > work.Right - 4) targetLeft = Math.Max(work.Left + 4, work.Right - targetWidth - 4);

            // Dock directly BELOW the scrcpy window when there is room (avoids overlapping apps/Start Menu),
            // otherwise tuck cleanly INSIDE the bottom edge (e.g. when maximized or dragged low).
            double belowTop = cBottom + 2;
            double insideTop = Math.Min(cBottom - Height - 6, work.Bottom - Height - 6);
            targetTop = (belowTop + Height + 4 <= work.Bottom) ? belowTop : insideTop;
            if (targetTop < work.Top + 4) targetTop = work.Top + 4;
        }
        else
        {
            targetWidth = Math.Max(520, Math.Min(1180, work.Width - 24));
            targetLeft = work.Left + (work.Width - targetWidth) / 2;
            targetTop = work.Bottom - Height - 6;
        }

        bool movedOrResized = double.IsNaN(_lastDockedLeft)
            || Math.Abs(targetLeft - _lastDockedLeft) >= 0.5
            || Math.Abs(targetTop - _lastDockedTop) >= 0.5
            || Math.Abs(targetWidth - _lastDockedWidth) >= 0.5;

        if (!movedOrResized) return;

        _lastDockedLeft = targetLeft;
        _lastDockedTop = targetTop;
        _lastDockedWidth = targetWidth;
        Width = targetWidth;
        Left = targetLeft;
        Top = targetTop;

        bool compact = Width < 900;
        bool tiny = Width < 760;
        bool micro = Width < 560;
        if (DisplayBadge?.Parent is FrameworkElement badgeBorder)
            badgeBorder.Visibility = micro ? Visibility.Collapsed : Visibility.Visible;
        if (SearchBtn != null) SearchBtn.Content = tiny ? "🔍" : (compact ? "🔍" : "🔍 Search");
        if (BackBtn != null) BackBtn.Content = tiny ? "◁" : "◁ Back";
        if (HomeBtn != null) HomeBtn.Content = tiny ? "○" : "○ Home";
        if (DateLabel != null) DateLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        if (RecentsCardBorder != null)
        {
            RecentsCardBorder.Width = Math.Min(440, Math.Max(280, Width - 24));
            RecentsCardBorder.MaxHeight = Math.Min(420, Math.Max(220, work.Height - 92));
        }

        int tier = Width < 760 ? 0 : (Width < 920 ? 1 : (Width < 1080 ? 2 : 3));
        if (tier != _lastWidthTier)
        {
            _lastWidthTier = tier;
            RebuildRunningPills();
        }
    }

    private bool TryGetWindowClientDipRect(IntPtr hWnd, out double left, out double top, out double width, out double height)
    {
        left = top = width = height = 0;
        if (hWnd == IntPtr.Zero || !GetClientRect(hWnd, out var rc)) return false;
        int wPx = rc.Right - rc.Left;
        int hPx = rc.Bottom - rc.Top;
        if (wPx < 100 || hPx < 100) return false;
        var pt = new POINT { X = 0, Y = 0 };
        if (!ClientToScreen(hWnd, ref pt)) return false;

        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget != null)
        {
            var m = src.CompositionTarget.TransformFromDevice;
            var tl = m.Transform(new System.Windows.Point(pt.X, pt.Y));
            var br = m.Transform(new System.Windows.Point(pt.X + wPx, pt.Y + hPx));
            left = tl.X;
            top = tl.Y;
            width = br.X - tl.X;
            height = br.Y - tl.Y;
        }
        else
        {
            left = pt.X;
            top = pt.Y;
            width = wPx;
            height = hPx;
        }
        return true;
    }

    public async void ShowForDisplay(int displayId, List<PhoneAppInfo> cachedApps)
    {
        _displayId = displayId;
        _sessionActive = true;
        _shownAtUtc = DateTime.UtcNow;
        var mode = _usb.ActiveIsWireless ? "Wi-Fi/Hotspot" : "USB";
        DisplayBadge.Text = $"{mode} • #{displayId}";
        RecentsTitle.Text = $"Open Apps — Display #{displayId}";
        _running.Clear();
        _lastBatteryCheck = DateTime.MinValue;
        _lastDockedLeft = double.NaN;
        RebuildRunningPills();
        PositionAtBottomCenter(_usb.DesktopWindowHandle);
        Show();
        _visibilityTimer.Start();
        await RefreshStatusAsync();
    }

    public void HideTaskbar()
    {
        _sessionActive = false;
        _displayId = -1;
        _visibilityTimer.Stop();
        _running.Clear();
        _lastBatteryCheck = DateTime.MinValue;
        RecentsPopup.IsOpen = false;
        RebuildRunningPills();
        if (IsVisible) Hide();
    }

    private void SyncVisibilityWithDesktopWindow()
    {
        if (!_sessionActive)
        {
            _visibilityTimer.Stop();
            if (IsVisible) Hide();
            return;
        }

        // Sub-second self-healing: hide immediately if scrcpy exited for any reason
        if (!_usb.IsDesktopRunning)
        {
            HideTaskbar();
            return;
        }

        var scrcpyHwnd = _usb.DesktopWindowHandle;
        if (scrcpyHwnd == IntPtr.Zero)
        {
            // Brief grace period while scrcpy creates its window on startup
            if ((DateTime.UtcNow - _shownAtUtc).TotalSeconds > 3 && IsVisible)
            {
                RecentsPopup.IsOpen = false;
                Hide();
            }
            return;
        }

        bool scrcpyMinimizedOrHidden = IsIconic(scrcpyHwnd) || !IsWindowVisible(scrcpyHwnd);
        bool shouldShow = false;
        if (!scrcpyMinimizedOrHidden)
        {
            var fg = GetForegroundWindow();
            var myHwnd = new WindowInteropHelper(this).Handle;
            if (fg == scrcpyHwnd || (myHwnd != IntPtr.Zero && fg == myHwnd))
            {
                shouldShow = true;
            }
            else if (fg != IntPtr.Zero && myHwnd != IntPtr.Zero && GetAncestor(fg, GA_ROOTOWNER) == myHwnd)
            {
                shouldShow = true;
            }
            else if (RecentsPopup.IsOpen && fg != IntPtr.Zero)
            {
                GetWindowThreadProcessId(fg, out uint fgPid);
                shouldShow = fgPid == (uint)Environment.ProcessId;
            }
            // Brief grace period right after launching Desktop Mode before scrcpy steals focus
            else if ((DateTime.UtcNow - _shownAtUtc).TotalSeconds < 1.5)
            {
                shouldShow = true;
            }
        }

        if (shouldShow)
        {
            PositionAtBottomCenter(scrcpyHwnd);
            if (!IsVisible) Show();
        }
        else if (IsVisible)
        {
            RecentsPopup.IsOpen = false;
            Hide();
        }
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        ClockLabel.Text = now.ToString("HH:mm");
        DateLabel.Text = now.ToString("dd-MM-yyyy");
    }

    private async Task RefreshStatusAsync()
    {
        UpdateClock();
        // Self-healing watchdog: if scrcpy/Desktop Mode is no longer running, ALWAYS hide the taskbar!
        if ((IsVisible || _sessionActive) && !_usb.IsDesktopRunning)
        {
            HideTaskbar();
            return;
        }
        // Never spawn adb while taskbar is hidden or another adb check is in flight
        if (!IsVisible || _displayId < 0 || _refreshing) return;
        if ((DateTime.UtcNow - _lastBatteryCheck).TotalSeconds < 15) return;
        _refreshing = true;
        try
        {
            _lastBatteryCheck = DateTime.UtcNow;
            var pct = await _usb.GetPhoneBatteryPercentAsync();
            BatteryLabel.Text = pct >= 0 ? $"{pct}%" : "--%";
            if (pct >= 0)
            {
                BatteryFillBar.Width = Math.Max(2, Math.Min(16.4, 16.4 * pct / 100.0));
                BatteryFillBar.Background = pct >= 40
                    ? new SolidColorBrush(Color.FromRgb(16, 185, 129))   // green
                    : pct >= 20
                        ? new SolidColorBrush(Color.FromRgb(245, 158, 11)) // amber
                        : new SolidColorBrush(Color.FromRgb(239, 68, 68)); // red
            }
            else
            {
                BatteryFillBar.Width = 0;
            }
            AudioToggleBtn.Background = _usb.IsAudioStreaming
                ? new SolidColorBrush(Color.FromRgb(16, 185, 129))
                : new SolidColorBrush(Color.FromRgb(29, 40, 58));
            await RefreshRunningAppsAsync(rebuildPopup: RecentsPopup.IsOpen);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async Task RefreshRunningAppsAsync(bool rebuildPopup)
    {
        if (_displayId < 0) return;
        _running = await _usb.ListRunningAppsOnDisplayAsync(_displayId);
        RebuildRunningPills();
        if (rebuildPopup) RebuildRecentsPopup();
    }

    private async void LaunchApp(PhoneAppInfo app)
    {
        if (_displayId < 0) return;
        RecentsPopup.IsOpen = false;
        await _usb.LaunchAppOnDisplayAsync(_displayId, !string.IsNullOrEmpty(app.Component) ? app.Component : app.PackageName);
        if (_running.All(r => !r.PackageName.Equals(app.PackageName, StringComparison.OrdinalIgnoreCase)))
        {
            _running.Insert(0, app);
            RebuildRunningPills();
        }
    }

    private void RebuildRunningPills()
    {
        RunningAppsPanel.Children.Clear();
        int maxPills = Width < 760 ? 1 : (Width < 920 ? 2 : (Width < 1080 ? 3 : 5));
        foreach (var app in _running.Take(maxPills))
        {
            var container = new StackPanel { Orientation = System.Windows.Controls.Orientation.Vertical, Margin = new Thickness(3, 0, 3, 0) };
            var btn = new Button
            {
                Style = (Style)FindResource("TbBtn"),
                Content = new TextBlock { Text = app.Label, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = Width < 920 ? 78 : 108 },
                Background = new SolidColorBrush(Color.FromRgb(29, 40, 58)),
                Foreground = Brushes.White,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5
            };
            btn.Click += (_, _) => LaunchApp(app);
            var indicator = new Border
            {
                Height = 3,
                Width = 18,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.FromRgb(96, 165, 250)),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0)
            };
            container.Children.Add(btn);
            container.Children.Add(indicator);
            RunningAppsPanel.Children.Add(container);
        }
    }

    private void RebuildRecentsPopup()
    {
        RecentsListPanel.Children.Clear();
        RecentsEmptyText.Visibility = _running.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var app in _running)
        {
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 8, 8, 8),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var dock = new DockPanel();
            var closeBtn = new Button
            {
                Style = (Style)FindResource("TbDangerBtn"),
                Content = "✕",
                ToolTip = $"Close {app.Label}",
                Width = 28,
                Height = 28,
                FontSize = 11,
                Margin = new Thickness(8, 0, 0, 0)
            };
            var pkgCopy = app.PackageName;
            closeBtn.Click += async (_, e) =>
            {
                e.Handled = true;
                await _usb.StopAppAsync(pkgCopy);
                await Task.Delay(350);
                await RefreshRunningAppsAsync(rebuildPopup: true);
            };
            DockPanel.SetDock(closeBtn, Dock.Right);
            dock.Children.Add(closeBtn);

            var openBtn = new Button
            {
                Style = (Style)FindResource("TbBtn"),
                Background = Brushes.Transparent,
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Padding = new Thickness(4, 2, 4, 2)
            };
            var textStack = new StackPanel();
            textStack.Children.Add(new TextBlock
            {
                Text = app.Label,
                Foreground = Brushes.White,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold
            });
            textStack.Children.Add(new TextBlock
            {
                Text = app.PackageName,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 10.5
            });
            openBtn.Content = textStack;
            openBtn.Click += (_, _) => LaunchApp(app);
            dock.Children.Add(openBtn);

            card.Child = dock;
            RecentsListPanel.Children.Add(card);
        }
    }

    // Start & Search open the real Windows 11 Android Start Menu (with app icons!)
    private async void StartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayId < 0) return;
        RecentsPopup.IsOpen = false;
        await _usb.LaunchAppOnDisplayAsync(_displayId, "com.locallink.app/.DesktopHomeActivity", "--ez hide_inner_bar true --es open_menu toggle");
    }

    private async void SearchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayId < 0) return;
        RecentsPopup.IsOpen = false;
        await _usb.LaunchAppOnDisplayAsync(_displayId, "com.locallink.app/.DesktopHomeActivity", "--ez hide_inner_bar true --es open_menu search");
    }

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_displayId >= 0) await _usb.SendDisplayKeyAsync(_displayId, 4);
    }

    private async void Home_Click(object sender, RoutedEventArgs e)
    {
        if (_displayId < 0) return;
        RecentsPopup.IsOpen = false;
        await _usb.LaunchAppOnDisplayAsync(_displayId, "com.locallink.app/.DesktopHomeActivity", "--ez hide_inner_bar true --es open_menu close");
    }

    private async void Recents_Click(object sender, RoutedEventArgs e)
    {
        if (_displayId < 0) return;
        RecentsPopup.PlacementTarget = RecentsBtn;
        bool willOpen = !RecentsPopup.IsOpen;
        RecentsPopup.IsOpen = willOpen;
        if (willOpen)
        {
            await RefreshRunningAppsAsync(rebuildPopup: true);
        }
    }

    private async void RecentsRefresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshRunningAppsAsync(rebuildPopup: true);
    }

    private async void Shutter_Click(object sender, RoutedEventArgs e)
    {
        if (_displayId >= 0) await _usb.TriggerCameraShutterAsync(_displayId);
    }

    private async void Shot_Click(object sender, RoutedEventArgs e)
    {
        if (_displayId >= 0) await _usb.CaptureDisplayScreenshotAsync(_displayId, _config.SnapshotFolder);
    }

    private void AudioToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_usb.IsAudioStreaming) _usb.StopAudioRouting();
        else _usb.StartAudioRouting("output", "opus", 50, false);
        _ = RefreshStatusAsync();
    }

    private void CloseDesktop_Click(object sender, RoutedEventArgs e)
    {
        _usb.StopDesktopDisplay();
        HideTaskbar();
    }

    protected override void OnClosed(EventArgs e)
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _visibilityTimer.Stop();
        _timer.Stop();
        base.OnClosed(e);
    }
}
