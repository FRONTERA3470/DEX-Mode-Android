using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LocalLink.Desktop;

public enum AdbConnectionMode
{
    Auto,
    UsbOnly,
    WifiHotspot
}

public sealed class UsbDesktopManager
{
    public string? ScrcpyPath { get; }
    public string? AdbPath { get; }
    public string? CompanionApkPath { get; }
    public string? ZeroTierApkPath { get; }

    private Process? _desktopProcess;
    private Process? _audioProcess;
    private Process? _cameraProcess;
    private Process? _mirrorCamProcess;
    public Process? ActiveCameraProcess => _cameraProcess is { HasExited: false } ? _cameraProcess : null;
    public string ActiveCameraFacing { get; private set; } = "back";
    public string ActiveCameraSize { get; private set; } = "1280x720";
    public bool ActiveCameraWithMic { get; private set; } = true;
    public bool ActiveCameraTorch { get; private set; } = false;
    public int ActiveCameraRotation { get; private set; } = 0;
    public bool ActiveCameraMirror { get; private set; } = false;
    public string? LastRecordingPath { get; private set; }
    public bool IsDirectCameraRecording { get; private set; }
    public bool IsMirrorCameraRunning => _mirrorCamProcess is { HasExited: false };

    public AdbConnectionMode Mode { get; set; } = AdbConnectionMode.Auto;
    public string? PreferredSerial { get; set; }
    public string? ActiveSerial { get; private set; }
    public bool ActiveIsWireless => ActiveSerial != null && ActiveSerial.Contains(':');
    public int? ActiveDisplayId { get; private set; }
    public bool IsDesktopRunning => _desktopProcess is { HasExited: false };
    public IntPtr DesktopWindowHandle
    {
        get
        {
            var p = _desktopProcess;
            if (p == null) return IntPtr.Zero;
            try
            {
                if (p.HasExited) return IntPtr.Zero;
                var h = p.MainWindowHandle;
                if (h == IntPtr.Zero)
                {
                    p.Refresh();
                    h = p.MainWindowHandle;
                }
                return h;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }
    }
    public bool IsAudioStreaming => _audioProcess is { HasExited: false };
    public bool IsDirectCameraRunning => _cameraProcess is { HasExited: false };

    public event Action<string>? LogMessage;
    public event Action<int?>? DesktopDisplayChanged;
    public event Action<bool, string>? AudioStreamChanged;
    public event Action<bool, string>? DirectCameraChanged;

    private static readonly Dictionary<string, string> KnownLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["com.android.settings"] = "Settings",
        ["com.android.chrome"] = "Chrome",
        ["com.android.vending"] = "Play Store",
        ["com.android.contacts"] = "Contacts",
        ["com.android.calculator2"] = "Calculator",
        ["com.oneplus.calculator"] = "Calculator",
        ["com.android.deskclock"] = "Clock",
        ["com.oneplus.deskclock"] = "Clock",
        ["com.google.android.apps.messaging"] = "Messages",
        ["com.google.android.apps.maps"] = "Maps",
        ["com.google.android.calendar"] = "Calendar",
        ["com.google.android.youtube"] = "YouTube",
        ["com.google.android.googlequicksearchbox"] = "Google",
        ["com.google.android.apps.bard"] = "Gemini",
        ["com.google.android.keep"] = "Keep Notes",
        ["com.google.android.apps.docs"] = "Drive",
        ["com.oplus.camera"] = "Camera",
        ["com.oneplus.gallery"] = "Gallery",
        ["com.oneplus.note"] = "Notes",
        ["com.oneplus.filemanager"] = "My Files",
        ["com.brave.browser"] = "Brave",
        ["com.opera.browser"] = "Opera",
        ["com.whatsapp"] = "WhatsApp",
        ["org.telegram.messenger"] = "Telegram",
        ["com.instagram.android"] = "Instagram",
        ["com.snapchat.android"] = "Snapchat",
        ["org.videolan.vlc"] = "VLC",
        ["com.deepseek.chat"] = "DeepSeek",
        ["in.amazon.mShop.android.shopping"] = "Amazon",
        ["in.startv.hotstar"] = "Hotstar",
        ["com.locallink.app"] = "LocalLink",
        ["com.oplus.consumerIRApp"] = "IR Remote",
        ["com.jio.myjio"] = "MyJio",
        ["com.whereismytrain.android"] = "Where Is My Train",
        ["cris.org.in.prs.ima"] = "IRCTC Rail Connect"
    };

    public UsbDesktopManager()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        var rootCandidates = new[]
        {
            baseDir,
            Path.GetFullPath(Path.Combine(baseDir, "..")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."))
        };

        foreach (var r in rootCandidates)
        {
            var s = Path.Combine(r, "tools", "scrcpy", "scrcpy.exe");
            if (ScrcpyPath == null && File.Exists(s)) ScrcpyPath = s;
            var a = Path.Combine(r, "tools", "scrcpy", "adb.exe");
            if (AdbPath == null && File.Exists(a)) AdbPath = a;
            var apk = Path.Combine(r, "android", "build", "LocalLink.apk");
            if (CompanionApkPath == null && File.Exists(apk)) CompanionApkPath = apk;
            var ztApk = Path.Combine(r, "tools", "zerotier", "ZeroTierOne.apk");
            if (ZeroTierApkPath == null && File.Exists(ztApk)) ZeroTierApkPath = ztApk;
        }

        if (AdbPath == null)
        {
            var sdkAdb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Android", "Sdk", "platform-tools", "adb.exe");
            if (File.Exists(sdkAdb)) AdbPath = sdkAdb;
        }
    }

