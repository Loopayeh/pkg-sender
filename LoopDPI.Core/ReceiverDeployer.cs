using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LoopDPI.Core;

/// <summary>Result of one "send the receiver to the console" attempt.</summary>
public sealed record ReceiverDeployResult(bool Ok, string Route, string Message, bool AlreadyRunning = false);

/// <summary>
/// Sends the bundled pkg-receiver.elf to a jailbroken PS5 so users never have
/// to copy the ELF into a payload manager by hand:
///   1. Payload Manager / PLDMGR (itsPLK, HTTP :8084): upload + launch.
///      Older 0.5 takes GET /loadpayload, 0.6 needs POST plus the
///      X-PLDMGR-Request: 1 marker (older builds just ignore the header).
///   2. elfldr (raw TCP :9021): stream the ELF; errors come back as
///      "[elfldr.elf] ..." text, a quiet close means it spawned.
/// After either route it waits for the receiver to answer on :12800.
/// </summary>
public static class ReceiverDeployer
{
    public const int PldmgrPort = 8084;
    public const int ElfldrPort = 9021;
    public const int ReceiverPort = 12800;
    public const string ElfFileName = "pkg-receiver.elf";

    // Logical name of the ELF embedded into LoopDPI.Core.dll (see csproj).
    private const string ElfResourceName = "PkgSender.pkg-receiver.elf";
    private const string PldmgrHeader = "X-PLDMGR-Request";

    private readonly record struct Attempt(bool Available, bool Ok, string Message);

    /// <summary>True when the bytes start with the ELF magic.</summary>
    public static bool LooksLikeElf(byte[]? bytes) =>
        bytes is { Length: > 64 } &&
        bytes[0] == 0x7F && bytes[1] == (byte)'E' && bytes[2] == (byte)'L' && bytes[3] == (byte)'F';

    /// <summary>
    /// The receiver ELF shipped with this build: the copy embedded in
    /// LoopDPI.Core first (always matches the app), then a pkg-receiver.elf
    /// next to the app / in the repo payload folder for dev runs.
    /// </summary>
    public static byte[]? LoadElf()
    {
        try
        {
            using var s = typeof(ReceiverDeployer).Assembly.GetManifestResourceStream(ElfResourceName);
            if (s != null)
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                byte[] embedded = ms.ToArray();
                if (LooksLikeElf(embedded))
                    return embedded;
            }
        }
        catch
        {
        }

