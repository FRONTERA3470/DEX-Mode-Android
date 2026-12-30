using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalLink.Desktop;

public sealed class AppConfig
{
    public int ServerPort { get; set; } = 48765;
    public int DiscoveryPort { get; set; } = 48766;
    public int VirtualCamPort { get; set; } = 48767;
    public int RemoteInputPort { get; set; } = 48769;
    public bool AllowRemoteInput { get; set; } = true;
    public bool AllowRemoteFiles { get; set; } = true;
    public bool AllowRemoteTasks { get; set; } = true;
    public bool AllowRemotePower { get; set; } = false;
    public bool AllowRemoteScreen { get; set; } = false;
    public string PcId { get; set; } = Guid.NewGuid().ToString("N")[..16];
    public string PairingToken { get; set; } = GenerateToken();
    public string ReceiveFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads", "LocalLink");
    public string SnapshotFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "LocalLink");
    public string RecordingFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "LocalLink");
    public bool AutoSyncClipboard { get; set; } = true;
    public bool ShowNotificationPopups { get; set; } = true;
    public bool ShowCallPopups { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public string LastPhoneIp { get; set; } = "";
    public string PreferredDesktopMode { get; set; } = "Auto"; // Auto | UsbOnly | WifiHotspot
    public string ZeroTierNetworkId { get; set; } = "";
    public bool InternetLowBandwidth { get; set; } = false; // 3 Mbps / 30 fps for ZeroTier / 4G / 5G
    public int CameraRotation { get; set; } = 0; // 0 | 90 | 180 | 270
    public bool CameraMirror { get; set; } = false;

    public static string GenerateToken()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<byte> buf = stackalloc byte[8];
        RandomNumberGenerator.Fill(buf);
        var res = new char[8];
        for (int i = 0; i < res.Length; i++)
            res[i] = chars[buf[i] % chars.Length];
        return new string(res);
    }

    private static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalLink", "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null && !string.IsNullOrWhiteSpace(cfg.PairingToken))
                    return cfg;
            }
        }
        catch { }
        var created = new AppConfig();
        created.Save();
        return created;
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

public sealed class ConnectedDeviceInfo
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "Unknown Phone";
    public string Model { get; set; } = "";
    public string AndroidVersion { get; set; } = "";
    public string RemoteIp { get; set; } = "";
    public DateTime LastSeen { get; set; } = DateTime.Now;
    public string DisplayLabel => $"{DeviceName} ({RemoteIp})";
}

public sealed class AdbDeviceItem
{
    public string Serial { get; set; } = "";
    public string Model { get; set; } = "";
    public string AndroidVersion { get; set; } = "";
    public bool IsWireless { get; set; }
    public string DisplayLabel => $"{(IsWireless ? "Wi-Fi" : "USB")} • {(string.IsNullOrWhiteSpace(Model) ? Serial : Model)} ({Serial})";
    public override string ToString() => DisplayLabel;
}

public sealed class NotificationItem
{
    public string Id { get; set; } = "";
    public string AppName { get; set; } = "";
    public string PackageName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public bool CanReply { get; set; }
    public string ReplyBadge => CanReply ? "↩ Reply" : "";
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string TimeText => Timestamp.ToString("HH:mm:ss");
}

public sealed class SmsMessageItem
{
    public string Id { get; set; } = "";
    public long ThreadId { get; set; }
    public string Address { get; set; } = "";
    public string Name { get; set; } = "";
    public string Body { get; set; } = "";
    public long DateMs { get; set; }
    public bool Incoming { get; set; }
    public string DisplaySender => !string.IsNullOrWhiteSpace(Name) ? Name : Address;
    public string DirectionLabel => Incoming ? "Received" : "Sent";
    public string TimeText => DateTimeOffset.FromUnixTimeMilliseconds(DateMs > 0 ? DateMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).LocalDateTime.ToString("dd MMM HH:mm");
}

public sealed class SmsThread
{
    public string Address { get; set; } = "";
    public string Name { get; set; } = "";
    public string LastBody { get; set; } = "";
    public long LastDateMs { get; set; }
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Name) ? Name : Address;
    public string Preview => LastBody.Length > 48 ? LastBody[..48] + "…" : LastBody;
    public override string ToString() => $"{DisplayTitle} — {Preview}";
}

public sealed class AudioStatus
{
    public int MediaVol { get; set; }
    public int MediaMax { get; set; } = 15;
    public int RingVol { get; set; }
    public int RingMax { get; set; } = 15;
    public int AlarmVol { get; set; }
    public int AlarmMax { get; set; } = 15;
    public bool Muted { get; set; }
}

public sealed class CallAlert
{
    public string State { get; set; } = "IDLE"; // RINGING, OFFHOOK, IDLE
    public string Number { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string DisplayCaller => !string.IsNullOrWhiteSpace(Name)
        ? $"{Name} ({Number})"
        : (!string.IsNullOrWhiteSpace(Number) ? Number : "Unknown Caller");
    public string TimeText => Timestamp.ToString("HH:mm:ss");
}

public sealed class ClipboardEntry
{
    public string Direction { get; set; } = "PC → Phone";
    public string Text { get; set; } = "";
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Preview => Text.Replace("\r", " ").Replace("\n", " ").Length > 140
        ? Text.Replace("\r", " ").Replace("\n", " ")[..140] + "…"
        : Text.Replace("\r", " ").Replace("\n", " ");
    public string TimeText => Timestamp.ToString("HH:mm:ss");
}

public sealed class FileTransferItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Direction { get; set; } = "Received"; // Received | Sent
    public string FileName { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Status { get; set; } = "Completed";
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string SizeText => FormatBytes(SizeBytes);
    public string TimeText => Timestamp.ToString("HH:mm:ss");

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}

public sealed class PhoneAppInfo
{
    public string PackageName { get; set; } = "";
    public string Label { get; set; } = "";
    public string Component { get; set; } = "";
    public override string ToString() => $"{Label}  ({PackageName})";
}

public sealed class CameraStatus
{
    public bool Active { get; set; }
    public string Lens { get; set; } = "back";
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps { get; set; }
    public string Error { get; set; } = "";
}

public sealed class DiscoveredPhone
{
    public string Ip { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string Model { get; set; } = "";
    public string AndroidVersion { get; set; } = "";
    public bool HasApp { get; set; }
    public bool HasWirelessAdb { get; set; }
    public bool Paired { get; set; }
    public string DisplayTitle => !string.IsNullOrWhiteSpace(DeviceName) ? DeviceName : $"Android Device ({Ip})";
    public string CapabilitiesBadge
    {
        get
        {
            var parts = new System.Collections.Generic.List<string>();
            if (HasApp) parts.Add(Paired ? "App Connected" : "LocalLink App");
            if (HasWirelessAdb) parts.Add("ADB :5555");
            return parts.Count > 0 ? string.Join(" + ", parts) : "Found";
        }
    }
    public string DetailLine => $"{Ip}  •  {CapabilitiesBadge}" + (!string.IsNullOrWhiteSpace(AndroidVersion) ? $"  •  Android {AndroidVersion}" : "");
}