    private string SerialArg(string? overrideSerial = null)
    {
        var s = overrideSerial ?? ActiveSerial;
        return !string.IsNullOrWhiteSpace(s) ? $"-s {s}" : (Mode == AdbConnectionMode.WifiHotspot ? "-e" : "-d");
    }

    public async Task<List<AdbDeviceItem>> ListAllAdbDevicesAsync()
    {
        var list = new List<AdbDeviceItem>();
        if (AdbPath == null) return list;
        var outTxt = await RunCaptureAsync(AdbPath, "devices -l");
        foreach (var line in outTxt.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("List of devices") || trimmed.StartsWith("*")) continue;
            var parts = Regex.Split(trimmed, @"\s+");
            if (parts.Length >= 2 && parts[1] == "device")
            {
                var serial = parts[0];
                var mMatch = Regex.Match(trimmed, @"model:(\S+)");
                var model = mMatch.Success ? mMatch.Groups[1].Value : serial;
                list.Add(new AdbDeviceItem { Serial = serial, Model = model, IsWireless = serial.Contains(':') });
            }
        }
        return list;
    }

    public async Task<(bool Connected, string Serial, string Model, string AndroidVersion, bool IsWireless)> GetConnectedDeviceAsync()
    {
        if (AdbPath == null) return (false, "", "adb not found", "", false);
        var outTxt = await RunCaptureAsync(AdbPath, "devices -l");

        var usb = new List<string>();
        var wifi = new List<string>();
        foreach (var line in outTxt.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("List of devices") || trimmed.StartsWith("*")) continue;
            var parts = Regex.Split(trimmed, @"\s+");
            if (parts.Length >= 2 && parts[1] == "device")
            {
                if (parts[0].Contains(':')) wifi.Add(parts[0]);
                else usb.Add(parts[0]);
            }
        }

        string? chosen = null;
        if (!string.IsNullOrWhiteSpace(PreferredSerial) && (usb.Contains(PreferredSerial) || wifi.Contains(PreferredSerial)))
            chosen = PreferredSerial;
        else
            chosen = Mode switch
            {
                AdbConnectionMode.UsbOnly => usb.FirstOrDefault(),
                AdbConnectionMode.WifiHotspot => wifi.FirstOrDefault(),
                _ => usb.FirstOrDefault() ?? wifi.FirstOrDefault()
            };

        if (chosen == null)
        {
            ActiveSerial = null;
            return (false, "", "", "", false);
        }

        ActiveSerial = chosen;
        bool isWifi = chosen.Contains(':');
        var model = (await RunCaptureAsync(AdbPath, $"-s {chosen} shell getprop ro.product.model")).Trim();
        var ver = (await RunCaptureAsync(AdbPath, $"-s {chosen} shell getprop ro.build.version.release")).Trim();
        return (true, chosen, string.IsNullOrEmpty(model) ? chosen : model, ver, isWifi);
    }

    // Back-compat wrapper
    public async Task<(bool Connected, string Serial, string Model, string AndroidVersion)> GetUsbDeviceAsync()
    {
        var r = await GetConnectedDeviceAsync();
        return (r.Connected, r.Serial, r.Model, r.AndroidVersion);
    }

    public async Task<string> EnableWirelessAdbFromUsbAsync()
    {
        if (AdbPath == null) return "adb not found";
        var usbTarget = (!string.IsNullOrWhiteSpace(PreferredSerial) && !PreferredSerial.Contains(':'))
            ? $"-s {PreferredSerial}"
            : "-d";
        var tcpRes = (await RunCaptureAsync(AdbPath, $"{usbTarget} tcpip 5555")).Trim();
        if (tcpRes.Contains("error", StringComparison.OrdinalIgnoreCase) || tcpRes.Contains("no devices", StringComparison.OrdinalIgnoreCase))
            return $"Plug in USB first to enable wireless ADB: {tcpRes}";

        await Task.Delay(1200);
        // Check Wi-Fi (wlan0) and phone hotspot (ap0 / swlan0) IPv4 addresses
        var ipOut = await RunCaptureAsync(AdbPath, $"{usbTarget} shell \"ip -4 addr show wlan0 2>/dev/null; ip -4 addr show ap0 2>/dev/null; ip -4 addr show swlan0 2>/dev/null\"");
        var matches = Regex.Matches(ipOut, @"inet\s+(\d+\.\d+\.\d+\.\d+)");
        if (matches.Count == 0)
            return "Enabled port 5555, but no Wi-Fi/hotspot IP found on phone. Connect to Wi-Fi or turn on hotspot and connect manually.";

        var phoneIp = matches[0].Groups[1].Value;
        var connRes = (await RunCaptureAsync(AdbPath, $"connect {phoneIp}:5555")).Trim();
        Log($"Wireless ADB setup: {phoneIp}:5555 → {connRes}");
        return $"Wireless ready: {connRes} (you can unplug USB now!)";
    }

    public async Task<string> ConnectWirelessHostAsync(string ipOrHostPort)
    {
        if (AdbPath == null) return "adb not found";
        var target = ipOrHostPort.Trim();
        if (string.IsNullOrEmpty(target)) return "Enter phone IP (e.g. 192.168.x.x or 10.x.x.x:5555)";
        if (!target.Contains(':')) target += ":5555";
        var res = (await RunCaptureAsync(AdbPath, $"connect {target}")).Trim();
        Log($"Wireless ADB connect {target} → {res}");
        return res;
    }

    public async Task<string> PairWirelessDebuggingAsync(string pairIpPort, string code)
    {
        if (AdbPath == null) return "adb not found";
        if (string.IsNullOrWhiteSpace(pairIpPort) || string.IsNullOrWhiteSpace(code))
            return "Enter pairing IP:port and 6-digit code from Wireless Debugging.";
        var res = (await RunCaptureAsync(AdbPath, $"pair {pairIpPort.Trim()} {code.Trim()}")).Trim();
        Log($"Wireless Debugging pair {pairIpPort} → {res}");
        return res;
    }

    public async Task<int> GetPhoneBatteryPercentAsync()
    {
        if (AdbPath == null) return -1;
        var txt = await RunCaptureAsync(AdbPath, $"{SerialArg()} shell \"dumpsys battery | grep level\"");
        var m = Regex.Match(txt, @"level:\s*(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var lvl) ? lvl : -1;
    }

    public async Task<List<PhoneAppInfo>> ListLaunchableAppsAsync()
    {
        var apps = new List<PhoneAppInfo>();
        if (AdbPath == null) return apps;
        var outTxt = await RunCaptureAsync(AdbPath, $"{SerialArg()} shell \"cmd package query-activities -a android.intent.action.MAIN -c android.intent.category.LAUNCHER --brief\"");
        var seen = new HashSet<string>();
        foreach (var raw in outTxt.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.Contains('/') || line.StartsWith("priority=") || line.StartsWith("Activity") || line.Contains(' ')) continue;
            var pkg = line.Split('/')[0].Trim();
            if (string.IsNullOrEmpty(pkg) || pkg == "com.locallink.app" || !seen.Add(pkg)) continue;
            if (pkg.StartsWith("com.android.") && !KnownLabels.ContainsKey(pkg))
                continue;
            var label = MakeFriendlyLabel(pkg);
            apps.Add(new PhoneAppInfo { PackageName = pkg, Component = line, Label = label });
        }
        return apps.OrderBy(a => a.Label).ToList();
    }

    public void LaunchDesktopDisplay(string resolution = "1920x1080", int dpi = 240, string? startPackage = null, bool forwardAudio = true, bool stayAwake = true, bool useLocalLinkHome = true, bool showPcTaskbar = true, int maxClientHeightPx = 0, int windowXPx = -1, int windowYPx = -1, int maxClientWidthPx = 0, bool lowBandwidth = false)
    {
        if (ScrcpyPath == null || !File.Exists(ScrcpyPath))
        {
            Log($"scrcpy.exe not found! Looked under {AppDomain.CurrentDomain.BaseDirectory}tools\\scrcpy\\");
            return;
        }

        // If a virtual desktop is already active and user clicks a specific app, launch it inside the SAME display!
        if (IsDesktopRunning && ActiveDisplayId.HasValue && !string.IsNullOrWhiteSpace(startPackage))
        {
            _ = LaunchAppOnDisplayAsync(ActiveDisplayId.Value, startPackage);
            return;
        }

        StopDesktopDisplay(notify: false);

        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(ActiveSerial))
        {
            args.Add("-s");
            args.Add(ActiveSerial);
        }
        else
        {
            args.Add(Mode == AdbConnectionMode.WifiHotspot ? "-e" : "-d");
        }
        var modeName = ActiveIsWireless ? "Wi-Fi/Hotspot" : "USB";

        args.AddRange(new[]
        {
            $"--new-display={resolution}/{dpi}",
            // Use UHID keyboard so clicking search boxes never pops up the phone's soft keyboard.
            "--keyboard=uhid",
            // Keep SDK mouse so the Windows cursor NEVER gets trapped inside the window (minimize/close always reachable!),
            // and remap secondary clicks to forward directly to Android instead of triggering BACK.
            // (Shift + Right-click triggers BACK if needed.)
            "--mouse=sdk",
            "--mouse-bind=++++:bhsn",
            // NOTE: Intentionally DO NOT pass --no-vd-destroy-content!
            // With --no-vd-destroy-content, closing Desktop Mode moves DesktopHomeActivity onto the phone's Display #0!
            $"--window-title={(string.IsNullOrWhiteSpace(startPackage) ? $"LocalLink Desktop ({modeName})" : $"LocalLink — {MakeFriendlyLabel(startPackage)}")}",
            $"--video-bit-rate={(lowBandwidth ? "3M" : (ActiveIsWireless ? "8M" : "16M"))}",
            $"--max-fps={(lowBandwidth ? "30" : "60")}"
        });
        // Fit cleanly on ANY laptop resolution, aspect ratio, and DPI scaling:
        // leaves top space for title bar (min/max/close) and bottom space for always-on taskbar
        if (showPcTaskbar && maxClientHeightPx >= 360)
        {
            if (windowXPx >= 0) args.Add($"--window-x={windowXPx}");
            args.Add($"--window-y={(windowYPx >= 0 ? windowYPx : 38)}");
            if (maxClientWidthPx >= 480) args.Add($"--window-width={maxClientWidthPx}");
            args.Add($"--window-height={maxClientHeightPx}");
        }
        // Disable OEM stock secondary-display launcher & blue 9-dot button when using LocalLink Desktop Home
        if (useLocalLinkHome && string.IsNullOrWhiteSpace(startPackage))
            args.Add("--no-vd-system-decorations");

        if (!string.IsNullOrWhiteSpace(startPackage))
        {
            args.Add($"--start-app={startPackage}");
        }
        // When useLocalLinkHome is true, we launch ONLY DesktopHomeActivity onto display #N
        // once scrcpy prints "New display: ... (id=N)" — avoids flashing MainActivity!

        if (!forwardAudio) args.Add("--no-audio");
        if (stayAwake && !ActiveIsWireless) args.Add("--stay-awake");

        var argString = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        var psi = new ProcessStartInfo
        {
            FileName = ScrcpyPath,
            Arguments = argString,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ScrcpyPath)!
        };

        Log($"Exec: scrcpy {argString}");
        var lastErr = new List<string>();
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            var m = Regex.Match(e.Data, @"New display:\s+\S+\s+\(id=(\d+)\)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out var did))
            {
                ActiveDisplayId = did;
                Log($"Virtual desktop ready on display #{did} ({modeName})");
                if (string.IsNullOrWhiteSpace(startPackage) && useLocalLinkHome)
                {
                    var extras = showPcTaskbar ? "--ez hide_inner_bar true" : null;
                    _ = LaunchAppOnDisplayAsync(did, "com.locallink.app/.DesktopHomeActivity", extras);
                }
                DesktopDisplayChanged?.Invoke(did);
            }
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (lastErr) { lastErr.Add(e.Data); if (lastErr.Count > 12) lastErr.RemoveAt(0); }
            if (e.Data.Contains("ERROR") || e.Data.Contains("WARN"))
                Log($"scrcpy: {e.Data}");
        };
        p.Exited += (_, _) =>
        {
            int code = -1;
            try { code = p.ExitCode; } catch { }
            // Only clear active state & hide taskbar if THIS process is still the active desktop session
            if (_desktopProcess == p || _desktopProcess == null)
            {
                _desktopProcess = null;
                ActiveDisplayId = null;
                DesktopDisplayChanged?.Invoke(null);
            }
            if (code != 0)
            {
                string detail;
                lock (lastErr) detail = string.Join(" | ", lastErr.TakeLast(4));
                Log($"Desktop Mode exited with code {code}: {detail}");
            }
            else
            {
                Log("Desktop Mode closed.");
            }
        };

        try
        {
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _desktopProcess = p;
            Log($"Launched {modeName} virtual display ({resolution}/{dpi})");
        }
        catch (Exception ex)
        {
            _desktopProcess = null;
            ActiveDisplayId = null;
            DesktopDisplayChanged?.Invoke(null);
            Log($"Failed to start scrcpy: {ex.Message}");
        }
    }

    public void StopDesktopDisplay(bool notify = true)
    {
        if (_desktopProcess is { HasExited: false })
        {
            try { _desktopProcess.Kill(true); } catch { }
        }
        _desktopProcess = null;
        ActiveDisplayId = null;
        if (notify) DesktopDisplayChanged?.Invoke(null);
    }

    public async Task<bool> LaunchAppOnDisplayAsync(int displayId, string packageOrComponent, string? extraArgs = null)
    {
        if (AdbPath == null) return false;
        string sArg = SerialArg();
        string comp = packageOrComponent.Trim();
        string pkg = comp.Contains('/') ? comp.Split('/')[0] : comp;
        string extra = string.IsNullOrWhiteSpace(extraArgs) ? "" : " " + extraArgs.Trim();

        if (!comp.Contains('/'))
        {
            var res = (await RunCaptureAsync(AdbPath, $"{sArg} shell cmd package resolve-activity --brief {pkg}")).Split('\n')
                .Select(l => l.Trim())
                .LastOrDefault(l => l.Contains('/') && !l.Contains(' '));
            if (!string.IsNullOrEmpty(res)) comp = res;
        }

        // Primary launch: explicit user 0 + target display + NEW_TASK + optional intent extras
        string cmd = comp.Contains('/')
            ? $"{sArg} shell am start --user 0 --display {displayId} -f 0x10000000 -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n {comp}{extra}"
            : $"{sArg} shell am start --user 0 --display {displayId} -f 0x10000000 -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -p {pkg}{extra}";

        var outTxt = (await RunCaptureAsync(AdbPath, cmd)).Trim();
        if (outTxt.Contains("Error", StringComparison.OrdinalIgnoreCase) || outTxt.Contains("Exception", StringComparison.OrdinalIgnoreCase))
        {
            // Fallback launch without MAIN/LAUNCHER restriction (some apps like custom activities require plain -n)
            var fallback = $"{sArg} shell am start --user 0 --display {displayId} -f 0x10000000 -n {comp}{extra}";
            var fbOut = (await RunCaptureAsync(AdbPath, fallback)).Trim();
            if (fbOut.Contains("Error", StringComparison.OrdinalIgnoreCase) || fbOut.Contains("Exception", StringComparison.OrdinalIgnoreCase))
            {
                Log($"Failed to launch {comp} on display #{displayId}: {fbOut}");
                return false;
            }
        }
        Log($"Launched {MakeFriendlyLabel(pkg)} on display #{displayId}");
        return true;
    }

    public async Task SendDisplayKeyAsync(int displayId, int keyCode)
    {
        if (AdbPath == null) return;
        await RunCaptureAsync(AdbPath, $"{SerialArg()} shell input -d {displayId} keyevent {keyCode}");
    }

    public async Task<List<PhoneAppInfo>> ListRunningAppsOnDisplayAsync(int displayId)
    {
        var result = new List<PhoneAppInfo>();
        if (AdbPath == null || displayId < 0) return result;
        var outTxt = await RunCaptureAsync(AdbPath, $"{SerialArg()} shell \"dumpsys activity activities\"");
        bool inTarget = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetHeader = $"Display #{displayId} ";
        foreach (var raw in outTxt.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Display #"))
            {
                inTarget = trimmed.StartsWith(targetHeader, StringComparison.Ordinal);
                continue;
            }
            if (!inTarget) continue;

            // Match: * Task{... I=com.pkg/.Act ...} or A=10123:com.pkg ...
            if (!trimmed.StartsWith("* Task{")) continue;
            string? pkg = null;
            string? comp = null;
            var iMatch = Regex.Match(trimmed, @"\bI=([a-zA-Z0-9._]+)/([a-zA-Z0-9._$]+)");
            if (iMatch.Success)
            {
                pkg = iMatch.Groups[1].Value;
                comp = $"{pkg}/{iMatch.Groups[2].Value}";
            }
            else
            {
                var aMatch = Regex.Match(trimmed, @"\bA=(?:\d+:)?([a-zA-Z0-9._]+)");
                if (aMatch.Success) pkg = aMatch.Groups[1].Value;
            }
            if (string.IsNullOrEmpty(pkg)) continue;
            if (pkg.Equals("com.locallink.app", StringComparison.OrdinalIgnoreCase)
                || pkg.Equals("com.android.launcher", StringComparison.OrdinalIgnoreCase)
                || pkg.Equals("com.oplus.launcher", StringComparison.OrdinalIgnoreCase)
                || pkg.Equals("com.android.systemui", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!seen.Add(pkg)) continue;

            result.Add(new PhoneAppInfo
            {
                PackageName = pkg,
                Component = comp ?? pkg,
                Label = MakeFriendlyLabel(pkg)
            });
        }
        return result;
    }

    public async Task StopAppAsync(string packageName)
    {
        if (AdbPath == null || string.IsNullOrWhiteSpace(packageName)) return;
        await RunCaptureAsync(AdbPath, $"{SerialArg()} shell am force-stop {packageName.Trim()}");
        Log($"Closed {MakeFriendlyLabel(packageName)} on phone");
    }

    public async Task<string?> CaptureDisplayScreenshotAsync(int displayId, string folder)
    {
        if (AdbPath == null) return null;
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"DesktopMode_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = AdbPath,
                Arguments = $"{SerialArg()} exec-out screencap -d {displayId} -p",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return null;
            await using (var fs = File.Create(path))
                await p.StandardOutput.BaseStream.CopyToAsync(fs);
            await p.WaitForExitAsync();
            Log($"Saved virtual display screenshot → {Path.GetFileName(path)}");
            return path;
        }
        catch (Exception ex)
        {
            Log($"Screenshot failed: {ex.Message}");
            return null;
        }
    }

    public static string BuildScrcpyOrientation(int rotationDeg, bool mirror)
    {
        int rot = ((rotationDeg % 360) + 360) % 360;
        rot = rot switch { 90 => 90, 180 => 180, 270 => 270, _ => 0 };
        return mirror ? $"flip{rot}" : rot.ToString();
    }

    // Reliable direct camera streaming & recording via scrcpy v5.2 (works over USB AND Wi-Fi/hotspot/VPN!)
    public void StartDirectCamera(string facing = "back", string size = "1280x720", bool recordToPc = false, string? recordFolder = null, bool withMic = true, bool torch = false, int rotationDeg = 0, bool mirror = false)
    {
        if (ScrcpyPath == null || !File.Exists(ScrcpyPath))
        {
            Log("scrcpy.exe not found — cannot start direct camera.");
            return;
        }
        StopDirectCamera();

        var norm = facing.Equals("front", StringComparison.OrdinalIgnoreCase) ? "front" : "back";
        var camSize = string.IsNullOrWhiteSpace(size) ? "1280x720" : size.Trim();
        int cleanRot = ((rotationDeg % 360) + 360) % 360;
        cleanRot = cleanRot switch { 90 => 90, 180 => 180, 270 => 270, _ => 0 };
        ActiveCameraFacing = norm;
        ActiveCameraSize = camSize;
        ActiveCameraWithMic = withMic;
        ActiveCameraTorch = torch;
        ActiveCameraRotation = cleanRot;
        ActiveCameraMirror = mirror;
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(ActiveSerial))
        {
            args.Add("-s");
            args.Add(ActiveSerial);
        }
        else
        {
            args.Add(Mode == AdbConnectionMode.WifiHotspot ? "-e" : "-d");
        }

        args.Add("--video-source=camera");
        args.Add($"--camera-facing={norm}");
        args.Add($"--camera-size={camSize}");
        // scrcpy's --record-orientation rejects "flip*"; always split display-orientation (supports flip+rotate)
        // from record-orientation (rotation only) so Mirror Flip NEVER crashes when recording MP4!
        var dispOrient = BuildScrcpyOrientation(cleanRot, mirror);
        if (dispOrient != "0") args.Add($"--display-orientation={dispOrient}");
        if (recordToPc && cleanRot != 0) args.Add($"--record-orientation={cleanRot}");
        if (withMic && recordToPc)
        {
            // Record phone mic cleanly to MP4 WITHOUT playing it out of laptop speakers (eliminates acoustic echo/feedback!)
            args.Add("--audio-source=mic-camcorder");
            args.Add("--no-audio-playback");
        }
        else
        {
            args.Add("--no-audio");
        }
        if (torch && norm == "back") args.Add("--camera-torch");

        if (recordToPc)
        {
            var folder = string.IsNullOrWhiteSpace(recordFolder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "LocalLink")
                : recordFolder;
            Directory.CreateDirectory(folder);
            var outPath = Path.Combine(folder, $"LocalLink_Cam_{norm}_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
            LastRecordingPath = outPath;
            IsDirectCameraRecording = true;
            args.Add($"--record={outPath}");
            args.Add($"--window-title=LocalLink Camera REC ({(norm == "front" ? "Front" : "Rear")})");
        }
        else
        {
            LastRecordingPath = null;
            IsDirectCameraRecording = false;
            args.Add($"--window-title=LocalLink Camera ({(norm == "front" ? "Front" : "Rear")})");
        }

        var argString = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        var psi = new ProcessStartInfo
        {
            FileName = ScrcpyPath,
            Arguments = argString,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ScrcpyPath)!
        };
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var savedPath = LastRecordingPath;
        var wasRec = IsDirectCameraRecording;
        p.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data) && (e.Data.Contains("ERROR") || e.Data.Contains("Recording")))
                Log($"Camera: {e.Data}");
        };
        p.Exited += (_, _) =>
        {
            if (_cameraProcess == p || _cameraProcess == null)
            {
                _cameraProcess = null;
                IsDirectCameraRecording = false;
                var msg = wasRec && !string.IsNullOrEmpty(savedPath) && File.Exists(savedPath)
                    ? $"Saved recording → {Path.GetFileName(savedPath)} ({FileTransferItem.FormatBytes(new FileInfo(savedPath).Length)})"
                    : "Idle";
                DirectCameraChanged?.Invoke(false, msg);
            }
            Log(wasRec && !string.IsNullOrEmpty(savedPath)
                ? $"Recording finished: {savedPath}"
                : "Direct camera window closed.");
        };
        p.Start();
        p.BeginErrorReadLine();
        _cameraProcess = p;
        var modeLbl = ActiveIsWireless ? "Wi-Fi" : "USB";
        var status = recordToPc
            ? $"● Recording {norm} {camSize} ({modeLbl}{(withMic ? " + mic" : "")}) → {Path.GetFileName(LastRecordingPath)}"
            : $"Direct {norm} camera {camSize} active ({modeLbl})";
        DirectCameraChanged?.Invoke(true, status);
        Log($"Camera started: scrcpy {argString}");
    }

    public void StopDirectCamera()
    {
        if (_cameraProcess is { HasExited: false } proc)
        {
            // Close gracefully first so scrcpy finalizes the MP4 header/moov atom!
            try
            {
                if (IsDirectCameraRecording && proc.MainWindowHandle != IntPtr.Zero)
                {
                    proc.CloseMainWindow();
                    if (!proc.WaitForExit(4000))
                        proc.Kill(true);
                }
                else
                {
                    proc.Kill(true);
                }
            }
            catch
            {
                try { proc.Kill(true); } catch { }
            }
        }
        _cameraProcess = null;
        IsDirectCameraRecording = false;
        DirectCameraChanged?.Invoke(false, "Idle");
    }

    /// <summary>
    /// Mirrors the phone's real screen (Display #0) and launches the stock Camera app on it,
    /// avoiding OxygenOS's nonResizable virtual-display orientation lock bug. Full 4K/60fps/EIS/shutter works!
    /// </summary>
    public async Task StartMirrorPhoneCameraAsync()
    {
        if (ScrcpyPath == null || !File.Exists(ScrcpyPath))
        {
            Log("scrcpy.exe not found — cannot open mirrored phone camera.");
            return;
        }
        StopMirrorPhoneCamera();
        // Open camera on phone Display #0 cleanly (try common OEM camera packages or generic IMAGE_CAPTURE)
        if (AdbPath != null)
        {
            await RunCaptureAsync(AdbPath, $"{SerialArg()} shell am start --display 0 -a android.media.action.STILL_IMAGE_CAMERA");
        }
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(ActiveSerial))
        {
            args.Add("-s");
            args.Add(ActiveSerial);
        }
        else
        {
            args.Add(Mode == AdbConnectionMode.WifiHotspot ? "-e" : "-d");
        }
        args.Add("--window-title=LocalLink Phone Camera (Full Controls)");
        args.Add("--stay-awake");
        args.Add("--no-audio");
        var argString = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ScrcpyPath,
                Arguments = argString,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ScrcpyPath)!
            },
            EnableRaisingEvents = true
        };
        p.Exited += (_, _) => DirectCameraChanged?.Invoke(false, "Idle");
        p.Start();
        p.BeginErrorReadLine();
        _mirrorCamProcess = p;
        DirectCameraChanged?.Invoke(true, "Mirroring full phone Camera app (all modes, zoom & shutter work)");
        Log($"Opened mirrored phone Camera: scrcpy {argString}");
    }

    public void StopMirrorPhoneCamera()
    {
        if (_mirrorCamProcess is { HasExited: false })
        {
            try { _mirrorCamProcess.Kill(true); } catch { }
        }
        _mirrorCamProcess = null;
    }

    /// <summary>Triggers the phone's physical Volume Up (24) or Camera (27) shutter key to snap a photo or start/stop video.</summary>
    public async Task<bool> TriggerCameraShutterAsync(int? displayId = null, bool useCameraKey = false)
    {
        if (AdbPath == null) return false;
        int key = useCameraKey ? 27 : 24; // 24 = KEYCODE_VOLUME_UP (works on OnePlus/Samsung/Pixel!), 27 = KEYCODE_CAMERA
        var target = displayId.HasValue && displayId.Value > 0 ? $"-d {displayId.Value} " : "";
        await RunCaptureAsync(AdbPath, $"{SerialArg()} shell input {target}keyevent {key}");
        Log($"Sent camera shutter key ({(useCameraKey ? "KEYCODE_CAMERA" : "VOLUME_UP")}{(displayId.HasValue ? $" → display #{displayId}" : "")})");
        return true;
    }

    /// <summary>Captures a still photo (PNG/JPG) straight from the active scrcpy Direct Camera window.</summary>
    public string? CaptureDirectCameraWindowSnapshot(string folder)
    {
        var proc = _cameraProcess is { HasExited: false } ? _cameraProcess : _mirrorCamProcess;
        if (proc == null || proc.HasExited || proc.MainWindowHandle == IntPtr.Zero) return null;
        try
        {
            if (!GetClientRect(proc.MainWindowHandle, out var rect)) return null;
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w <= 40 || h <= 40) return null;
            var pt = new POINT { X = 0, Y = 0 };
            ClientToScreen(proc.MainWindowHandle, ref pt);
            Directory.CreateDirectory(folder);
            var outPath = Path.Combine(folder, $"LocalLink_Photo_{DateTime.Now:yyyyMMdd_HHmmss}.jpg");
            using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
                g.CopyFromScreen(pt.X, pt.Y, 0, 0, new System.Drawing.Size(w, h));
            bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Jpeg);
            Log($"Saved camera photo → {Path.GetFileName(outPath)}");
            return outPath;
        }
        catch (Exception ex)
        {
            Log($"Camera window snapshot failed: {ex.Message}");
            return null;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    // Audio Routing via scrcpy v5.2 (now supports USB AND Wi-Fi/hotspot!)
    public void StartAudioRouting(string mode, string codec = "opus", int bufferMs = 50, bool dupOnPhone = false)
    {
        if (ScrcpyPath == null || !File.Exists(ScrcpyPath))
        {
            Log("scrcpy.exe not found — cannot start audio routing.");
            return;
        }
        StopAudioRouting();

        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(ActiveSerial))
        {
            args.Add("-s");
            args.Add(ActiveSerial);
        }
        else
        {
            args.Add(Mode == AdbConnectionMode.WifiHotspot ? "-e" : "-d");
        }
        var linkLabel = ActiveIsWireless ? "Wi-Fi" : "USB";

        args.AddRange(new[]
        {
            "--no-video",
            "--no-window",
            $"--audio-codec={codec}",
            $"--audio-buffer={bufferMs}"
        });

        string desc;
        if (mode == "mic")
        {
            args.Add("--audio-source=mic");
            desc = $"Phone Mic → Laptop via {linkLabel} ({codec}, {bufferMs}ms)";
        }
        else if (dupOnPhone)
        {
            args.Add("--audio-source=playback");
            args.Add("--audio-dup");
            desc = $"Phone + Laptop via {linkLabel} ({codec}, {bufferMs}ms)";
        }
        else
        {
            args.Add("--audio-source=output");
            desc = $"Phone Audio → Laptop via {linkLabel} ({codec}, {bufferMs}ms)";
        }

        var psi = new ProcessStartInfo
        {
            FileName = ScrcpyPath,
            Arguments = string.Join(" ", args),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ScrcpyPath)!
        };
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data) && (e.Data.Contains("ERROR") || e.Data.Contains("WARN")))
                Log($"Audio: {e.Data}");
        };
        p.Exited += (_, _) =>
        {
            AudioStreamChanged?.Invoke(false, "Stopped");
            Log("Audio routing stopped.");
        };
        p.Start();
        p.BeginErrorReadLine();
        _audioProcess = p;
        AudioStreamChanged?.Invoke(true, desc);
        Log($"Started audio routing: {desc}");
    }

    public void StopAudioRouting()
    {
        if (_audioProcess is { HasExited: false })
        {
            try { _audioProcess.Kill(true); } catch { }
        }
        _audioProcess = null;
        AudioStreamChanged?.Invoke(false, "Stopped");
    }

    public async Task<string> QuickPairOverUsbAsync(AppConfig config, string pcIp)
    {
        if (AdbPath == null) return "adb not found";
        var sArg = SerialArg();
        var rev = await RunCaptureAsync(AdbPath, $"{sArg} reverse tcp:{config.ServerPort} tcp:{config.ServerPort}");
        var hostToSend = ActiveIsWireless ? pcIp : "127.0.0.1";
        var ztIp = ZeroTierHelper.GetZeroTierIPv4Addresses().FirstOrDefault() ?? "";
        var ztNet = config.ZeroTierNetworkId ?? "";
        var extras = $"--es host \"{hostToSend}\" --ei port {config.ServerPort} --es token \"{config.PairingToken}\"";
        if (!string.IsNullOrWhiteSpace(ztIp)) extras += $" --es zt_ip \"{ztIp}\"";
        if (!string.IsNullOrWhiteSpace(ztNet)) extras += $" --es zt_net \"{ztNet}\"";
        var cmd = $"{sArg} shell am broadcast -a com.locallink.app.PAIR -n com.locallink.app/.PairReceiver {extras}";
        var bcast = await RunCaptureAsync(AdbPath, cmd);
        Log($"Quick-Pair sent ({hostToSend}:{config.ServerPort}{(ztIp.Length > 0 ? $", ZT {ztIp}" : "")}). {rev.Trim()} {bcast.Trim()}");
        return $"Paired via {(ActiveIsWireless ? "Wi-Fi" : "USB")} ({hostToSend}:{config.ServerPort}, code {config.PairingToken})";
    }

    public void PromptAddFirewallRules(AppConfig config)
    {
        try
        {
            var script =
                $"Remove-NetFirewallRule -DisplayName 'LocalLink TCP','LocalLink UDP Discovery','LocalLink UDP Remote','LocalLink ZeroTier TCP','LocalLink ZeroTier Remote' -ErrorAction SilentlyContinue; " +
                $"New-NetFirewallRule -DisplayName 'LocalLink TCP' -Direction Inbound -Protocol TCP -LocalPort {config.ServerPort} -Action Allow -Profile Private; " +
                $"New-NetFirewallRule -DisplayName 'LocalLink UDP Discovery' -Direction Inbound -Protocol UDP -LocalPort {config.DiscoveryPort} -Action Allow -Profile Private; " +
                $"New-NetFirewallRule -DisplayName 'LocalLink UDP Remote' -Direction Inbound -Protocol UDP -LocalPort {config.RemoteInputPort} -Action Allow -Profile Private; " +
                $"New-NetFirewallRule -DisplayName 'LocalLink ZeroTier TCP' -Direction Inbound -Protocol TCP -LocalPort {config.ServerPort} -Action Allow -InterfaceAlias 'ZeroTier*' -ErrorAction SilentlyContinue; " +
                $"New-NetFirewallRule -DisplayName 'LocalLink ZeroTier Remote' -Direction Inbound -Protocol UDP -LocalPort {config.RemoteInputPort} -Action Allow -InterfaceAlias 'ZeroTier*' -ErrorAction SilentlyContinue";
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -Command \"{script}\"",
                Verb = "runas",
                UseShellExecute = true
            });
            Log($"Requested Windows Firewall rules (Private + ZeroTier: TCP {config.ServerPort}, UDP {config.DiscoveryPort}/{config.RemoteInputPort})");
        }
        catch (Exception ex)
        {
            Log($"Firewall rule prompt canceled: {ex.Message}");
        }
    }

    public async Task<string> InstallCompanionApkAsync()
    {
        if (AdbPath == null) return "adb not found";
        if (CompanionApkPath == null || !File.Exists(CompanionApkPath))
            return "LocalLink.apk not found yet (build android first).";
        Log($"Installing {CompanionApkPath}...");
        var res = await RunCaptureAsync(AdbPath, $"{SerialArg()} install -r \"{CompanionApkPath}\"", 120000);
        Log($"APK install result: {res.Trim()}");
        return res.Trim();
    }

    public async Task<string> InstallBundledZeroTierApkAsync()
    {
        if (AdbPath == null) return "adb not found";
        if (ZeroTierApkPath == null || !File.Exists(ZeroTierApkPath))
            return "Bundled ZeroTierOne.apk not found under tools\\zerotier\\";
        Log($"Installing bundled ZeroTierOne.apk → {ZeroTierApkPath}");
        var res = await RunCaptureAsync(AdbPath, $"{SerialArg()} install -r \"{ZeroTierApkPath}\"", 120000);
        Log($"ZeroTier APK install result: {res.Trim()}");
        return res.Trim();
    }

    public async Task<string> SetDesktopFlagsAsync(bool enable)
    {
        if (AdbPath == null) return "adb not found";
        string sArg = SerialArg();
        string v = enable ? "1" : "0";
        await RunCaptureAsync(AdbPath, $"{sArg} shell settings put global force_desktop_mode_on_external_displays {v}");
        await RunCaptureAsync(AdbPath, $"{sArg} shell settings put global enable_freeform_support {v}");
        await RunCaptureAsync(AdbPath, $"{sArg} shell settings put global force_resizable_activities {v}");
        Log($"Set Android desktop/freeform/resizable flags to {v}. Reboot phone for full effect.");
        return enable ? "Enabled (reboot phone to apply everywhere)" : "Reset to default (0)";
    }

    public async Task<(bool Desktop, bool Freeform, bool Resizable)> GetDesktopFlagsAsync()
    {
        if (AdbPath == null) return (false, false, false);
        string sArg = SerialArg();
        var d = (await RunCaptureAsync(AdbPath, $"{sArg} shell settings get global force_desktop_mode_on_external_displays")).Trim() == "1";
        var f = (await RunCaptureAsync(AdbPath, $"{sArg} shell settings get global enable_freeform_support")).Trim() == "1";
        var r = (await RunCaptureAsync(AdbPath, $"{sArg} shell settings get global force_resizable_activities")).Trim() == "1";
        return (d, f, r);
    }

    public static string MakeFriendlyLabel(string pkg)
    {
        if (KnownLabels.TryGetValue(pkg, out var known)) return known;
        var parts = pkg.Split('.');
        var tail = parts.Last();
        if (tail is "app" or "android" or "client" or "main" or "browser" && parts.Length >= 2)
            tail = parts[^2];
        if (string.IsNullOrEmpty(tail)) return pkg;
        return char.ToUpperInvariant(tail[0]) + tail[1..];
    }

    private static async Task<string> RunCaptureAsync(string fileName, string args, int timeoutMs = 6000)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var oTask = p.StandardOutput.ReadToEndAsync();
            var eTask = p.StandardError.ReadToEndAsync();
            using var cts = new System.Threading.CancellationTokenSource(timeoutMs);
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                return "timeout";
            }
            var o = await oTask;
            var e = await eTask;
            return string.IsNullOrWhiteSpace(o) ? e : o;
        }
        catch (Exception ex) { return ex.Message; }
    }

    private void Log(string msg) => LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] [ADB] {msg}");
}