        string? path = FindElfFile();
        if (path != null)
        {
            try
            {
                byte[] file = File.ReadAllBytes(path);
                if (LooksLikeElf(file))
                    return file;
            }
            catch
            {
            }
        }
        return null;
    }

    /// <summary>Where a loose pkg-receiver.elf was found (null when only the embedded copy exists).</summary>
    public static string? FindElfFile()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            DirectoryInfo? dir;
            try { dir = new DirectoryInfo(start); } catch { continue; }
            for (int depth = 0; dir != null && depth < 6; depth++, dir = dir.Parent)
            {
                string direct = Path.Combine(dir.FullName, ElfFileName);
                if (seen.Add(direct) && File.Exists(direct))
                    return direct;
                string inRepo = Path.Combine(dir.FullName, "payload", ElfFileName);
                if (seen.Add(inRepo) && File.Exists(inRepo))
                    return inRepo;
            }
        }
        return null;
    }

    /// <summary>
    /// Upload and launch the receiver on the console at <paramref name="psIp"/>.
    /// Ports and timeouts are parameters so tests can point at loopback mocks.
    /// </summary>
    public static async Task<ReceiverDeployResult> SendAsync(
        string psIp,
        byte[]? elf,
        Action<string>? progress = null,
        int pldmgrPort = PldmgrPort,
        int elfldrPort = ElfldrPort,
        int receiverPort = ReceiverPort,
        int waitSeconds = 15,
        bool skipOnlineCheck = false,
        CancellationToken ct = default)
    {
        psIp = (psIp ?? "").Trim();
        if (psIp.Length == 0)
            return new ReceiverDeployResult(false, "none", "Type the console IP first, then press Send receiver.");
        if (!LooksLikeElf(elf))
            return new ReceiverDeployResult(false, "none", "pkg-receiver.elf is missing or not a valid ELF — reinstall PKG Sender.");

        if (!skipOnlineCheck && await IsReceiverUpAsync(psIp, receiverPort, 1000, ct).ConfigureAwait(false))
            return new ReceiverDeployResult(true, "receiver", $"Receiver is already running at {psIp}:{receiverPort}.", AlreadyRunning: true);

        var notes = new List<string>();

        // 1) Payload Manager (PLDMGR) over HTTP.
        progress?.Invoke($"Checking Payload Manager at {psIp}:{pldmgrPort}…");
        Attempt pm = await TryPldmgrAsync(psIp, pldmgrPort, elf!, progress, ct).ConfigureAwait(false);
        if (pm.Available && pm.Ok)
        {
            progress?.Invoke($"Payload Manager started pkg-receiver.elf — waiting for :{receiverPort}…");
            if (await WaitReceiverUpAsync(psIp, receiverPort, waitSeconds, ct).ConfigureAwait(false))
                return new ReceiverDeployResult(true, "pldmgr", $"Receiver sent via Payload Manager — online at {psIp}:{receiverPort}.");
            return new ReceiverDeployResult(false, "pldmgr",
                $"Payload Manager accepted and launched pkg-receiver.elf, but nothing answered on :{receiverPort} within {waitSeconds}s. Check the console screen — the payload may have failed to start.");
        }
        if (pm.Available && pm.Message.Length > 0)
            notes.Add("Payload Manager " + pm.Message);
        else if (!pm.Available && pm.Message.Length > 0)
            notes.Add(pm.Message);

        // 2) elfldr over raw TCP.
        progress?.Invoke($"Trying elfldr at {psIp}:{elfldrPort}…");
        Attempt el = await TryElfldrAsync(psIp, elfldrPort, elf!, progress, ct).ConfigureAwait(false);
        if (el.Available && el.Ok)
        {
            progress?.Invoke($"elfldr started pkg-receiver.elf — waiting for :{receiverPort}…");
            if (await WaitReceiverUpAsync(psIp, receiverPort, waitSeconds, ct).ConfigureAwait(false))
                return new ReceiverDeployResult(true, "elfldr", $"Receiver sent via elfldr — online at {psIp}:{receiverPort}.");
            return new ReceiverDeployResult(false, "elfldr",
                $"elfldr accepted pkg-receiver.elf, but nothing answered on :{receiverPort} within {waitSeconds}s. Check the console screen — the payload may have failed to start.");
        }
        if (el.Available && el.Message.Length > 0)
            notes.Add("elfldr: " + el.Message);

        string why = notes.Count > 0
            ? string.Join("; ", notes)
            : $"nothing answered on :{pldmgrPort} (Payload Manager) or :{elfldrPort} (elfldr)";
        return new ReceiverDeployResult(false, "none",
            $"Couldn't send receiver — {why}. Start Payload Manager or elfldr on the console, then retry.");
    }

    /// <summary>
    /// Best-first console candidates from a LAN loader sweep: an already-running
    /// receiver wins (nothing to send), then Payload Manager (:8084), then elfldr (:9021).
    /// Hosts in <paramref name="excludeIps"/> are dropped (e.g. an IP that just failed).
    /// </summary>
    public static List<LoaderFound> RankCandidates(IEnumerable<LoaderFound> found, ISet<string>? excludeIps = null)
    {
        return found
            .Where(h => excludeIps == null || !excludeIps.Contains(h.Ip))
            .OrderByDescending(h => h.Receiver)
            .ThenByDescending(h => h.Pldmgr)
            .ThenByDescending(h => h.Elfldr)
            .ThenBy(h => h.Ip, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Sweep the LAN for loader/receiver hosts and return the ranked candidates.</summary>
    public static async Task<List<LoaderFound>> DiscoverConsolesAsync(
        IEnumerable<LanNetwork> nets,
        Action<string>? progress = null,
        ISet<string>? excludeIps = null,
        CancellationToken ct = default)
    {
        var found = await NetDiscovery.FindLoadersAsync(nets, progress, 300, NetDiscovery.MaxHostsPerNic, ct).ConfigureAwait(false);
        return RankCandidates(found, excludeIps);
    }

    /// <summary>True when a pkg-receiver answers on the console at ip:port.</summary>
    public static async Task<bool> IsReceiverUpAsync(string ip, int port = ReceiverPort, int timeoutMs = 1000, CancellationToken ct = default)
    {
        using var http = NewHttp();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            // Same open probe ConsoleClient.IsOnlineAsync uses: GET /api answers
            // {"status":"fail","error":"Unsupported method..."} on the receiver.
            string body = await http.GetStringAsync($"http://{ip}:{port}/api", cts.Token).ConfigureAwait(false);
            return body.Contains("Unsupported method") && body.Contains("fail");
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> WaitReceiverUpAsync(string ip, int port, int seconds, CancellationToken ct)
    {
        if (seconds <= 0)
            return false;
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            if (await IsReceiverUpAsync(ip, port, 900, ct).ConfigureAwait(false))
                return true;
            if (DateTime.UtcNow >= deadline)
                return false;
            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
    }

    private static HttpClient NewHttp() =>
        new(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>One PLDMGR request. Every call carries its request marker (required since 0.6.0).</summary>
    private static async Task<(int Status, string Body)> PldmgrRequestAsync(
        HttpClient http, string method, string url, byte[]? body, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        using var req = new HttpRequestMessage(new HttpMethod(method), url);
        req.Headers.TryAddWithoutValidation(PldmgrHeader, "1");
        if (body != null)
        {
            req.Content = new ByteArrayContent(body);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }
        else if (method == "POST")
        {
            req.Content = new ByteArrayContent(Array.Empty<byte>());
        }
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        return ((int)resp.StatusCode, text ?? "");
    }

    private static async Task<Attempt> TryPldmgrAsync(
        string ip, int port, byte[] elf, Action<string>? progress, CancellationToken ct)
    {
        string baseUrl = $"http://{ip}:{port}";
        using var http = NewHttp();

        // Presence probe: PLDMGR answers GET /version with its version string.
        try
        {
            var (st, _) = await PldmgrRequestAsync(http, "GET", baseUrl + "/version", null, 2500, ct).ConfigureAwait(false);
            if (st < 200 || st >= 300)
                return new Attempt(false, false, $"port {port} answered HTTP {st} (not Payload Manager)");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Attempt(false, false, "");
        }
        catch (Exception)
        {
            return new Attempt(false, false, "");
        }

        // Uploads land in a folder named after the file stem. Refuse if Payload
        // Manager would put ours into a folder that is clearly someone else's.
        try
        {
            var (st, body) = await PldmgrRequestAsync(http, "GET",
                baseUrl + "/manage:check?filename=" + ElfFileName, null, 3000, ct).ConfigureAwait(false);
            if (st >= 200 && st < 300)
            {
                string? folder = FolderNameFromCheck(body);
                if (!string.IsNullOrEmpty(folder) && !string.Equals(folder, "pkg-receiver", StringComparison.OrdinalIgnoreCase))
                    return new Attempt(true, false,
                        $"would store it in folder \"{folder}\" instead of its own \"pkg-receiver\" — refusing to overwrite that folder");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
        }

        progress?.Invoke($"Uploading pkg-receiver.elf to Payload Manager {ip}:{port}…");
        try
        {
            // mode=replace: PLDMGR 0.6 defaults to "new" and rejects a filename
            // that is already stored (e.g. an older pkg-receiver.elf the user
            // uploaded before) with HTTP 500. 0.5 ignores the extra parameter.
            var (st, body) = await PldmgrRequestAsync(http, "POST",
                baseUrl + "/manage:upload?filename=" + ElfFileName + "&mode=replace", elf, 60000, ct).ConfigureAwait(false);
            if (st < 200 || st >= 300)
                return new Attempt(true, false, $"refused the upload (HTTP {st}{(body.Length > 0 ? ": " + Short(body) : "")})");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Attempt(true, false, "upload timed out");
        }
        catch (Exception ex)
        {
            return new Attempt(true, false, "upload failed: " + Short(ex.Message));
        }

        // 0.6 lists "items" with absolute paths, 0.5 lists "payloads".
        string? stored = null;
        try
        {
            var (st, body) = await PldmgrRequestAsync(http, "GET", baseUrl + "/list_payloads", null, 4000, ct).ConfigureAwait(false);
            if (st >= 200 && st < 300)
                stored = StoredReceiverPath(body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
        }

        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(stored))
            candidates.Add(stored);
        candidates.Add("local/pkg-receiver"); // 0.6 slot key
        candidates.Add(ElfFileName);          // 0.5 file name

        string lastErr = "no launch reply";
        foreach (string cand in candidates)
        {
            try
            {
                var (st, body) = await PldmgrRequestAsync(http, "POST",
                    baseUrl + "/loadpayload:" + EncodePath(cand), null, 20000, ct).ConfigureAwait(false);
                if (st >= 200 && st < 300)
                    return new Attempt(true, true, "");
                lastErr = $"launch HTTP {st}{(body.Length > 0 ? " " + Short(body) : "")}";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastErr = "launch timed out";
            }
            catch (Exception ex)
            {
                lastErr = "launch failed: " + Short(ex.Message);
            }
        }
        return new Attempt(true, false, $"uploaded it, but the launch failed ({lastErr})");
    }

    private static async Task<Attempt> TryElfldrAsync(
        string ip, int port, byte[] elf, Action<string>? progress, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        try
        {
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connCts.CancelAfter(2500);
            await tcp.ConnectAsync(ip, port, connCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Attempt(false, false, "");
        }
        catch (Exception)
        {
            return new Attempt(false, false, "");
        }

        progress?.Invoke($"Sending pkg-receiver.elf to elfldr {ip}:{port}…");
        NetworkStream ns = tcp.GetStream();
        try
        {
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sendCts.CancelAfter(15000);
            await ns.WriteAsync(elf.AsMemory(), sendCts.Token).ConfigureAwait(false);
            await ns.FlushAsync(sendCts.Token).ConfigureAwait(false);
            try { tcp.Client.Shutdown(SocketShutdown.Send); } catch { }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Attempt(true, false, "sending timed out");
        }
        catch (Exception ex)
        {
            return new Attempt(true, false, "send failed: " + Short(ex.Message));
        }

        // elfldr only writes back errors, prefixed "[elfldr.elf]". A quiet
        // timeout/close means it accepted the ELF and spawned it.
        string reply = "";
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(1200);
            byte[] buf = new byte[512];
            using var ms = new MemoryStream();
            while (ms.Length < 2048)
            {
                int n = await ns.ReadAsync(buf.AsMemory(), readCts.Token).ConfigureAwait(false);
                if (n <= 0)
                    break;
                ms.Write(buf, 0, n);
            }
            reply = Encoding.UTF8.GetString(ms.ToArray()).Trim('\0', '\r', '\n', ' ');
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
        }

        if (reply.Contains("[elfldr.elf]", StringComparison.OrdinalIgnoreCase))
            return new Attempt(true, false, Short(reply));
        return new Attempt(true, true, "");
    }

    private static string? FolderNameFromCheck(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("folder_name", out var f) &&
                f.ValueKind == JsonValueKind.String)
                return f.GetString();
        }
        catch
        {
        }
        return null;
    }

    /// <summary>Absolute /data/pldmgr/... path of pkg-receiver.elf from /list_payloads (0.6 items or 0.5 payloads).</summary>
    private static string? StoredReceiverPath(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string suffix = "/" + ElfFileName;
            string? best = null;
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in items.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object)
                        continue;
                    string path = Str(it, "path");
                    if (!path.StartsWith("/data/pldmgr/", StringComparison.OrdinalIgnoreCase) ||
                        !path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string slot = Str(it, "slot");
                    string kind = Str(it, "kind");
                    bool isLocal = slot.StartsWith("local/", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(kind, "local", StringComparison.OrdinalIgnoreCase) ||
                                   path.Contains("/local/", StringComparison.OrdinalIgnoreCase);
                    if (isLocal)
                        return path;
                    best ??= path;
                }
            }
            if (best == null && root.TryGetProperty("payloads", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in arr.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.String)
                        continue;
                    string path = p.GetString() ?? "";
                    if (!path.StartsWith("/data/pldmgr/", StringComparison.OrdinalIgnoreCase) ||
                        !path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (path.Contains("/local/", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("/pkg-receiver/", StringComparison.OrdinalIgnoreCase))
                        return path;
                    best ??= path;
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>Escape each path segment but keep the slashes (what /loadpayload: expects).</summary>
    private static string EncodePath(string path) =>
        string.Join("/", path.Split('/').Select(Uri.EscapeDataString));

    private static string Short(string s)
    {
        s = (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= 120 ? s : s[..120] + "…";
    }
}
