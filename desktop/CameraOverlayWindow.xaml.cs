using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;

namespace LocalLink.Desktop;

/// <summary>
/// Slim always-on-top floating control bar shown alongside Direct Camera / Recording windows:
/// Live REC timer, one-click Stop &amp; Save, Take Photo (Rear or Front), and Switch Camera.
/// Auto-hides cleanly whenever the scrcpy camera window closes.
/// </summary>
public partial class CameraOverlayWindow : Window
{
    private readonly UsbDesktopManager _usb;
    private readonly AppConfig _config;
    private readonly DispatcherTimer _timer;
    private DateTime _startedAt;
    private bool _recording;

    public event Action<string>? StatusUpdated;

    public CameraOverlayWindow(UsbDesktopManager usb, AppConfig config)
    {
        InitializeComponent();
        _usb = usb;
        _config = config;
        PositionTopCenter();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += Timer_Tick;
    }

    private void PositionTopCenter()
    {
        var work = SystemParameters.WorkArea;
        Width = Math.Min(580, Math.Max(360, work.Width - 32));
        Left = work.Left + (work.Width - Width) / 2;
        Top = work.Top + 10;
    }

    public void ShowForCamera(bool isRecording, string facing)
    {
        _recording = isRecording;
        _startedAt = DateTime.UtcNow;
        var lensLbl = facing.Equals("front", StringComparison.OrdinalIgnoreCase) ? "FRONT" : "REAR";
        StatusDot.Fill = isRecording
            ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
            : new SolidColorBrush(Color.FromRgb(16, 185, 129));
        StatusLabel.Text = isRecording ? $"REC 00:00 • {lensLbl}" : $"LIVE • {lensLbl}";
        StopBtn.Content = isRecording ? "■ Stop & Save" : "■ Stop";
        PositionTopCenter();
        Show();
        _timer.Start();
    }

    public void HideOverlay()
    {
        _timer.Stop();
        if (IsVisible) Hide();
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        // Self-healing watchdog: never leave floating bar stuck after camera window closes
        if (!_usb.IsDirectCameraRunning && !_usb.IsMirrorCameraRunning)
        {
            HideOverlay();
            return;
        }
        var lensLbl = _usb.ActiveCameraFacing.Equals("front", StringComparison.OrdinalIgnoreCase) ? "FRONT" : "REAR";
        if (_recording)
        {
            var elapsed = DateTime.UtcNow - _startedAt;
            StatusLabel.Text = $"REC {(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00} • {lensLbl}";
            StatusDot.Opacity = StatusDot.Opacity < 0.9 ? 1.0 : 0.45;
        }
        else
        {
            StatusLabel.Text = $"LIVE • {lensLbl}";
            StatusDot.Opacity = 1.0;
        }
    }

    private void Photo_Click(object sender, RoutedEventArgs e)
    {
        var path = _usb.CaptureDirectCameraWindowSnapshot(_config.SnapshotFolder);
        if (path != null)
        {
            var name = Path.GetFileName(path);
            StatusLabel.Text = $"Saved photo ✓";
            StatusUpdated?.Invoke($"Saved photo → {name}");
        }
        else
        {
            StatusUpdated?.Invoke("Camera window not ready yet — try again in a second.");
        }
    }

    private void Rotate_Click(object sender, RoutedEventArgs e)
    {
        int nextRot = (_usb.ActiveCameraRotation + 180) % 360;
        _config.CameraRotation = nextRot;
        _config.Save();
        _usb.StartDirectCamera(_usb.ActiveCameraFacing, _usb.ActiveCameraSize, _usb.IsDirectCameraRecording, _config.RecordingFolder, _usb.ActiveCameraWithMic, _usb.ActiveCameraTorch, nextRot, _usb.ActiveCameraMirror);
        StatusUpdated?.Invoke($"Camera rotated → {nextRot}°");
    }

    private void Flip_Click(object sender, RoutedEventArgs e)
    {
        bool nextMirror = !_usb.ActiveCameraMirror;
        _config.CameraMirror = nextMirror;
        _config.Save();
        _usb.StartDirectCamera(_usb.ActiveCameraFacing, _usb.ActiveCameraSize, _usb.IsDirectCameraRecording, _config.RecordingFolder, _usb.ActiveCameraWithMic, _usb.ActiveCameraTorch, _usb.ActiveCameraRotation, nextMirror);
        StatusUpdated?.Invoke(nextMirror ? "Camera mirror flip: ON" : "Camera mirror flip: OFF");
    }

    private void Switch_Click(object sender, RoutedEventArgs e)
    {
        var next = _usb.ActiveCameraFacing.Equals("front", StringComparison.OrdinalIgnoreCase) ? "back" : "front";
        _usb.StartDirectCamera(next, _usb.ActiveCameraSize, _usb.IsDirectCameraRecording, _config.RecordingFolder, _usb.ActiveCameraWithMic, _usb.ActiveCameraTorch, _usb.ActiveCameraRotation, _usb.ActiveCameraMirror);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _usb.StopDirectCamera();
        _usb.StopMirrorPhoneCamera();
        HideOverlay();
    }

    private void Bar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try { DragMove(); } catch { }
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
