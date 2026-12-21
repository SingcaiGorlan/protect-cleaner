using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ProtectCleaner;

/// <summary>
/// Minimal HTTP/1.1 JSON API server (TCP based, no URL ACL / admin needed) that lets the
/// cross-platform Flutter clients (macOS / Linux / Android / HarmonyOS) drive a Windows host:
///   GET  /api/v1/ping
///   GET  /api/v1/status           (auth)
///   GET  /api/v1/scan             (auth)
///   POST /api/v1/clean            (auth) { "names": ["ACE-GAME"] } or { "high": true }
///   POST /api/v1/stop             (auth) { "name": "AliPaladin" }
///   GET  /api/v1/driver           (auth)
///   POST /api/v1/driver/install   (auth)
///   POST /api/v1/driver/uninstall (auth)
///   GET  /api/v1/update           (auth) -> latest available update info
/// Auth: header "X-PC-Token: &lt;token&gt;" or query "?token=&lt;token&gt;".
/// </summary>
public sealed class AgentServer
{
    private readonly int _port;
    private readonly string _bind;
    private readonly string _token;
    private readonly CancellationTokenSource _cts = new();
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly JsonSerializerOptions JsonIn = new() { PropertyNameCaseInsensitive = true };

    public AgentServer(int port, string bind, string token)
    {
        _port = port;
        _bind = bind;
        _token = token;
    }

    public async Task RunAsync()
    {
        var ip = IPAddress.Any;
        if (!string.Equals(_bind, "0.0.0.0", StringComparison.Ordinal))
            ip = IPAddress.TryParse(_bind, out var parsed) ? parsed : IPAddress.Loopback;

        var listener = new TcpListener(ip, _port);
        listener.Start();
        Console.WriteLine($"ProtectCleaner Agent 已启动: http://{(_bind == "0.0.0.0" ? "<本机IP>" : _bind)}:{_port}");
        Console.WriteLine($"Token: {_token}");
        Console.WriteLine("在跨平台客户端中填入上面的地址与 Token 即可远程扫描 / 清理本机（Windows）。");
        Console.WriteLine("按 Ctrl+C 停止。");

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _cts.Cancel(); };
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (Exception) { continue; }
                _ = Task.Run(() => HandleConnectionAsync(client));
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleConnectionAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 30000;
                await using var stream = client.GetStream();

