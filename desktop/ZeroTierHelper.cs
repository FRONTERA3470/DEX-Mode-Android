using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LocalLink.Desktop;

public sealed class ZeroTierNetworkInfo
{
    public string NetworkId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public List<string> AssignedIps { get; set; } = new();
    public string IpSummary => AssignedIps.Count > 0 ? string.Join(", ", AssignedIps) : "(pending IP)";
    public string DisplayLine => $"{NetworkId}{(string.IsNullOrWhiteSpace(Name) ? "" : $" ({Name})")} • {Status} • {IpSummary}";
}

public sealed class ZeroTierStatus
{
    public bool Installed { get; set; }
    public string CliPath { get; set; } = "";
    public string NodeId { get; set; } = "";
    public bool Online { get; set; }
    public string Message { get; set; } = "";
    public List<ZeroTierNetworkInfo> Networks { get; set; } = new();
    public List<string> AdapterIps { get; set; } = new();
    public string? PrimaryIp =>
        Networks.SelectMany(n => n.AssignedIps).FirstOrDefault(ip => !ip.Contains(':'))
        ?? AdapterIps.FirstOrDefault();
}

/// <summary>
/// Clean, zero-bloat integration with the official ZeroTier One Windows client (zerotier-cli).
/// Zero background internet requests, zero bundled third-party binaries or drivers.
/// </summary>
public static class ZeroTierHelper
{
    private static readonly Regex NetIdRegex = new("^[0-9a-fA-F]{16}$", RegexOptions.Compiled);

    public static bool IsValidNetworkId(string? id)
        => !string.IsNullOrWhiteSpace(id) && NetIdRegex.IsMatch(id.Trim());

