using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LocalLink.Desktop;

public sealed class LocalServer : IDisposable
{
    private readonly AppConfig _config;
    private TcpListener? _listener;
    private TcpListener? _camOutListener;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;

    private sealed class SseClient
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N");
        public string DeviceId { get; init; } = "";
        public string RemoteIp { get; init; } = "";
        public required StreamWriter Writer { get; init; }
    }

    private readonly ConcurrentDictionary<string, SseClient> _sseClients = new();
    private readonly ConcurrentDictionary<string, ConnectedDeviceInfo> _pairedDevices = new();
    private readonly ConcurrentDictionary<string, FileTransferItem> _outbox = new();
    private readonly ConcurrentDictionary<string, StreamWriter> _mjpegClients = new();
    private readonly ConcurrentDictionary<string, TcpClient> _mjpegTcpClients = new();

    /// <summary>When set, targeted commands (camera, SMS, audio, notif reply) go only to this phone. Null/empty = broadcast to all.</summary>
    public string? ActiveTargetDeviceId { get; set; }
    public IReadOnlyCollection<ConnectedDeviceInfo> PairedDevices => _pairedDevices.Values.ToList();

    private byte[]? _latestJpeg;
    private readonly object _jpegLock = new();

    public event Action<ConnectedDeviceInfo>? DevicePaired;
    public event Action<NotificationItem, bool>? NotificationReceived;
    public event Action<CallAlert>? CallAlertReceived;
    public event Action<string>? ClipboardReceived;
    public event Action<FileTransferItem>? FileReceived;
    public event Action<string, long, long>? TransferProgress;
    public event Action<byte[], int, int>? CameraFrameReceived;
    public event Action<CameraStatus>? CameraStatusChanged;
    public event Action<List<SmsMessageItem>>? SmsThreadsReceived;
    public event Action<SmsMessageItem>? IncomingSmsReceived;
    public event Action<AudioStatus>? AudioStatusReceived;
    public event Action<string>? LogMessage;
    public event Action<string>? OutboxFileAcked;

    private long _totalLocalRequests;
    private long _lastAuthRejectLogTicks;
    public int ConnectedClients => _sseClients.Count;
    public long TotalLocalRequests => Interlocked.Read(ref _totalLocalRequests);
    public byte[]? LatestJpeg { get { lock (_jpegLock) return _latestJpeg; } }
    public bool IsRunning => _listener != null;
    public RemoteInputController Remote { get; }

    public LocalServer(AppConfig config)
    {
        _config = config;
        Remote = new RemoteInputController(config);
        Remote.LogMessage += msg => LogMessage?.Invoke(msg);
        Directory.CreateDirectory(_config.ReceiveFolder);
        Directory.CreateDirectory(_config.SnapshotFolder);
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _listener = new TcpListener(IPAddress.Any, _config.ServerPort);
        _listener.Start();
        Log($"Local HTTP/SSE server listening on 0.0.0.0:{_config.ServerPort} (LAN/hotspot/USB only, zero cloud)");

        _ = Task.Run(() => AcceptLoopAsync(_listener, HandleClientAsync, ct), ct);

        try
        {
            _camOutListener = new TcpListener(IPAddress.Loopback, _config.VirtualCamPort);
            _camOutListener.Start();
            Log($"Local camera relay ready on http://127.0.0.1:{_config.VirtualCamPort}/cam.mjpg (loopback only)");
            _ = Task.Run(() => AcceptLoopAsync(_camOutListener, HandleVirtualCamClientAsync, ct), ct);
        }
        catch (Exception ex)
        {
            Log($"Virtual cam relay unavailable: {ex.Message}");
        }

        try
        {
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.ReceiveBufferSize = 256 * 1024;
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _config.DiscoveryPort));
            _ = Task.Run(() => DiscoveryLoopAsync(ct), ct);
            Log($"UDP LAN discovery listening on port {_config.DiscoveryPort}");
        }
        catch (Exception ex)
        {
            Log($"UDP discovery unavailable: {ex.Message}");
        }

        Remote.Start();
    }

    private async Task AcceptLoopAsync(TcpListener listener, Func<TcpClient, CancellationToken, Task> handler, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                _ = Task.Run(() => handler(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Log($"Accept error: {ex.Message}");
            }
        }
    }

    private async Task DiscoveryLoopAsync(CancellationToken ct)
    {
        if (_udp == null) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var res = await _udp.ReceiveAsync(ct);
                var msg = Encoding.UTF8.GetString(res.Buffer).Trim();
                if (msg.StartsWith("LOCALLINK_DISCOVER", StringComparison.OrdinalIgnoreCase))
                {
                    var ips = GetLocalIPv4Addresses();
                    var replyObj = new
                    {
                        app = "LocalLink",
                        pcId = _config.PcId,
                        pcName = Environment.MachineName,
                        port = _config.ServerPort,
                        ips
                    };
                    var bytes = Encoding.UTF8.GetBytes("LOCALLINK_HERE " + JsonSerializer.Serialize(replyObj));
                    await _udp.SendAsync(bytes, bytes.Length, res.RemoteEndPoint);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    public const int PhoneDiscoveryPort = 48768;

    private static List<(IPAddress Ip, IPAddress Broadcast)> GetActiveLanInterfaces()
    {
        var list = new List<(IPAddress, IPAddress)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = ni.Description.ToLowerInvariant();
                if (desc.Contains("virtualbox") || desc.Contains("vmware") || desc.Contains("hyper-v") || desc.Contains("wsl"))
                    continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    // Only scan private RFC1918 LAN / phone hotspot ranges
                    bool isPrivate = bytes[0] == 10
                        || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                        || (bytes[0] == 192 && bytes[1] == 168);
                    if (!isPrivate) continue;
                    var bcast = new IPAddress(new byte[] { bytes[0], bytes[1], bytes[2], 255 });
                    list.Add((ua.Address, bcast));
                }
            }
        }
        catch { }
        return list;
    }

    public static string? PickLocalIpForTarget(string targetIp)
    {
        var lans = GetActiveLanInterfaces();
        if (IPAddress.TryParse(targetIp, out var t))
        {
            var tb = t.GetAddressBytes();
            foreach (var (ip, _) in lans)
            {
                var ib = ip.GetAddressBytes();
                if (ib[0] == tb[0] && ib[1] == tb[1] && ib[2] == tb[2])
                    return ip.ToString();
            }
        }
        return lans.FirstOrDefault().Ip?.ToString() ?? GetLocalIPv4Addresses().FirstOrDefault();
    }

    /// <summary>
    /// Scans the local Wi-Fi / hotspot for phones running the LocalLink Android app (UDP 48768)
    /// and/or exposing Wireless ADB (TCP 5555 on local /24 subnet). Strictly local, zero cloud.
    /// </summary>
    public async Task<List<DiscoveredPhone>> ScanWifiDevicesAsync(string? hintIp = null)
    {
        var found = new ConcurrentDictionary<string, DiscoveredPhone>(StringComparer.OrdinalIgnoreCase);
        var lans = GetActiveLanInterfaces();
        Log($"Scanning {lans.Count} local Wi-Fi/hotspot interface(s) for LocalLink phones & ADB :5555…");

        // 1. UDP broadcast discovery for LocalLink Android app (port 48768)
        var udpTask = Task.Run(async () =>
        {
            try
            {
                using var udp = new UdpClient();
                udp.EnableBroadcast = true;
                udp.Client.ReceiveTimeout = 500;
                var req = Encoding.UTF8.GetBytes("LOCALLINK_FIND_PHONE");

                async Task SendProbesAsync()
                {
                    try { await udp.SendAsync(req, req.Length, new IPEndPoint(IPAddress.Broadcast, PhoneDiscoveryPort)); } catch { }
                    foreach (var (_, bcast) in lans)
                        try { await udp.SendAsync(req, req.Length, new IPEndPoint(bcast, PhoneDiscoveryPort)); } catch { }
                    if (!string.IsNullOrWhiteSpace(hintIp) && IPAddress.TryParse(hintIp.Split(':')[0], out var hip))
                        try { await udp.SendAsync(req, req.Length, new IPEndPoint(hip, PhoneDiscoveryPort)); } catch { }
                }

                await SendProbesAsync();
                using var cts = new CancellationTokenSource(1800);
                var secondProbe = Task.Run(async () =>
                {
                    try { await Task.Delay(450, cts.Token); await SendProbesAsync(); } catch { }
                });
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        var res = await udp.ReceiveAsync(cts.Token);
                        var text = Encoding.UTF8.GetString(res.Buffer).Trim();
                        if (!text.StartsWith("LOCALLINK_PHONE ", StringComparison.Ordinal)) continue;
                        var json = text["LOCALLINK_PHONE ".Length..];
                        using var doc = JsonDocument.Parse(json);
                        var r = doc.RootElement;
                        var ip = res.RemoteEndPoint.Address.ToString();
                        var entry = found.GetOrAdd(ip, _ => new DiscoveredPhone { Ip = ip });
                        entry.HasApp = true;
                        entry.DeviceName = GetStr(r, "deviceName", entry.DeviceName);
                        entry.Model = GetStr(r, "model", entry.Model);
                        entry.AndroidVersion = GetStr(r, "androidVersion", entry.AndroidVersion);
                        entry.Paired = r.TryGetProperty("paired", out var pEl) && pEl.ValueKind == JsonValueKind.True;
                    }
                    catch (OperationCanceledException) { break; }
                    catch { }
                }
                await secondProbe;
            }
            catch { }
        });

        // 2. Fast bounded TCP 5555 probe across active local /24 subnet(s)
        var adbTask = Task.Run(async () =>
        {
            var candidates = new HashSet<string>();
            foreach (var (ip, _) in lans)
            {
                var b = ip.GetAddressBytes();
                for (int host = 1; host <= 254; host++)
                {
                    if (host == b[3]) continue;
                    candidates.Add($"{b[0]}.{b[1]}.{b[2]}.{host}");
                }
            }
            if (!string.IsNullOrWhiteSpace(hintIp))
            {
                var cleanHint = hintIp.Split(':')[0].Trim();
                if (IPAddress.TryParse(cleanHint, out _)) candidates.Add(cleanHint);
            }

            using var sem = new SemaphoreSlim(32);
            var tasks = candidates.Select(async targetIp =>
            {
                await sem.WaitAsync();
                try
                {
                    using var tcp = new TcpClient();
                    using var pCts = new CancellationTokenSource(250);
                    await tcp.ConnectAsync(targetIp, 5555, pCts.Token);
                    if (tcp.Connected)
                    {
                        var entry = found.GetOrAdd(targetIp, _ => new DiscoveredPhone { Ip = targetIp });
                        entry.HasWirelessAdb = true;
                    }
                }
                catch { }
                finally { sem.Release(); }
            });
            await Task.WhenAll(tasks);
        });

        await Task.WhenAll(udpTask, adbTask);

        var sorted = found.Values
            .OrderByDescending(d => d.HasApp && d.HasWirelessAdb)
            .ThenByDescending(d => d.HasApp)
            .ThenByDescending(d => d.HasWirelessAdb)
            .ThenBy(d => d.Ip)
            .ToList();
        Log($"Wi-Fi scan finished: {sorted.Count} device(s) found.");
        return sorted;
    }

    public async Task<string> SendPairingInviteAsync(string phoneIp)
    {
        try
        {
            var pcIp = PickLocalIpForTarget(phoneIp) ?? "127.0.0.1";
            var payload = JsonSerializer.Serialize(new
            {
                host = pcIp,
                port = _config.ServerPort,
                token = _config.PairingToken,
                pcName = Environment.MachineName
            });
            var bytes = Encoding.UTF8.GetBytes("LOCALLINK_INVITE " + payload);
            using var udp = new UdpClient();
            await udp.SendAsync(bytes, bytes.Length, phoneIp, PhoneDiscoveryPort);
            Log($"Sent pairing invite to {phoneIp} → PC {pcIp}:{_config.ServerPort}");
            return $"Invite sent to {phoneIp}! Tap 'Pair' on your phone to confirm.";
        }
        catch (Exception ex)
        {
            return $"Invite failed: {ex.Message}";
        }
    }

    public static List<string> GetLocalIPv4Addresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = ni.Description.ToLowerInvariant();
                if (desc.Contains("virtualbox") || desc.Contains("vmware") || desc.Contains("hyper-v") || desc.Contains("wsl"))
                    continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                    {
                        var ip = ua.Address.ToString();
                        if (!ip.StartsWith("169.254.")) list.Add(ip);
                    }
                }
            }
        }
        catch { }
        return list;
    }

    private bool IsAuthorized(Dictionary<string, string> headers, Dictionary<string, string> query)
    {
        var expected = Encoding.UTF8.GetBytes((_config.PairingToken ?? "").Trim().ToUpperInvariant());
        if (expected.Length == 0) return false;
        if (headers.TryGetValue("x-locallink-token", out var hTok))
        {
            var supplied = Encoding.UTF8.GetBytes(hTok.Trim().ToUpperInvariant());
            if (supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected))
                return true;
        }
        if (query.TryGetValue("token", out var qTok))
        {
            var supplied = Encoding.UTF8.GetBytes(qTok.Trim().ToUpperInvariant());
            if (supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected))
                return true;
        }
        return false;
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
            var stream = client.GetStream();
            stream.ReadTimeout = 120000;

            try
            {
                var (method, rawPath, headers) = await ReadHttpHeaderAsync(stream, ct);
                if (string.IsNullOrEmpty(method)) return;

                Interlocked.Increment(ref _totalLocalRequests);
                var (path, query) = SplitPathAndQuery(rawPath);

                // CORS preflight safety (local only)
                if (method == "OPTIONS")
                {
                    await WriteResponseAsync(stream, 204, "No Content", "text/plain", Array.Empty<byte>());
                    return;
                }

                // Public ping (no sensitive data exposed)
                if (method == "GET" && path == "/api/ping")
                {
                    await WriteJsonAsync(stream, 200, new
                    {
                        app = "LocalLink",
                        version = "1.6.1",
                        pcId = _config.PcId,
                        pcName = Environment.MachineName,
                        remoteInputPort = _config.RemoteInputPort,
                        zeroTierIp = ZeroTierHelper.GetZeroTierIPv4Addresses().FirstOrDefault() ?? "",
                        zeroTierNetworkId = _config.ZeroTierNetworkId ?? "",
                        needsToken = true
                    });
                    return;
                }

                // Token check for every functional endpoint
                if (!IsAuthorized(headers, query))
                {
                    // Drain small unread POST bodies (<=64 KB) to prevent Windows Winsock TCP RST on 401 close
                    if (headers.TryGetValue("content-length", out var clStr) && int.TryParse(clStr, out var cl) && cl > 0 && cl <= 65536)
                    {
                        var drain = new byte[Math.Min(cl, 4096)];
                        int rem = cl;
                        while (rem > 0)
                        {
                            int n = await stream.ReadAsync(drain.AsMemory(0, Math.Min(rem, drain.Length)), ct);
                            if (n <= 0) break;
                            rem -= n;
                        }
                    }
                    await WriteJsonAsync(stream, 401, new { error = "Invalid or missing pairing token" });
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    // Rate-limit unauthorized log spam so bad-token floods cannot stall the UI Dispatcher
                    var nowTicks = DateTime.UtcNow.Ticks;
                    var prev = Interlocked.Read(ref _lastAuthRejectLogTicks);
                    if (nowTicks - prev > TimeSpan.FromSeconds(2).Ticks &&
                        Interlocked.CompareExchange(ref _lastAuthRejectLogTicks, nowTicks, prev) == prev)
                    {
                        Log($"Rejected unauthorized request from {remoteIp} ({method} {path})");
                    }
                    return;
                }

                if (method == "POST" && path == "/api/pair")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body.Length > 0 ? body : "{}"u8.ToArray());
                    var root = doc.RootElement;
                    var info = new ConnectedDeviceInfo
                    {
                        DeviceId = GetStr(root, "deviceId", remoteIp),
                        DeviceName = GetStr(root, "deviceName", "Android Phone"),
                        Model = GetStr(root, "model", ""),
                        AndroidVersion = GetStr(root, "androidVersion", ""),
                        RemoteIp = remoteIp,
                        LastSeen = DateTime.Now
                    };
                    _pairedDevices[info.DeviceId] = info;
                    DevicePaired?.Invoke(info);
                    Log($"Paired with {info.DeviceName} ({info.Model}, Android {info.AndroidVersion}) @ {remoteIp}");
                    await WriteJsonAsync(stream, 200, new
                    {
                        ok = true,
                        pcId = _config.PcId,
                        pcName = Environment.MachineName,
                        remoteInputPort = _config.RemoteInputPort,
                        zeroTierIp = ZeroTierHelper.GetZeroTierIPv4Addresses().FirstOrDefault() ?? "",
                        zeroTierNetworkId = _config.ZeroTierNetworkId ?? "",
                        autoSyncClipboard = _config.AutoSyncClipboard
                    });
                    return;
                }

                if (method == "GET" && path == "/api/events")
                {
                    var devId = query.TryGetValue("deviceId", out var dVal) ? dVal : remoteIp;
                    await HandleSseClientAsync(stream, remoteIp, devId, ct);
                    return;
                }

                if (method == "POST" && path == "/api/clipboard")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body);
                    var text = GetStr(doc.RootElement, "text", "");
                    if (!string.IsNullOrEmpty(text))
                        ClipboardReceived?.Invoke(text);
                    await WriteJsonAsync(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/notification")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body);
                    var r = doc.RootElement;
                    var removed = r.TryGetProperty("removed", out var remEl) && remEl.ValueKind == JsonValueKind.True;
                    var item = new NotificationItem
                    {
                        Id = GetStr(r, "id", Guid.NewGuid().ToString("N")),
                        AppName = GetStr(r, "appName", GetStr(r, "packageName", "App")),
                        PackageName = GetStr(r, "packageName", ""),
                        Title = GetStr(r, "title", ""),
                        Text = GetStr(r, "text", ""),
                        CanReply = r.TryGetProperty("canReply", out var crEl) && crEl.ValueKind == JsonValueKind.True,
                        Timestamp = DateTime.Now
                    };
                    NotificationReceived?.Invoke(item, removed);
                    await WriteJsonAsync(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/sms/threads")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body);
                    var list = new List<SmsMessageItem>();
                    if (doc.RootElement.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in arr.EnumerateArray())
                        {
                            list.Add(new SmsMessageItem
                            {
                                Id = GetStr(m, "id", ""),
                                ThreadId = m.TryGetProperty("threadId", out var tEl) && tEl.TryGetInt64(out var tv) ? tv : 0,
                                Address = GetStr(m, "address", ""),
                                Name = GetStr(m, "name", ""),
                                Body = GetStr(m, "body", ""),
                                DateMs = m.TryGetProperty("date", out var dEl) && dEl.TryGetInt64(out var dv) ? dv : 0,
                                Incoming = m.TryGetProperty("incoming", out var iEl) && iEl.ValueKind == JsonValueKind.True
                            });
                        }
                    }
                    SmsThreadsReceived?.Invoke(list);
                    Log($"Synced {list.Count} SMS messages from phone");
                    await WriteJsonAsync(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/sms/incoming")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body);
                    var r = doc.RootElement;
                    var msg = new SmsMessageItem
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Address = GetStr(r, "address", ""),
                        Name = GetStr(r, "name", ""),
                        Body = GetStr(r, "body", ""),
                        DateMs = r.TryGetProperty("date", out var dEl) && dEl.TryGetInt64(out var dv) ? dv : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Incoming = true
                    };
                    IncomingSmsReceived?.Invoke(msg);
                    Log($"Incoming SMS from {msg.DisplaySender}");
                    await WriteJsonAsync(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/audio/status")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body);
                    var r = doc.RootElement;
                    var st = new AudioStatus
                    {
                        MediaVol = GetInt(r, "mediaVol", 0),
                        MediaMax = Math.Max(1, GetInt(r, "mediaMax", 15)),
                        RingVol = GetInt(r, "ringVol", 0),
                        RingMax = Math.Max(1, GetInt(r, "ringMax", 15)),
                        AlarmVol = GetInt(r, "alarmVol", 0),
                        AlarmMax = Math.Max(1, GetInt(r, "alarmMax", 15)),
                        Muted = r.TryGetProperty("muted", out var mEl) && mEl.ValueKind == JsonValueKind.True
                    };
                    AudioStatusReceived?.Invoke(st);
                    await WriteJsonAsync(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/call")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body);
                    var r = doc.RootElement;
                    var alert = new CallAlert
                    {
                        State = GetStr(r, "state", "IDLE").ToUpperInvariant(),
                        Number = GetStr(r, "number", ""),
                        Name = GetStr(r, "name", ""),
                        Timestamp = DateTime.Now
                    };
                    CallAlertReceived?.Invoke(alert);
                    await WriteJsonAsync(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/file")
                {
                    var rawName = query.TryGetValue("name", out var qn) ? Uri.UnescapeDataString(qn) : $"file_{DateTime.Now:yyyyMMdd_HHmmss}";
                    var safeName = SanitizeFileName(rawName);
                    Directory.CreateDirectory(_config.ReceiveFolder);
                    var destPath = GetUniquePath(Path.Combine(_config.ReceiveFolder, safeName));
                    long totalExpected = headers.TryGetValue("content-length", out var cl) && long.TryParse(cl, out var parsedLen) ? parsedLen : -1;

                    long received = 0;
                    await using (var fs = File.Create(destPath))
                    {
                        var buf = new byte[64 * 1024];
                        if (totalExpected >= 0)
                        {
                            while (received < totalExpected)
                            {
                                var toRead = (int)Math.Min(buf.Length, totalExpected - received);
                                var n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct);
                                if (n <= 0) break;
                                await fs.WriteAsync(buf.AsMemory(0, n), ct);
                                received += n;
                                if (received % (512 * 1024) == 0 || received == totalExpected)
                                    TransferProgress?.Invoke(safeName, received, totalExpected);
                            }
                        }
                        else if (headers.TryGetValue("transfer-encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                        {
                            received = await CopyChunkedToStreamAsync(stream, fs, safeName, ct);
                        }
                        else
                        {
                            int n;
                            while ((n = await stream.ReadAsync(buf, ct)) > 0)
                            {
                                await fs.WriteAsync(buf.AsMemory(0, n), ct);
                                received += n;
                            }
                        }
                    }

                    var item = new FileTransferItem
                    {
                        Direction = "Received",
                        FileName = Path.GetFileName(destPath),
                        LocalPath = destPath,
                        SizeBytes = received,
                        Status = "Completed",
                        Timestamp = DateTime.Now
                    };
                    FileReceived?.Invoke(item);
                    Log($"Received file: {item.FileName} ({item.SizeText}) from {remoteIp}");
                    await WriteJsonAsync(stream, 200, new { ok = true, fileName = item.FileName, size = received });
                    return;
                }

                if (method == "GET" && path == "/api/outbox")
                {
                    var items = _outbox.Values.Select(f => new { id = f.Id, name = f.FileName, size = f.SizeBytes }).ToList();
                    await WriteJsonAsync(stream, 200, new { files = items });
                    return;
                }

                if (method == "GET" && path.StartsWith("/api/outbox/") && !path.EndsWith("/ack"))
                {
                    var id = path["/api/outbox/".Length..].Trim('/');
                    if (_outbox.TryGetValue(id, out var f) && File.Exists(f.LocalPath))
                    {
                        var fi = new FileInfo(f.LocalPath);
                        var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {fi.Length}\r\nX-File-Name: {Uri.EscapeDataString(f.FileName)}\r\nConnection: close\r\n\r\n";
                        var hdrBytes = Encoding.ASCII.GetBytes(hdr);
                        await stream.WriteAsync(hdrBytes, ct);
                        await using var fs = File.OpenRead(f.LocalPath);
                        await fs.CopyToAsync(stream, 64 * 1024, ct);
                        return;
                    }
                    await WriteJsonAsync(stream, 404, new { error = "Not found" });
                    return;
                }

                if (method == "POST" && path.StartsWith("/api/outbox/") && path.EndsWith("/ack"))
                {
                    var id = path["/api/outbox/".Length..^"/ack".Length].Trim('/');
                    if (_outbox.TryRemove(id, out var f))
                    {
                        OutboxFileAcked?.Invoke(id);
                        Log($"Phone received file: {f.FileName} ({f.SizeText})");
                    }
                    await WriteJsonAsync(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/camera/status")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body);
                    var r = doc.RootElement;
                    var st = new CameraStatus
                    {
                        Active = r.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True,
                        Lens = GetStr(r, "lens", "back"),
                        Width = r.TryGetProperty("width", out var w) && w.TryGetInt32(out var wi) ? wi : 0,
                        Height = r.TryGetProperty("height", out var h) && h.TryGetInt32(out var hi) ? hi : 0,
                        Fps = r.TryGetProperty("fps", out var f) && f.TryGetDouble(out var fd) ? fd : 0,
                        Error = GetStr(r, "error", "")
                    };
                    CameraStatusChanged?.Invoke(st);
                    await WriteJsonAsync(stream, 200, new { ok = true });
                    return;
                }

                if (method == "POST" && path == "/api/camera/stream")
                {
                    await HandleCameraUploadStreamAsync(stream, ct);
                    return;
                }

                // ---- Local Wi-Fi PC Remote Control (NO game controllers, NO cloud) ----
                if (method == "POST" && path == "/api/pc/input")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body.Length > 0 ? body : "{}"u8.ToArray());
                    var cmd = GetStr(doc.RootElement, "cmd", "");
                    bool ok = _config.AllowRemoteInput && Remote.TryParseAndExecute($"{_config.PairingToken}|{cmd}");
                    await WriteJsonAsync(stream, ok ? 200 : 403, new { ok });
                    return;
                }

                if (method == "GET" && path == "/api/pc/files")
                {
                    var dirPath = query.TryGetValue("path", out var pv) ? Uri.UnescapeDataString(pv) : "drives";
                    await WriteJsonAsync(stream, 200, Remote.ListDirectory(dirPath));
                    return;
                }

                if (method == "GET" && path == "/api/pc/file")
                {
                    var reqPath = query.TryGetValue("path", out var fv) ? Uri.UnescapeDataString(fv) : "";
                    var safe = Remote.ValidateReadableFile(reqPath);
                    if (safe == null)
                    {
                        await WriteJsonAsync(stream, 404, new { error = "File unavailable or remote files disabled" });
                        return;
                    }
                    var fi = new FileInfo(safe);
                    var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {fi.Length}\r\nX-File-Name: {Uri.EscapeDataString(fi.Name)}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
                    await using var fs = File.OpenRead(safe);
                    await fs.CopyToAsync(stream, 64 * 1024, ct);
                    Log($"Phone downloaded PC file: {fi.Name} ({FileTransferItem.FormatBytes(fi.Length)})");
                    return;
                }

                if (method == "GET" && path == "/api/pc/tasks")
                {
                    await WriteJsonAsync(stream, 200, Remote.ListTasks());
                    return;
                }

                if (method == "POST" && path == "/api/pc/task/kill")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body.Length > 0 ? body : "{}"u8.ToArray());
                    int pid = GetInt(doc.RootElement, "pid", -1);
                    var (ok, msg) = Remote.KillTask(pid);
                    await WriteJsonAsync(stream, ok ? 200 : 403, new { ok, message = msg });
                    return;
                }

                if (method == "GET" && path == "/api/pc/screen")
                {
                    if (!_config.AllowRemoteScreen)
                    {
                        await WriteJsonAsync(stream, 403, new { error = "Remote screen preview disabled on laptop." });
                        return;
                    }
                    int maxW = query.TryGetValue("w", out var wv) && int.TryParse(wv, out var wi) ? wi : 960;
                    var jpg = await Remote.CaptureScreenJpegAsync(maxW, 55);
                    if (jpg == null || jpg.Length == 0)
                    {
                        await WriteJsonAsync(stream, 503, new { error = "Screen busy" });
                        return;
                    }
                    await WriteResponseAsync(stream, 200, "OK", "image/jpeg", jpg);
                    return;
                }

                if (method == "POST" && path == "/api/pc/power")
                {
                    var body = await ReadBodyBytesAsync(stream, headers, ct);
                    using var doc = JsonDocument.Parse(body.Length > 0 ? body : "{}"u8.ToArray());
                    var action = GetStr(doc.RootElement, "action", "");
                    var (ok, msg) = Remote.ExecutePowerAction(action);
                    await WriteJsonAsync(stream, ok ? 200 : 403, new { ok, message = msg });
                    return;
                }

                await WriteJsonAsync(stream, 404, new { error = "Unknown endpoint" });
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log($"Request error ({remoteIp}): {ex.Message}");
            }
        }
    }

    private async Task HandleSseClientAsync(NetworkStream stream, string remoteIp, string deviceId, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var hdr = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: keep-alive\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
        await stream.FlushAsync(ct);

        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        var client = new SseClient { Id = id, DeviceId = deviceId, RemoteIp = remoteIp, Writer = writer };
        _sseClients[id] = client;
        Log($"Live sync channel connected from {remoteIp} (device {deviceId})");

        try
        {
            await writer.WriteAsync("event: ready\ndata: {\"ok\":true}\n\n");
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(15000, ct);
                await writer.WriteAsync(": keepalive\n\n");
            }
        }
        catch { }
        finally
        {
            _sseClients.TryRemove(id, out _);
            Log($"Live sync channel closed ({remoteIp})");
        }
    }

    public Task BroadcastEventAsync(string eventName, object payload)
        => SendEventAsync(eventName, payload, targetDeviceId: null);

    public async Task SendEventAsync(string eventName, object payload, string? targetDeviceId)
    {
        var json = JsonSerializer.Serialize(payload);
        var msg = $"event: {eventName}\ndata: {json}\n\n";
        var dead = new List<string>();
        bool useTarget = !string.IsNullOrWhiteSpace(targetDeviceId);
        foreach (var kv in _sseClients)
        {
            if (useTarget && !string.Equals(kv.Value.DeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                await kv.Value.Writer.WriteAsync(msg);
            }
            catch
            {
                dead.Add(kv.Key);
            }
        }
        foreach (var d in dead) _sseClients.TryRemove(d, out _);
    }

    public void DisconnectDevice(string deviceId)
    {
        _pairedDevices.TryRemove(deviceId, out _);
        foreach (var kv in _sseClients.Where(c => string.Equals(c.Value.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _sseClients.TryRemove(kv.Key, out _);
            try { kv.Value.Writer.Dispose(); } catch { }
        }
        Log($"Disconnected device {deviceId}");
    }

    public FileTransferItem QueueFileForPhone(string localPath)
    {
        var fi = new FileInfo(localPath);
        var item = new FileTransferItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Direction = "Sent",
            FileName = fi.Name,
            LocalPath = localPath,
            SizeBytes = fi.Length,
            Status = "Waiting for phone…",
            Timestamp = DateTime.Now
        };
        _outbox[item.Id] = item;
        _ = BroadcastEventAsync("file_ready", new { id = item.Id, name = item.FileName, size = item.SizeBytes });
        Log($"Queued file for phone: {item.FileName} ({item.SizeText})");
        return item;
    }

    public Task SendCameraCommandAsync(string action, string lens = "back")
        => SendEventAsync("camera_cmd", new { action, lens }, ActiveTargetDeviceId);

    public Task SendClipboardToPhoneAsync(string text)
        => SendEventAsync("clipboard", new { text }, null); // Clipboard syncs to all paired phones

    public Task SendNotificationReplyAsync(string notifId, string text)
    {
        Log($"Sending inline reply to notification");
        return SendEventAsync("notif_reply", new { id = notifId, text }, ActiveTargetDeviceId);
    }

    public Task SendSmsAsync(string address, string body)
    {
        Log($"Sending SMS to {address}");
        return SendEventAsync("sms_send", new { address, body }, ActiveTargetDeviceId);
    }

    public Task RequestSmsSyncAsync()
        => SendEventAsync("sms_sync", new { }, ActiveTargetDeviceId);

    public Task SendAudioCommandAsync(string action, string stream = "media", int level = -1, string key = "play_pause")
        => SendEventAsync("audio_cmd", new { action, stream, level, key }, ActiveTargetDeviceId);

    // Receives length-prefixed JPEG frames: [4-byte big-endian int len][JPEG bytes]
    private async Task HandleCameraUploadStreamAsync(NetworkStream stream, CancellationToken ct)
    {
        stream.ReadTimeout = 15000;
        var lenBuf = new byte[4];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int frames = 0;

        Log("Shared camera stream started");
        CameraStatusChanged?.Invoke(new CameraStatus { Active = true, Lens = "active" });
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, lenBuf, 4, ct)) break;
                int len = (lenBuf[0] << 24) | (lenBuf[1] << 16) | (lenBuf[2] << 8) | lenBuf[3];
                if (len <= 0 || len > 10 * 1024 * 1024) break;
                var frame = new byte[len];
                if (!await ReadExactAsync(stream, frame, len, ct)) break;

                lock (_jpegLock) _latestJpeg = frame;
                CameraFrameReceived?.Invoke(frame, 0, 0);
                _ = PushMjpegFrameAsync(frame);

                frames++;
                if (sw.ElapsedMilliseconds >= 1000)
                {
                    double fps = frames * 1000.0 / sw.ElapsedMilliseconds;
                    CameraStatusChanged?.Invoke(new CameraStatus { Active = true, Fps = Math.Round(fps, 1) });
                    frames = 0;
                    sw.Restart();
                }
            }
        }
        finally
        {
            CameraStatusChanged?.Invoke(new CameraStatus { Active = false });
            Log("Shared camera stream ended");
        }
        await WriteJsonAsync(stream, 200, new { ok = true });
    }

    // Localhost-only MJPEG output so OBS / VLC / browsers can consume the shared phone camera
    private async Task HandleVirtualCamClientAsync(TcpClient client, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        _mjpegTcpClients[id] = client;
        try
        {
            var stream = client.GetStream();
            var (_, _, _) = await ReadHttpHeaderAsync(stream, ct);
            var hdr = "HTTP/1.1 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
            while (!ct.IsCancellationRequested && client.Connected)
                await Task.Delay(1000, ct);
        }
        catch { }
        finally
        {
            _mjpegTcpClients.TryRemove(id, out _);
            try { client.Dispose(); } catch { }
        }
    }

    private Task PushMjpegFrameAsync(byte[] jpeg)
    {
        if (_mjpegTcpClients.IsEmpty) return Task.CompletedTask;
        var header = Encoding.ASCII.GetBytes($"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n");
        var tail = Encoding.ASCII.GetBytes("\r\n");
        var dead = new List<string>();
        foreach (var kv in _mjpegTcpClients)
        {
            try
            {
                var ns = kv.Value.GetStream();
                ns.Write(header);
                ns.Write(jpeg);
                ns.Write(tail);
            }
            catch { dead.Add(kv.Key); }
        }
        foreach (var d in dead)
        {
            if (_mjpegTcpClients.TryRemove(d, out var c))
                try { c.Dispose(); } catch { }
        }
        return Task.CompletedTask;
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(read, count - read), ct);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private async Task<long> CopyChunkedToStreamAsync(NetworkStream stream, Stream dest, string fileName, CancellationToken ct)
    {
        long total = 0;
        var line = new StringBuilder();
        var buf = new byte[64 * 1024];
        while (true)
        {
            line.Clear();
            var b = new byte[1];
            while (await stream.ReadAsync(b, ct) > 0)
            {
                if (b[0] == '\n') break;
                if (b[0] != '\r') line.Append((char)b[0]);
            }
            var hex = line.ToString().Split(';')[0].Trim();
            if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int chunkLen) || chunkLen == 0)
                break;
            int rem = chunkLen;
            while (rem > 0)
            {
                int n = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, rem)), ct);
                if (n <= 0) return total;
                await dest.WriteAsync(buf.AsMemory(0, n), ct);
                rem -= n;
                total += n;
            }
            // consume trailing CRLF
            await stream.ReadAsync(b, ct);
            await stream.ReadAsync(b, ct);
            TransferProgress?.Invoke(fileName, total, -1);
        }
        return total;
    }

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers)> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var ms = new MemoryStream();
        var b = new byte[1];
        int match = 0;
        while (ms.Length < 16384 && await stream.ReadAsync(b, ct) > 0)
        {
            ms.WriteByte(b[0]);
            if ((match == 0 || match == 2) && b[0] == '\r') match++;
            else if ((match == 1 || match == 3) && b[0] == '\n') match++;
            else match = b[0] == '\r' ? 1 : 0;
            if (match == 4) break;
        }
        var text = Encoding.ASCII.GetString(ms.ToArray());
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return ("", "", new Dictionary<string, string>());
        var reqParts = lines[0].Split(' ');
        if (reqParts.Length < 2) return ("", "", new Dictionary<string, string>());
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int idx = lines[i].IndexOf(':');
            if (idx > 0) headers[lines[i][..idx].Trim()] = lines[i][(idx + 1)..].Trim();
        }
        return (reqParts[0].ToUpperInvariant(), reqParts[1], headers);
    }

    private static (string Path, Dictionary<string, string> Query) SplitPathAndQuery(string raw)
    {
        var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int idx = raw.IndexOf('?');
        if (idx < 0) return (raw, q);
        var path = raw[..idx];
        foreach (var pair in raw[(idx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0) q[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            else q[Uri.UnescapeDataString(pair)] = "";
        }
        return (path, q);
    }

    private static async Task<byte[]> ReadBodyBytesAsync(NetworkStream stream, Dictionary<string, string> headers, CancellationToken ct)
    {
        if (!headers.TryGetValue("content-length", out var cl) || !int.TryParse(cl, out int len) || len <= 0)
            return Array.Empty<byte>();
        len = Math.Min(len, 16 * 1024 * 1024);
        var buf = new byte[len];
        int read = 0;
        while (read < len)
        {
            int n = await stream.ReadAsync(buf.AsMemory(read, len - read), ct);
            if (n <= 0) break;
            read += n;
        }
        return read == len ? buf : buf[..read];
    }

    private static Task WriteJsonAsync(NetworkStream stream, int code, object obj)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        return WriteResponseAsync(stream, code, code == 200 ? "OK" : code == 401 ? "Unauthorized" : "Not Found", "application/json; charset=utf-8", bytes);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int code, string reason, string contentType, byte[] body)
    {
        var hdr = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr));
        if (body.Length > 0) await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static string GetStr(JsonElement el, string prop, string fallback)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;

    private static int GetInt(JsonElement el, string prop, int fallback)
        => el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var iv) ? iv : fallback;

    private static string SanitizeFileName(string name)
    {
        name = Path.GetFileName(name);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "file.bin" : name;
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        int i = 1;
        string candidate;
        do { candidate = Path.Combine(dir, $"{stem} ({i++}){ext}"); } while (File.Exists(candidate));
        return candidate;
    }

    private void Log(string msg) => LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _camOutListener?.Stop(); } catch { }
        try { _udp?.Close(); } catch { }
        try { Remote.Dispose(); } catch { }
        foreach (var c in _mjpegTcpClients.Values) try { c.Dispose(); } catch { }
        _cts?.Dispose();
        _listener = null;
    }
}