                // ---- read request line + headers ----
                var buffer = new byte[8192];
                var sb = new StringBuilder();
                int headerEnd = -1;
                int read;
                while (headerEnd < 0 && (read = await stream.ReadAsync(buffer)) > 0)
                {
                    sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    headerEnd = sb.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (sb.Length > 65536) break;
                }
                if (headerEnd < 0) return;
                var head = sb.ToString(0, headerEnd);
                var rest = Encoding.UTF8.GetBytes(sb.ToString(headerEnd + 4, sb.Length - headerEnd - 4));
                var lines = head.Split("\r\n", StringSplitOptions.None);
                var reqLine = lines[0].Split(' ');
                if (reqLine.Length < 2) return;
                var method = reqLine[0].ToUpperInvariant();
                var target = reqLine[1];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    int c = line.IndexOf(':');
                    if (c > 0) headers[line[..c].Trim()] = line[(c + 1)..].Trim();
                }

                // ---- read body ----
                int contentLength = 0;
                if (headers.TryGetValue("Content-Length", out var cl)) int.TryParse(cl, out contentLength);
                var body = new byte[contentLength];
                int offset = 0;
                int already = Math.Min(rest.Length, contentLength);
                if (already > 0) { Buffer.BlockCopy(rest, 0, body, 0, already); offset = already; }
                while (offset < contentLength)
                {
                    int n = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset));
                    if (n <= 0) break;
                    offset += n;
                }
                var bodyText = Encoding.UTF8.GetString(body, 0, offset);

                // ---- route ----
                var path = target;
                string? queryToken = null;
                int q = target.IndexOf('?');
                if (q >= 0)
                {
                    path = target[..q];
                    foreach (var kv in target[(q + 1)..].Split('&'))
                    {
                        var p = kv.Split('=', 2);
                        if (p.Length == 2 && p[0].Equals("token", StringComparison.OrdinalIgnoreCase))
                            queryToken = Uri.UnescapeDataString(p[1]);
                    }
                }

                if (method == "OPTIONS")
                {
                    await WriteAsync(stream, 204, null);
                    return;
                }

                if (path == "/api/v1/ping")
                {
                    await WriteJsonAsync(stream, 200, new
                    {
                        ok = true,
                        name = "ProtectCleaner",
                        version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0",
                        api = 1,
                    });
                    return;
                }

                // everything else requires token
                var provided = headers.TryGetValue("X-PC-Token", out var h) ? h : queryToken;
                if (!string.Equals(provided, _token, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(stream, 401, new { ok = false, error = "unauthorized: 缺少或错误的 X-PC-Token" });
                    return;
                }

                switch ($"{method} {path}")
                {
                    case "GET /api/v1/status":
                    {
                        bool drv = DriverClient.IsAvailable(out uint ver);
                        await WriteJsonAsync(stream, 200, new
                        {
                            ok = true,
                            name = "ProtectCleaner Agent",
                            version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0",
                            machine = Environment.MachineName,
                            user = Environment.UserName,
                            os = RuntimeInformation.OSDescription,
                            arch = RuntimeInformation.OSArchitecture.ToString(),
                            driverAvailable = drv,
                            driverVersion = drv ? $"{(ver >> 16)}.{ver & 0xFFFF}" : null,
                            driverText = DriverClient.StatusText(),
                            feed = UpdateService.DefaultFeedUrl,
                        });
                        return;
                    }
                    case "GET /api/v1/scan":
                    {
                        var items = Scanner.Scan();
                        await WriteJsonAsync(stream, 200, new
                        {
                            ok = true,
                            count = items.Count,
                            items = items.Select(i => new
                            {
                                name = i.Name,
                                displayName = i.DisplayName,
                                kind = i.KindText,
                                state = i.State,
                                startMode = i.StartText,
                                risk = i.RiskText,
                                riskLevel = (int)i.Risk,
                                pid = i.Pid,
                                signer = i.Signer,
                                path = i.Path,
                                note = i.Note,
                            }),
                        });
                        return;
                    }
                    case "POST /api/v1/clean":
                    {
                        var req = string.IsNullOrWhiteSpace(bodyText)
                            ? new CleanRequest()
                            : JsonSerializer.Deserialize<CleanRequest>(bodyText, JsonIn) ?? new CleanRequest();
                        var scan = Scanner.Scan();
                        var targets = new List<ScanItem>();
                        if (req.High == true)
                            targets.AddRange(scan.Where(i => i.Risk == RiskLevel.High));
                        foreach (var name in req.Names ?? new List<string>())
                        {
                            var item = scan.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                            targets.Add(item ?? new ScanItem
                            {
                                Name = name, DisplayName = name, Kind = ItemKind.Service, Path = "",
                                Note = "未在扫描结果中找到，按服务名直接清理",
                            });
                        }
                        if (targets.Count == 0)
                        {
                            await WriteJsonAsync(stream, 400, new { ok = false, error = "未指定清理目标（names 或 high=true）" });
                            return;
                        }
                        bool useDriver = DriverClient.IsAvailable(out _);
                        var logs = new List<string>();
                        using var sub = EventBus.Default.Subscribe<LogMessage>(e => { lock (logs) logs.Add(e.Text); });
                        var results = new List<object>();
                        bool reboot = false;
                        for (int i = 0; i < targets.Count; i++)
                        {
                            var r = await Cleaner.CleanAsync(targets[i], useDriver, i + 1, targets.Count);
                            reboot |= r.RebootRequired;
                            results.Add(new { name = targets[i].Name, rebootRequired = r.RebootRequired, summary = r.Summary });
                        }
                        string[] logSnapshot;
                        lock (logs) logSnapshot = logs.ToArray();
                        await WriteJsonAsync(stream, 200, new { ok = true, rebootRequired = reboot, results, logs = logSnapshot });
                        return;
                    }
                    case "POST /api/v1/stop":
                    {
                        var req = JsonSerializer.Deserialize<StopRequest>(bodyText, JsonIn);
                        if (req is null || string.IsNullOrWhiteSpace(req.Name))
                        {
                            await WriteJsonAsync(stream, 400, new { ok = false, error = "缺少 name" });
                            return;
                        }
                        bool stopped = Native.StopService(req.Name, 4000);
                        bool disabled = Native.DisableService(req.Name);
                        await WriteJsonAsync(stream, 200, new { ok = true, name = req.Name, stopped, disabled });
                        return;
                    }
                    case "GET /api/v1/driver":
                    {
                        bool available = DriverClient.IsAvailable(out uint ver);
                        await WriteJsonAsync(stream, 200, new
                        {
                            ok = true,
                            available,
                            version = available ? $"{(ver >> 16)}.{ver & 0xFFFF}" : null,
                            serviceState = Native.GetServiceState(DriverClient.ServiceName),
                            text = DriverClient.StatusText(),
                        });
                        return;
                    }
                    case "POST /api/v1/driver/install":
                    {
                        var (ok, msg) = DriverClient.InstallAndLoad();
                        await WriteJsonAsync(stream, 200, new { ok, message = msg });
                        return;
                    }
                    case "POST /api/v1/driver/uninstall":
                    {
                        var (ok, msg) = DriverClient.UnloadAndRemove();
                        await WriteJsonAsync(stream, 200, new { ok, message = msg });
                        return;
                    }
                    case "GET /api/v1/update":
                    {
                        var settings = SettingsStore.Load();
                        var feed = settings.UpdateFeedUrl;
                        var channel = settings.UpdateChannel;
                        UpdateInfo? info = null;
                        await UpdateService.CheckAsync(feed, channel).ContinueWith(t => info = t.Result);
                        await WriteJsonAsync(stream, 200, new
                        {
                            ok = true,
                            current = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3),
                            channel,
                            hasUpdate = info is not null,
                            latest = info?.LatestVersion.ToString(3),
                            released = info?.Released,
                            notes = info?.Notes,
                            assets = info?.Manifest.Assets.Select(a => new { rid = a.Rid, file = a.File, url = a.Url, sha256 = a.Sha256, size = a.Size }),
                        });
                        return;
                    }
                    default:
                        await WriteJsonAsync(stream, 404, new { ok = false, error = "not found: " + path });
                        return;
                }
            }
            catch (Exception ex)
            {
                try
                {
                    await using var s = client.GetStream();
                    await WriteJsonAsync(s, 500, new { ok = false, error = ex.Message });
                }
                catch { }
            }
        }
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int status, object? payload)
    {
        var json = payload is null ? "" : JsonSerializer.Serialize(payload, JsonOut);
        await WriteAsync(stream, status, json);
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string? json)
    {
        var body = json is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(json);
        var reason = status switch
        {
            200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized",
            404 => "Not Found", 500 => "Internal Server Error", _ => "OK",
        };
        var head = new StringBuilder();
        head.Append($"HTTP/1.1 {status} {reason}\r\n");
        head.Append("Content-Type: application/json; charset=utf-8\r\n");
        head.Append($"Content-Length: {body.Length}\r\n");
        head.Append("Access-Control-Allow-Origin: *\r\n");
        head.Append("Access-Control-Allow-Headers: Content-Type, X-PC-Token\r\n");
        head.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
        head.Append("Connection: close\r\n\r\n");
        var headBytes = Encoding.UTF8.GetBytes(head.ToString());
        await stream.WriteAsync(headBytes);
        if (body.Length > 0) await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private sealed class CleanRequest
    {
        public List<string>? Names { get; set; }
        public bool? High { get; set; }
    }

    private sealed class StopRequest
    {
        public string? Name { get; set; }
    }
}