    public static string? FindCliPath()
    {
        var candidates = new[]
        {
            @"C:\ProgramData\ZeroTier\One\zerotier-cli.bat",
            @"C:\Program Files (x86)\ZeroTier\One\zerotier-cli.bat",
            @"C:\Program Files (x86)\ZeroTier\One\zerotier-one_x64.exe",
            @"C:\Program Files\ZeroTier\One\zerotier-cli.bat"
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }

    public static List<string> GetZeroTierIPv4Addresses()
    {
        return GetAllVpnIPv4Addresses()
            .Where(v => v.Label.Equals("ZeroTier", StringComparison.OrdinalIgnoreCase))
            .Select(v => v.Ip)
            .ToList();
    }

    private static readonly object VpnCacheLock = new();
    private static List<(string Label, string Ip)> _vpnCache = new();
    private static long _vpnCacheTicks;

    public static void InvalidateVpnCache()
    {
        lock (VpnCacheLock) _vpnCacheTicks = 0;
    }

    /// <summary>
    /// Auto-detects active VPN / encrypted mesh IPv4 addresses (ZeroTier, Tailscale, WireGuard, OpenVPN, TUN/TAP).
    /// Cached for 5s so high-concurrency /api/ping &amp; /api/pair calls never hammer Windows IPHLPAPI.
    /// </summary>
    public static List<(string Label, string Ip)> GetAllVpnIPv4Addresses()
    {
        var now = DateTime.UtcNow.Ticks;
        lock (VpnCacheLock)
        {
            if (_vpnCacheTicks != 0 && (now - _vpnCacheTicks) < TimeSpan.FromSeconds(5).Ticks)
                return _vpnCache;
        }

        var list = new List<(string Label, string Ip)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var info = (ni.Name + " " + ni.Description).ToLowerInvariant();
                string? label = info.Contains("zerotier") ? "ZeroTier"
                    : info.Contains("tailscale") ? "Tailscale"
                    : info.Contains("wireguard") || info.Contains("wg-") ? "WireGuard"
                    : info.Contains("openvpn") || info.Contains("tap-windows") ? "OpenVPN"
                    : (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel || info.Contains("wintun")) ? "VPN"
                    : null;
                if (label == null) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(ua.Address))
                    {
                        var ip = ua.Address.ToString();
                        if (!ip.StartsWith("169.254.") && seen.Add(ip))
                            list.Add((label, ip));
                    }
                }
            }
        }
        catch { }

        lock (VpnCacheLock)
        {
            _vpnCache = list;
            _vpnCacheTicks = now;
        }
        return list;
    }

    public static bool IsVpnIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        var clean = ip.Trim();
        if (GetAllVpnIPv4Addresses().Any(v => v.Ip == clean)) return true;
        // Common mesh VPN ranges (Tailscale 100.64.0.0/10, typical ZeroTier 10.147.x.x / 192.168.191-196.x)
        var p = clean.Split('.');
        if (p.Length == 4 && int.TryParse(p[0], out var a) && int.TryParse(p[1], out var b))
        {
            if (a == 100 && b >= 64 && b <= 127) return true;
        }
        return false;
    }

    public static async Task<ZeroTierStatus> GetStatusAsync()
    {
        var status = new ZeroTierStatus { AdapterIps = GetZeroTierIPv4Addresses() };
        var cli = FindCliPath();
        if (cli == null)
        {
            status.Installed = status.AdapterIps.Count > 0;
            status.Online = status.AdapterIps.Count > 0;
            status.Message = status.AdapterIps.Count > 0
                ? $"ZeroTier active ({string.Join(", ", status.AdapterIps)})"
                : "ZeroTier One not installed (click 'Get ZeroTier' to install the free client).";
            return status;
        }

        status.Installed = true;
        status.CliPath = cli;

        try
        {
            var infoJson = await RunCliAsync(cli, "info -j");
            if (!string.IsNullOrWhiteSpace(infoJson) && infoJson.TrimStart().StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(infoJson);
                var r = doc.RootElement;
                if (r.TryGetProperty("address", out var a)) status.NodeId = a.GetString() ?? "";
                if (r.TryGetProperty("online", out var o)) status.Online = o.ValueKind == JsonValueKind.True;
            }
        }
        catch { }

        try
        {
            var netJson = await RunCliAsync(cli, "listnetworks -j");
            if (!string.IsNullOrWhiteSpace(netJson) && netJson.TrimStart().StartsWith('['))
            {
                using var doc = JsonDocument.Parse(netJson);
                foreach (var n in doc.RootElement.EnumerateArray())
                {
                    var item = new ZeroTierNetworkInfo
                    {
                        NetworkId = n.TryGetProperty("nwid", out var idEl) ? (idEl.GetString() ?? "") : "",
                        Name = n.TryGetProperty("name", out var nmEl) ? (nmEl.GetString() ?? "") : "",
                        Status = n.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : ""
                    };
                    if (n.TryGetProperty("assignedAddresses", out var addrEl) && addrEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in addrEl.EnumerateArray())
                        {
                            var raw = a.GetString() ?? "";
                            var ip = raw.Contains('/') ? raw.Split('/')[0] : raw;
                            if (!string.IsNullOrWhiteSpace(ip)) item.AssignedIps.Add(ip);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(item.NetworkId))
                        status.Networks.Add(item);
                }
            }
        }
        catch { }

        if (status.Networks.Count > 0)
        {
            var primary = status.PrimaryIp;
            status.Message = primary != null
                ? $"Connected • Node {status.NodeId} • IP {primary}"
                : $"Joined {status.Networks.Count} network(s) — authorize this node ({status.NodeId}) in ZeroTier Central";
        }
        else if (status.AdapterIps.Count > 0)
        {
            status.Online = true;
            status.Message = $"Active • IP {string.Join(", ", status.AdapterIps)} (run LocalLink as Admin to manage networks)";
        }
        else if (status.Online)
        {
            status.Message = $"ZeroTier online (Node {status.NodeId}) — enter your 16-char Network ID and click Join.";
        }
        else
        {
            status.Message = "ZeroTier installed — make sure ZeroTier One service is running (or run Join).";
        }
        return status;
    }

    public static async Task<(bool Ok, string Message)> JoinNetworkAsync(string networkId)
    {
        var id = networkId.Trim().ToLowerInvariant();
        if (!IsValidNetworkId(id))
            return (false, "Enter a valid 16-character hex ZeroTier Network ID.");
        var cli = FindCliPath();
        if (cli == null)
            return (false, "ZeroTier One is not installed yet. Click 'Get ZeroTier' first.");
        var res = (await RunCliAsync(cli, $"join {id}")).Trim();
        if (res.Contains("200", StringComparison.OrdinalIgnoreCase))
        {
            InvalidateVpnCache();
            return (true, $"Joined {id}. Approve this PC in ZeroTier Central if private.");
        }
        if (res.Contains("authtoken", StringComparison.OrdinalIgnoreCase) || res.Contains("denied", StringComparison.OrdinalIgnoreCase))
            return (false, $"Need Admin permission (or join {id} via the ZeroTier One tray icon).");
        return (res.Length > 0, string.IsNullOrEmpty(res) ? "No response from ZeroTier CLI." : res);
    }

    public static async Task<(bool Ok, string Message)> LeaveNetworkAsync(string networkId)
    {
        var id = networkId.Trim().ToLowerInvariant();
        if (!IsValidNetworkId(id))
            return (false, "Enter a valid 16-character hex ZeroTier Network ID.");
        var cli = FindCliPath();
        if (cli == null)
            return (false, "ZeroTier One is not installed.");
        var res = (await RunCliAsync(cli, $"leave {id}")).Trim();
        if (res.Contains("200", StringComparison.OrdinalIgnoreCase))
        {
            InvalidateVpnCache();
            return (true, $"Left network {id}.");
        }
        return (false, string.IsNullOrEmpty(res) ? "Could not leave network (try ZeroTier One tray icon)." : res);
    }

    private static async Task<string> RunCliAsync(string cliPath, string args)
    {
        try
        {
            bool isBat = cliPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo
            {
                FileName = isBat ? "cmd.exe" : cliPath,
                Arguments = isBat ? $"/c \"\"{cliPath}\" {args}\"" : $"-q {args}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new System.Threading.CancellationTokenSource(5000);
            try { await p.WaitForExitAsync(cts.Token); }
            catch { try { p.Kill(true); } catch { } return ""; }
            var output = (await outTask).Trim();
            return !string.IsNullOrEmpty(output) ? output : (await errTask).Trim();
        }
        catch { return ""; }
    }
}
