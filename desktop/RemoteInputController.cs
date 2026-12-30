using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalLink.Desktop;

/// <summary>
/// 100% local-only Windows input, media, presentation, file explorer, task manager, screen preview,
/// and power controller for LocalLink. Zero external servers, zero telemetry, zero game-controller bloat.
/// Authenticates every UDP datagram with the active pairing token using constant-time comparison.
/// </summary>
public sealed class RemoteInputController : IDisposable
{
    private readonly AppConfig _config;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _screenLock = new(1, 1);
    private readonly object _codecLock = new();
    private ImageCodecInfo? _jpegCodec;
    private long _packetsAccepted;
    private long _packetsRejected;
    private long _screenCaptures;

    public long TotalPacketsAccepted => Interlocked.Read(ref _packetsAccepted);
    public long TotalPacketsRejected => Interlocked.Read(ref _packetsRejected);
    public long TotalScreenCaptures => Interlocked.Read(ref _screenCaptures);

    public event Action<string>? LogMessage;

    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "lsaiso", "svchost", "dwm", "fontdrvhost", "sihost",
        "explorer", "LocalLink", "audiodg", "spoolsv"
    };

    private static readonly Dictionary<string, ushort> VirtualKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ENTER"] = 0x0D, ["BACK"] = 0x08, ["DEL"] = 0x2E, ["TAB"] = 0x09, ["ESC"] = 0x1B, ["SPACE"] = 0x20,
        ["UP"] = 0x26, ["DOWN"] = 0x28, ["LEFT"] = 0x25, ["RIGHT"] = 0x27,
        ["HOME"] = 0x24, ["END"] = 0x23, ["PGUP"] = 0x21, ["PGDN"] = 0x22,
        ["F1"] = 0x70, ["F2"] = 0x71, ["F3"] = 0x72, ["F4"] = 0x73, ["F5"] = 0x74, ["F6"] = 0x75,
        ["F7"] = 0x76, ["F8"] = 0x77, ["F9"] = 0x78, ["F10"] = 0x79, ["F11"] = 0x7A, ["F12"] = 0x7B,
        ["NUM_0"] = 0x60, ["NUM_1"] = 0x61, ["NUM_2"] = 0x62, ["NUM_3"] = 0x63, ["NUM_4"] = 0x64,
        ["NUM_5"] = 0x65, ["NUM_6"] = 0x66, ["NUM_7"] = 0x67, ["NUM_8"] = 0x68, ["NUM_9"] = 0x69,
        ["NUM_DOT"] = 0x6E, ["NUM_PLUS"] = 0x6B, ["NUM_MINUS"] = 0x6D, ["NUM_MUL"] = 0x6A, ["NUM_DIV"] = 0x6F,
        ["NUM_ENTER"] = 0x0D,
        ["VOL_UP"] = 0xAF, ["VOL_DN"] = 0xAE, ["MUTE"] = 0xAD,
        ["PLAY"] = 0xB3, ["NEXT"] = 0xB0, ["PREV"] = 0xB1, ["STOP"] = 0xB2,
        ["PPT_START"] = 0x74, ["PPT_NEXT"] = 0x27, ["PPT_PREV"] = 0x25, ["PPT_BLACK"] = 0x42, ["PPT_ESC"] = 0x1B
    };

    private static readonly Dictionary<string, ushort[]> Chords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CTRL_C"] = [0x11, 0x43],
        ["CTRL_V"] = [0x11, 0x56],
        ["CTRL_X"] = [0x11, 0x58],
        ["CTRL_Z"] = [0x11, 0x5A],
        ["CTRL_Y"] = [0x11, 0x59],
        ["CTRL_A"] = [0x11, 0x41],
        ["CTRL_S"] = [0x11, 0x53],
        ["ALT_TAB"] = [0x12, 0x09],
        ["ALT_F4"] = [0x12, 0x73],
        ["WIN_D"] = [0x5B, 0x44],
        ["WIN_E"] = [0x5B, 0x45],
        ["WIN_L"] = [0x5B, 0x4C],
        ["WIN_LEFT"] = [0x5B, 0x25],
        ["WIN_RIGHT"] = [0x5B, 0x27],
        ["TASKMGR"] = [0x11, 0x10, 0x1B], // Ctrl+Shift+Esc
        ["PPT_CUR"] = [0x10, 0x74]        // Shift+F5
    };

    public RemoteInputController(AppConfig config)
    {
        _config = config;
        _jpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.ReceiveBufferSize = 256 * 1024;
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _config.RemoteInputPort));
            _ = Task.Run(() => ReceiveLoopAsync(ct), ct);
            Log($"Local remote-input UDP server listening on port {_config.RemoteInputPort} (token-auth, LAN/hotspot only)");
        }
        catch (Exception ex)
        {
            Log($"Remote input UDP unavailable: {ex.Message}");
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp != null)
        {
            try
            {
                var res = await _udp.ReceiveAsync(ct);
                if (res.Buffer.Length < 10 || res.Buffer.Length > 2048)
                {
                    Interlocked.Increment(ref _packetsRejected);
                    continue;
                }
                if (!_config.AllowRemoteInput)
                {
                    Interlocked.Increment(ref _packetsRejected);
                    continue;
                }

                var msg = Encoding.UTF8.GetString(res.Buffer);
                if (!TryParseAndExecute(msg))
                    Interlocked.Increment(ref _packetsRejected);
                else
                    Interlocked.Increment(ref _packetsAccepted);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    /// <summary>
    /// Validates pairing token prefix and executes one remote mouse/keyboard/media/PPT command.
    /// Format: "&lt;PAIRING_TOKEN&gt;|&lt;OP&gt; [args]"
    /// Exposed internally for automated stress testing.
    /// </summary>
    public bool TryParseAndExecute(string packet, bool dryRun = false)
    {
        if (string.IsNullOrEmpty(packet) || packet.Length > 2048) return false;
        int bar = packet.IndexOf('|');
        if (bar <= 0 || bar + 1 >= packet.Length) return false;

        var supplied = Encoding.UTF8.GetBytes(packet[..bar].Trim().ToUpperInvariant());
        var expected = Encoding.UTF8.GetBytes((_config.PairingToken ?? "").Trim().ToUpperInvariant());
        if (expected.Length == 0 || supplied.Length != expected.Length ||
            !CryptographicOperations.FixedTimeEquals(supplied, expected))
            return false;

        var payload = packet[(bar + 1)..];
        if (payload.Length == 0) return false;

        char op = payload[0];
        var arg = payload.Length > 2 && payload[1] == ' ' ? payload[2..] : "";

        switch (op)
        {
            case 'M': // relative move: M dx dy
            {
                var sp = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (sp.Length != 2 || !int.TryParse(sp[0], out var dx) || !int.TryParse(sp[1], out var dy))
                    return false;
                dx = Math.Clamp(dx, -400, 400);
                dy = Math.Clamp(dy, -400, 400);
                if (!dryRun) SendMouseMove(dx, dy);
                return true;
            }
            case 'A': // normalized absolute move: A 0.5 0.5
            {
                var sp = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (sp.Length != 2 ||
                    !double.TryParse(sp[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var nx) ||
                    !double.TryParse(sp[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ny))
                    return false;
                if (double.IsNaN(nx) || double.IsNaN(ny)) return false;
                nx = Math.Clamp(nx, 0.0, 1.0);
                ny = Math.Clamp(ny, 0.0, 1.0);
                if (!dryRun) SendMouseAbsolute(nx, ny);
                return true;
            }
            case 'C': // click: C L|R|M
                if (arg is not ("L" or "R" or "M")) return false;
                if (!dryRun) SendMouseClick(arg[0]);
                return true;
            case 'D': // down: D L|R|M
                if (arg is not ("L" or "R" or "M")) return false;
                if (!dryRun) SendMouseButton(arg[0], down: true);
                return true;
            case 'U': // up: U L|R|M
                if (arg is not ("L" or "R" or "M")) return false;
                if (!dryRun) SendMouseButton(arg[0], down: false);
                return true;
            case 'W': // wheel: W dx dy
            {
                var sp = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (sp.Length != 2 || !int.TryParse(sp[0], out var wx) || !int.TryParse(sp[1], out var wy))
                    return false;
                wx = Math.Clamp(wx, -2400, 2400);
                wy = Math.Clamp(wy, -2400, 2400);
                if (!dryRun) SendMouseWheel(wx, wy);
                return true;
            }
            case 'K': // named key or shortcut chord
            {
                var key = arg.Trim();
                if (key.Length == 0 || key.Length > 24) return false;
                if (Chords.TryGetValue(key, out var chord))
                {
                    if (!dryRun) SendKeyChord(chord);
                    return true;
                }
                if (VirtualKeys.TryGetValue(key, out var vk))
                {
                    if (!dryRun) SendVirtualKey(vk);
                    return true;
                }
                return false;
            }
            case 'T': // Unicode text typing
            {
                if (arg.Length == 0 || arg.Length > 512) return false;
                if (!dryRun) SendUnicodeText(arg);
                return true;
            }
            default:
                return false;
        }
    }

    // ---- Safe Local PC File Explorer (read-only browse & download) ----
    public object ListDirectory(string? path)
    {
        if (!_config.AllowRemoteFiles)
            return new { ok = false, error = "Remote PC file browsing is disabled on laptop." };

        if (string.IsNullOrWhiteSpace(path) || path.Equals("drives", StringComparison.OrdinalIgnoreCase))
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .Select(d => new
                {
                    name = d.Name,
                    path = d.RootDirectory.FullName,
                    isDir = true,
                    size = d.TotalSize,
                    free = d.AvailableFreeSpace
                })
                .ToList();
            return new { ok = true, path = "drives", parent = "", entries = drives };
        }

        string full;
        try
        {
            if (path.Contains('\0')) return new { ok = false, error = "Invalid path" };
            full = Path.GetFullPath(path);
            if (!Directory.Exists(full)) return new { ok = false, error = "Folder not found" };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message };
        }

        var parentDir = Directory.GetParent(full)?.FullName ?? "drives";
        var entries = new List<object>(64);
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(full).Take(150))
            {
                try
                {
                    var di = new DirectoryInfo(dir);
                    if ((di.Attributes & FileAttributes.Hidden) != 0 && (di.Attributes & FileAttributes.System) != 0) continue;
                    entries.Add(new { name = di.Name, path = di.FullName, isDir = true, size = 0L });
                }
                catch { }
            }
            foreach (var file in Directory.EnumerateFiles(full).Take(150))
            {
                try
                {
                    var fi = new FileInfo(file);
                    entries.Add(new { name = fi.Name, path = fi.FullName, isDir = false, size = fi.Length });
                }
                catch { }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return new { ok = false, error = "Access denied to this folder." };
        }
        return new { ok = true, path = full, parent = parentDir, entries };
    }

    public string? ValidateReadableFile(string? path)
    {
        if (!_config.AllowRemoteFiles || string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return null;
        try
        {
            var full = Path.GetFullPath(path);
            return File.Exists(full) ? full : null;
        }
        catch { return null; }
    }

    // ---- Safe PC Task Manager ----
    public object ListTasks()
    {
        if (!_config.AllowRemoteTasks)
            return new { ok = false, error = "Remote Task Manager is disabled on laptop." };

        var list = new List<object>(80);
        var procs = Process.GetProcesses();
        try
        {
            foreach (var p in procs
                .OrderByDescending(x => { try { return x.WorkingSet64; } catch { return 0L; } })
                .Take(80))
            {
                try
                {
                    list.Add(new
                    {
                        pid = p.Id,
                        name = p.ProcessName,
                        title = string.IsNullOrWhiteSpace(p.MainWindowTitle) ? "" : p.MainWindowTitle,
                        memoryMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1),
                        @protected = ProtectedProcesses.Contains(p.ProcessName)
                    });
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
        return new { ok = true, tasks = list };
    }

    public (bool Ok, string Message) KillTask(int pid)
    {
        if (!_config.AllowRemoteTasks)
            return (false, "Remote Task Manager is disabled on laptop.");
        if (pid <= 4 || pid == Environment.ProcessId)
            return (false, "Refused to terminate protected/system process.");
        try
        {
            using var p = Process.GetProcessById(pid);
            if (ProtectedProcesses.Contains(p.ProcessName))
                return (false, $"Refused to terminate protected process: {p.ProcessName}");
            var name = p.ProcessName;
            p.Kill(entireProcessTree: true);
            Log($"Remote Task Manager closed {name} (PID {pid})");
            return (true, $"Closed {name}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    // ---- On-demand Low-Memory PC Screen Preview (JPEG) ----
    public async Task<byte[]?> CaptureScreenJpegAsync(int maxWidth = 960, long quality = 55)
    {
        if (!_config.AllowRemoteScreen) return null;
        if (!await _screenLock.WaitAsync(150)) return null; // drop overlapping polls under stress
        try
        {
            var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            int targetW = Math.Min(bounds.Width, Math.Clamp(maxWidth, 320, 1280));
            int targetH = Math.Max(180, (int)Math.Round(bounds.Height * (targetW / (double)bounds.Width)));

            using var fullBmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(fullBmp))
            {
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            }

            using var scaled = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
            using (var g2 = Graphics.FromImage(scaled))
            {
                g2.InterpolationMode = InterpolationMode.Bilinear;
                g2.DrawImage(fullBmp, 0, 0, targetW, targetH);
            }

            using var ms = new MemoryStream(64 * 1024);
            lock (_codecLock)
            {
                if (_jpegCodec != null)
                {
                    using var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Math.Clamp(quality, 25L, 85L));
                    scaled.Save(ms, _jpegCodec, ep);
                }
                else
                {
                    scaled.Save(ms, ImageFormat.Jpeg);
                }
            }
            Interlocked.Increment(ref _screenCaptures);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            _screenLock.Release();
        }
    }

    // ---- Guarded PC Power Controls ----
    public (bool Ok, string Message) ExecutePowerAction(string action)
    {
        if (!_config.AllowRemotePower)
            return (false, "Remote power controls are disabled on laptop (enable in Remote Control settings).");
        try
        {
            switch (action.ToLowerInvariant())
            {
                case "lock":
                    LockWorkStation();
                    Log("Remote power action: Lock PC");
                    return (true, "PC locked");
                case "sleep":
                    Log("Remote power action: Sleep PC");
                    SetSuspendState(false, false, false);
                    return (true, "PC sleeping");
                case "restart":
                    Log("Remote power action: Restart PC (5s delay)");
                    Process.Start(new ProcessStartInfo("shutdown", "/r /t 5") { CreateNoWindow = true, UseShellExecute = false });
                    return (true, "Restarting in 5s (tap Cancel to abort)");
                case "shutdown":
                    Log("Remote power action: Shutdown PC (5s delay)");
                    Process.Start(new ProcessStartInfo("shutdown", "/s /t 5") { CreateNoWindow = true, UseShellExecute = false });
                    return (true, "Shutting down in 5s (tap Cancel to abort)");
                case "cancel":
                    Process.Start(new ProcessStartInfo("shutdown", "/a") { CreateNoWindow = true, UseShellExecute = false });
                    Log("Remote power action: Cancelled shutdown/restart");
                    return (true, "Shutdown/restart cancelled");
                default:
                    return (false, "Unknown power action");
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    // ---- Win32 SendInput (reusable thread-local buffers for zero heap churn at 120Hz mouse rates) ----
    [ThreadStatic] private static INPUT[]? _oneInput;
    [ThreadStatic] private static INPUT[]? _twoInputs;

    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    private static void SendMouseMove(int dx, int dy)
    {
        var buf = _oneInput ??= new INPUT[1];
        buf[0] = new INPUT { type = INPUT_MOUSE };
        buf[0].u.mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = MOUSEEVENTF_MOVE };
        SendInput(1, buf, InputSize);
    }

    private static void SendMouseAbsolute(double nx, double ny)
    {
        var buf = _oneInput ??= new INPUT[1];
        buf[0] = new INPUT { type = INPUT_MOUSE };
        buf[0].u.mi = new MOUSEINPUT
        {
            dx = (int)Math.Round(nx * 65535.0),
            dy = (int)Math.Round(ny * 65535.0),
            dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
        };
        SendInput(1, buf, InputSize);
    }

    private static void SendMouseClick(char button)
    {
        SendMouseButton(button, true);
        SendMouseButton(button, false);
    }

    private static void SendMouseButton(char button, bool down)
    {
        uint flag = (button, down) switch
        {
            ('L', true) => MOUSEEVENTF_LEFTDOWN,
            ('L', false) => MOUSEEVENTF_LEFTUP,
            ('R', true) => MOUSEEVENTF_RIGHTDOWN,
            ('R', false) => MOUSEEVENTF_RIGHTUP,
            ('M', true) => MOUSEEVENTF_MIDDLEDOWN,
            ('M', false) => MOUSEEVENTF_MIDDLEUP,
            _ => 0
        };
        if (flag == 0) return;
        var buf = _oneInput ??= new INPUT[1];
        buf[0] = new INPUT { type = INPUT_MOUSE };
        buf[0].u.mi = new MOUSEINPUT { dwFlags = flag };
        SendInput(1, buf, InputSize);
    }

    private static void SendMouseWheel(int wx, int wy)
    {
        if (wx != 0 && wy != 0)
        {
            var buf = _twoInputs ??= new INPUT[2];
            buf[0] = new INPUT { type = INPUT_MOUSE };
            buf[0].u.mi = new MOUSEINPUT { mouseData = unchecked((uint)wy), dwFlags = MOUSEEVENTF_WHEEL };
            buf[1] = new INPUT { type = INPUT_MOUSE };
            buf[1].u.mi = new MOUSEINPUT { mouseData = unchecked((uint)wx), dwFlags = MOUSEEVENTF_HWHEEL };
            SendInput(2, buf, InputSize);
        }
        else if (wy != 0)
        {
            var buf = _oneInput ??= new INPUT[1];
            buf[0] = new INPUT { type = INPUT_MOUSE };
            buf[0].u.mi = new MOUSEINPUT { mouseData = unchecked((uint)wy), dwFlags = MOUSEEVENTF_WHEEL };
            SendInput(1, buf, InputSize);
        }
        else if (wx != 0)
        {
            var buf = _oneInput ??= new INPUT[1];
            buf[0] = new INPUT { type = INPUT_MOUSE };
            buf[0].u.mi = new MOUSEINPUT { mouseData = unchecked((uint)wx), dwFlags = MOUSEEVENTF_HWHEEL };
            SendInput(1, buf, InputSize);
        }
    }

    private static void SendVirtualKey(ushort vk)
    {
        var inputs = _twoInputs ??= new INPUT[2];
        inputs[0] = new INPUT { type = INPUT_KEYBOARD };
        inputs[0].u.ki = new KEYBDINPUT { wVk = vk };
        inputs[1] = new INPUT { type = INPUT_KEYBOARD };
        inputs[1].u.ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_KEYUP };
        SendInput(2, inputs, InputSize);
    }

    private static void SendKeyChord(ushort[] vks)
    {
        var inputs = new INPUT[vks.Length * 2];
        for (int i = 0; i < vks.Length; i++)
        {
            inputs[i] = new INPUT { type = INPUT_KEYBOARD };
            inputs[i].u.ki = new KEYBDINPUT { wVk = vks[i] };
        }
        for (int i = 0; i < vks.Length; i++)
        {
            int idx = vks.Length + i;
            inputs[idx] = new INPUT { type = INPUT_KEYBOARD };
            inputs[idx].u.ki = new KEYBDINPUT { wVk = vks[vks.Length - 1 - i], dwFlags = KEYEVENTF_KEYUP };
        }
        SendInput((uint)inputs.Length, inputs, InputSize);
    }

    private static void SendUnicodeText(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                var d = new INPUT { type = INPUT_KEYBOARD };
                d.u.ki = new KEYBDINPUT { wVk = 0x0D };
                var u = new INPUT { type = INPUT_KEYBOARD };
                u.u.ki = new KEYBDINPUT { wVk = 0x0D, dwFlags = KEYEVENTF_KEYUP };
                inputs.Add(d);
                inputs.Add(u);
                continue;
            }
            var down = new INPUT { type = INPUT_KEYBOARD };
            down.u.ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE };
            var up = new INPUT { type = INPUT_KEYBOARD };
            up.u.ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP };
            inputs.Add(down);
            inputs.Add(up);
        }
        if (inputs.Count > 0) SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private void Log(string msg) => LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] [Remote] {msg}");

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
        _cts?.Dispose();
        _screenLock.Dispose();
    }

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
}
