using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoopDPI.Core;

/// <summary>
/// Local cross-app handoff contract (PKG Viewer and other local apps -> PKG
/// Sender). Shared dir: %LOCALAPPDATA%\Loopayeh\Handoff\pkg-sender\
///
/// 1) Live IPC (app running): TCP 127.0.0.1:&lt;ephemeral&gt; advertised in
///    ipc.json as {"port":n,"token":"hex","pid":n}. One JSON line in, one
///    JSON line out ('\n' terminated):
///      req : {"token":"...","cmd":"ping"}
///      rep : {"ok":true,"app":"pkg-sender","version":"1.3.6"}
///      req : {"token":"...","cmd":"enqueue","paths":["C:\\a.pkg"]}
///      rep : {"ok":true,"queued":1,"skipped":0,"items":[{"path":...,"ok":true}]}
///      bad token -> {"ok":false,"error":"unauthorized"}
///    ("source" is an optional extra field used for the status line.)
///
/// 2) File inbox (app closed or running): inbox\&lt;name&gt;.json files dropped
///    atomically, one message per file:
///      {"v":1,"action":"enqueue","source":"pkg-viewer","path":"C:\\a.pkg","created":1700000000.0}
///    Invalid/unsupported messages are moved to inbox\rejected\.
/// This class holds the pure protocol/path/validation helpers only; the TCP
/// listener and the queue/UI wiring live in the desktop app.
/// </summary>
/// <summary>Contents of ipc.json: where the running instance listens and the token it expects.</summary>
public sealed class HandoffIpcInfo
{
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("pid")] public int Pid { get; set; }
}

/// <summary>One live IPC request line (token + cmd: "ping" or "enqueue").</summary>
public sealed class HandoffIpcRequest
{
    [JsonPropertyName("token")] public string? Token { get; set; }
    [JsonPropertyName("cmd")] public string? Cmd { get; set; }
    [JsonPropertyName("paths")] public List<string>? Paths { get; set; }
    /// <summary>Optional (not required by the wire protocol): display name of the sender app.</summary>
    [JsonPropertyName("source")] public string? Source { get; set; }
}

/// <summary>Per-file outcome inside an enqueue reply.</summary>
public sealed class HandoffItemResult
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

/// <summary>One live IPC reply line. Unused fields are omitted on the wire.</summary>
public sealed class HandoffIpcReply
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("queued")] public int? Queued { get; set; }
    [JsonPropertyName("skipped")] public int? Skipped { get; set; }
    [JsonPropertyName("items")] public List<HandoffItemResult>? Items { get; set; }
    [JsonPropertyName("app")] public string? App { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
}

/// <summary>One inbox message file ({"v":1,"action":"enqueue","source":...,"path":...,"created":...}).</summary>
public sealed class HandoffInboxMessage
{
    [JsonPropertyName("v")] public int V { get; set; }
    [JsonPropertyName("action")] public string? Action { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("created")] public double Created { get; set; }
}

public static class LocalHandoff
{
    public const string AppId = "pkg-sender";
    public const int InboxVersion = 1;
    public const int MaxLineBytes = 64 * 1024;
    public const int MaxPathsPerRequest = 256;
    public const int DefaultTimeoutMs = 1500;

    /// <summary>Extensions the Send queue accepts from external apps.</summary>
    public static readonly string[] SupportedExtensions = { ".pkg" };

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string SharedDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Loopayeh", "Handoff", AppId);

    public static string IpcFilePath => Path.Combine(SharedDir, "ipc.json");

    public static string InboxDir => Path.Combine(SharedDir, "inbox");

    public static string RejectedDir => Path.Combine(InboxDir, "rejected");

    // ── Path validation ──────────────────────────────────────────────────

    /// <summary>
    /// Validate a path handed over for queueing: must be an absolute path to
    /// an existing .pkg file. Returns the normalized absolute path and, on
    /// failure, a short reason safe to show to the calling app.
    /// </summary>
    public static bool ValidateEnqueuePath(string? raw, out string fullPath, out string error)
    {
        fullPath = "";
        error = "";
        string s = (raw ?? "").Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            s = s[1..^1].Trim();
        if (s.Length == 0)
        {
            error = "missing path";
            return false;
        }
        // Relative paths would resolve against whatever folder PkgSender.exe
        // happens to run in; handoff paths must always be absolute.
        if (!Path.IsPathFullyQualified(s))
        {
            error = "path must be absolute";
            return false;
        }
        try
        {
            fullPath = Path.GetFullPath(s);
        }
        catch
        {
            error = "invalid path";
            return false;
        }
        if (Directory.Exists(fullPath))
        {
            error = "not a file";
            return false;
        }
        if (!File.Exists(fullPath))
        {
            error = "file not found";
            return false;
        }
        string ext = Path.GetExtension(fullPath);
        if (!SupportedExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
        {
            error = "unsupported file type (expected .pkg)";
            return false;
        }
        return true;
    }

    // ── ipc.json ─────────────────────────────────────────────────────────

    public static string SerializeIpcInfo(HandoffIpcInfo info) => JsonSerializer.Serialize(info, Wire);

    public static HandoffIpcInfo? ParseIpcInfo(string? json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;
            var info = JsonSerializer.Deserialize<HandoffIpcInfo>(json, Wire);
            if (info == null || info.Port <= 0 || info.Port > 65535 || string.IsNullOrWhiteSpace(info.Token))
                return null;
            return info;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Read the ipc.json of a running instance (null when missing/unreadable).</summary>
    public static HandoffIpcInfo? ReadIpcInfo(string? ipcPath = null)
    {
        try
        {
            string path = ipcPath ?? IpcFilePath;
            if (!File.Exists(path))
                return null;
            return ParseIpcInfo(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Remove ipc.json on graceful exit, but only if it still holds our port+token.</summary>
    public static void RemoveIpcInfoIfOwned(int port, string token, string? ipcPath = null)
    {
        try
        {
            string path = ipcPath ?? IpcFilePath;
            if (!File.Exists(path))
                return;
            var info = ParseIpcInfo(File.ReadAllText(path));
            if (info == null || info.Port != port || !string.Equals(info.Token, token, StringComparison.Ordinal))
                return;
            File.Delete(path);
        }
        catch
        {
        }
    }

    // ── Live IPC lines ───────────────────────────────────────────────────

    public static HandoffIpcRequest? ParseIpcRequest(string? line)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(line))
                return null;
            return JsonSerializer.Deserialize<HandoffIpcRequest>(line, Wire);
        }
        catch
        {
            return null;
        }
    }

    public static string SerializeIpcRequest(HandoffIpcRequest request) => JsonSerializer.Serialize(request, Wire);

    public static HandoffIpcReply? ParseIpcReply(string? line)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(line))
                return null;
            return JsonSerializer.Deserialize<HandoffIpcReply>(line, Wire);
        }
        catch
        {
            return null;
        }
    }

    public static string SerializeIpcReply(HandoffIpcReply reply) => JsonSerializer.Serialize(reply, Wire);

    /// <summary>
    /// Build the reply for an enqueue request from per-item outcomes. ok is
    /// true only when at least one item was actually queued; queued/skipped
    /// always carry the real counts (items are included for per-file errors).
    /// </summary>
    public static HandoffIpcReply EnqueueReply(IReadOnlyList<HandoffItemResult> items)
    {
        int queued = 0;
        string? firstError = null;
        foreach (var it in items)
        {
            if (it.Ok)
                queued++;
            else if (firstError == null && !string.IsNullOrEmpty(it.Error))
                firstError = it.Error;
        }
        int skipped = items.Count - queued;
        return new HandoffIpcReply
        {
            Ok = queued > 0,
            Error = queued > 0 ? null : (firstError ?? (items.Count == 0 ? "missing paths" : "nothing queued")),
            Queued = queued,
            Skipped = skipped,
            Items = items.Count > 0 ? items.ToList() : null,
        };
    }

    // ── Sync client (CLI --enqueue and tests) ────────────────────────────

    /// <summary>
    /// Send one request line to the live listener on 127.0.0.1 and read one
    /// reply line back. Returns false on connect/send/read failure or timeout.
    /// </summary>
    public static bool TryIpcRoundTrip(int port, string requestLine, int timeoutMs, out string? replyLine)
    {
        replyLine = null;
        if (port <= 0 || port > 65535)
            return false;
        int ms = Math.Max(50, timeoutMs);
        try
        {
            using var client = new TcpClient();
            using (var cts = new System.Threading.CancellationTokenSource(ms))
                client.ConnectAsync(IPAddress.Loopback, port, cts.Token).AsTask().GetAwaiter().GetResult();
            client.NoDelay = true;
            using var stream = client.GetStream();
            stream.ReadTimeout = ms;
            stream.WriteTimeout = ms;
            byte[] req = Encoding.UTF8.GetBytes(OneLine(requestLine) + "\n");
            stream.Write(req, 0, req.Length);
            replyLine = ReadLineSync(stream, MaxLineBytes);
            return replyLine != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Hand an enqueue request to a running instance. Returns true when a
    /// live listener answered (reply holds the outcome: queued/skipped/items
    /// or a definite error); false when no usable listener was found (no or
    /// stale ipc.json, refused, timeout, non-handoff answer), meaning the
    /// caller should start the app normally.
    /// </summary>
    public static bool TrySendEnqueue(IReadOnlyList<string> paths, out HandoffIpcReply? reply,
        string? source = null, int timeoutMs = DefaultTimeoutMs, string? ipcPath = null)
    {
        reply = null;
        var info = ReadIpcInfo(ipcPath);
        if (info == null)
            return false;
        var request = new HandoffIpcRequest
        {
            Token = info.Token,
            Cmd = "enqueue",
            Paths = paths.ToList(),
            Source = source,
        };
        if (!TryIpcRoundTrip(info.Port, SerializeIpcRequest(request), timeoutMs, out string? line))
            return false;
        var parsed = ParseIpcReply(line);
        if (parsed == null)
            return false;
        // Token mismatch = stale ipc.json (port reused / another instance):
        // treat as "no listener" so the caller falls back to normal startup.
        if (!parsed.Ok && parsed.Error == "unauthorized")
            return false;
        // Not one of our replies (e.g. some unrelated local service answered).
        if (!parsed.Ok && string.IsNullOrEmpty(parsed.Error))
            return false;
        reply = parsed;
        return true;
    }

    private static string OneLine(string s) => s.Replace("\r", " ").Replace("\n", " ");

    private static string? ReadLineSync(Stream stream, int maxBytes)
    {
        var ms = new MemoryStream();
        var buf = new byte[1];
        while (ms.Length <= maxBytes)
        {
            int n;
            try
            {
                n = stream.Read(buf, 0, 1);
            }
            catch
            {
                return null;
            }
            if (n <= 0)
                break;
            if (buf[0] == (byte)'\n')
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).TrimEnd('\r');
            ms.WriteByte(buf[0]);
        }
        if (ms.Length == 0 || ms.Length > maxBytes)
            return null;
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).TrimEnd('\r');
    }

    // ── Inbox files ──────────────────────────────────────────────────────

    /// <summary>
    /// Parse + validate one inbox message. Only schema/version/action/path
    /// shape are checked here; file existence is checked when queueing.
    /// </summary>
    public static bool TryParseInboxMessage(string? json, out HandoffInboxMessage? message, out string error)
    {
        message = null;
        error = "";
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "empty message";
            return false;
        }
        HandoffInboxMessage? m;
        try
        {
            m = JsonSerializer.Deserialize<HandoffInboxMessage>(json, Wire);
        }
        catch
        {
            error = "invalid json";
            return false;
        }
        if (m == null)
        {
            error = "invalid json";
            return false;
        }
        if (m.V != InboxVersion)
        {
            error = "unsupported version";
            return false;
        }
        if (!string.Equals(m.Action, "enqueue", StringComparison.Ordinal))
        {
            error = "unsupported action";
            return false;
        }
        string path = (m.Path ?? "").Trim();
        if (path.Length == 0 || !Path.IsPathFullyQualified(path))
        {
            error = "path must be absolute";
            return false;
        }
        m.Path = path;
        message = m;
        return true;
    }

    /// <summary>
    /// Pending inbox messages (*.json, top level only, sorted by name).
    /// *.tmp / claimed files, the rejected subfolder and anything else are ignored.
    /// </summary>
    public static List<string> ListInboxFiles(string? inboxDir = null)
    {
        var list = new List<string>();
        try
        {
            string dir = inboxDir ?? InboxDir;
            if (!Directory.Exists(dir))
                return list;
            foreach (var f in Directory.GetFiles(dir))
            {
                if (Path.GetExtension(f).Equals(".json", StringComparison.OrdinalIgnoreCase))
                    list.Add(f);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
        }
        return list;
    }

    /// <summary>
    /// Atomically take ownership of an inbox message by renaming it to a
    /// *.tmp claim (invisible to ListInboxFiles), so two running instances
    /// never process the same message.
    /// </summary>
    public static bool TryClaimInboxFile(string file, out string claimedPath)
    {
        claimedPath = file + "." + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            if (!File.Exists(file))
                return false;
            File.Move(file, claimedPath);
            return true;
        }
        catch
        {
            claimedPath = "";
            return false;
        }
    }

    /// <summary>Move an invalid/unreadable/unsupported inbox message into inbox\rejected\.</summary>
    public static bool RejectInboxFile(string file, string? rejectedName = null, string? rejectedDir = null)
    {
        try
        {
            string dir = rejectedDir ?? RejectedDir;
            Directory.CreateDirectory(dir);
            string name = rejectedName ?? Path.GetFileName(file);
            File.Move(file, Path.Combine(dir, name), overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ── Atomic file write (ipc.json etc.) ────────────────────────────────

    /// <summary>Write via a same-folder temp file + replace so readers never see a partial file.</summary>
    public static void WriteAtomic(string path, string content)
    {
        string full = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(full) ?? ".";
        Directory.CreateDirectory(dir);
        string tmp = full + "." + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch
            {
            }
            throw;
        }
    }
}
