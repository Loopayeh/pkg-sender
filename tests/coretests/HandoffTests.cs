using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using LoopDPI.Core;
using Xunit;

namespace LoopDPI.Core.Tests;

public class HandoffTests : IDisposable
{
    private readonly string _dir;

    public HandoffTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "pkgsender-handoff-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
        }
    }

    private string Touch(string relative, string content = "")
    {
        string p = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    private static string InboxJson(int v, string action, string? path, string? source = "pkg-viewer") =>
        "{\"v\":" + v + ",\"action\":" + JsonSerializer.Serialize(action) +
        ",\"source\":" + JsonSerializer.Serialize(source) +
        ",\"path\":" + JsonSerializer.Serialize(path) +
        ",\"created\":1700000000.5}";

    // ── Path validation ──────────────────────────────────────────────────

    [Fact]
    public void ValidateEnqueuePath_AcceptsAbsoluteExistingPkg()
    {
        string p = Touch("game.pkg");
        Assert.True(LocalHandoff.ValidateEnqueuePath(p, out string full, out string err));
        Assert.Equal(Path.GetFullPath(p), full);
        Assert.Equal("", err);
        // Quotes + surrounding spaces are tolerated.
        Assert.True(LocalHandoff.ValidateEnqueuePath("  \"" + p + "\"  ", out full, out _));
        Assert.Equal(Path.GetFullPath(p), full);
        // Extension check is case-insensitive.
        Assert.True(LocalHandoff.ValidateEnqueuePath(Touch("GAME2.PKG"), out _, out _));
    }

    [Fact]
    public void ValidateEnqueuePath_RejectsMissingRelativeFoldersAndOtherTypes()
    {
        string txt = Touch("notes.txt");
        string missing = Path.Combine(_dir, "nope.pkg");
        Assert.False(LocalHandoff.ValidateEnqueuePath(null, out _, out string e1));
        Assert.Equal("missing path", e1);
        Assert.False(LocalHandoff.ValidateEnqueuePath("   ", out _, out _));
        Assert.False(LocalHandoff.ValidateEnqueuePath("game.pkg", out _, out string e2));
        Assert.Equal("path must be absolute", e2);
        Assert.False(LocalHandoff.ValidateEnqueuePath(missing, out _, out string e3));
        Assert.Equal("file not found", e3);
        Directory.CreateDirectory(Path.Combine(_dir, "folder.pkg"));
        Assert.False(LocalHandoff.ValidateEnqueuePath(Path.Combine(_dir, "folder.pkg"), out _, out string e4));
        Assert.Equal("not a file", e4);
        Assert.False(LocalHandoff.ValidateEnqueuePath(txt, out _, out string e5));
        Assert.StartsWith("unsupported file type", e5);
    }

    // ── Inbox messages ───────────────────────────────────────────────────

    [Fact]
    public void TryParseInboxMessage_AcceptsSpecMessage()
    {
        string pkg = Path.Combine(_dir, "a.pkg");
        string json = InboxJson(1, "enqueue", pkg);
        Assert.True(LocalHandoff.TryParseInboxMessage(json, out var msg, out string err));
        Assert.NotNull(msg);
        Assert.Equal("pkg-viewer", msg!.Source);
        Assert.Equal(pkg, msg.Path);
        Assert.Equal(1, msg.V);
        Assert.Equal(1700000000.5, msg.Created);
        Assert.Equal("", err);
    }

    [Fact]
    public void TryParseInboxMessage_RejectsBadMessages()
    {
        Assert.False(LocalHandoff.TryParseInboxMessage("", out _, out string e1));
        Assert.Equal("empty message", e1);
        Assert.False(LocalHandoff.TryParseInboxMessage("not json", out _, out string e2));
        Assert.Equal("invalid json", e2);
        Assert.False(LocalHandoff.TryParseInboxMessage("[]", out _, out string e3));
        Assert.Equal("invalid json", e3);
        Assert.False(LocalHandoff.TryParseInboxMessage("null", out _, out string e4));
        Assert.Equal("invalid json", e4);
        string pkg = Path.Combine(_dir, "a.pkg");
        Assert.False(LocalHandoff.TryParseInboxMessage(InboxJson(2, "enqueue", pkg), out _, out string e5));
        Assert.Equal("unsupported version", e5);
        Assert.False(LocalHandoff.TryParseInboxMessage(InboxJson(0, "enqueue", pkg), out _, out _));
        Assert.False(LocalHandoff.TryParseInboxMessage(InboxJson(1, "copy", pkg), out _, out string e6));
        Assert.Equal("unsupported action", e6);
        Assert.False(LocalHandoff.TryParseInboxMessage(InboxJson(1, "enqueue", "a.pkg"), out _, out string e7));
        Assert.Equal("path must be absolute", e7);
        Assert.False(LocalHandoff.TryParseInboxMessage(InboxJson(1, "enqueue", null), out _, out _));
        Assert.False(LocalHandoff.TryParseInboxMessage(InboxJson(1, "enqueue", "  "), out _, out _));
    }

    [Fact]
    public void ListInboxFiles_OnlyTopLevelJson_Sorted_IgnoresTmpAndRejected()
    {
        string inbox = Path.Combine(_dir, "inbox");
        Directory.CreateDirectory(inbox);
        File.WriteAllText(Path.Combine(inbox, "b.json"), "{}");
        File.WriteAllText(Path.Combine(inbox, "a.JSON"), "{}");
        File.WriteAllText(Path.Combine(inbox, "c.json.tmp"), "{}");
        File.WriteAllText(Path.Combine(inbox, "d.tmp"), "{}");
        File.WriteAllText(Path.Combine(inbox, "e.claim"), "{}");
        Directory.CreateDirectory(Path.Combine(inbox, "rejected"));
        File.WriteAllText(Path.Combine(inbox, "rejected", "x.json"), "{}");
        Directory.CreateDirectory(Path.Combine(inbox, "sub.json"));
        var files = LocalHandoff.ListInboxFiles(inbox);
        Assert.Equal(new[] { Path.Combine(inbox, "a.JSON"), Path.Combine(inbox, "b.json") }, files);
        Assert.Empty(LocalHandoff.ListInboxFiles(Path.Combine(_dir, "missing")));
    }

    [Fact]
    public void ClaimAndReject_MoveInboxFilesOutOfThePendingSet()
    {
        string inbox = Path.Combine(_dir, "inbox");
        Directory.CreateDirectory(inbox);
        string f = Path.Combine(inbox, "m.json");
        File.WriteAllText(f, "{}");
        Assert.True(LocalHandoff.TryClaimInboxFile(f, out string claimed));
        Assert.False(File.Exists(f));
        Assert.EndsWith(".tmp", claimed);
        Assert.Empty(LocalHandoff.ListInboxFiles(inbox));
        // A message can only be claimed once.
        Assert.False(LocalHandoff.TryClaimInboxFile(f, out _));
        string rejectedDir = Path.Combine(inbox, "rejected");
        Assert.True(LocalHandoff.RejectInboxFile(claimed, "m.json", rejectedDir));
        Assert.True(File.Exists(Path.Combine(rejectedDir, "m.json")));
        Assert.False(File.Exists(claimed));
        // Rejecting a second bad message with the same name overwrites, never loops.
        string f2 = Path.Combine(inbox, "m.json");
        File.WriteAllText(f2, "{}");
        Assert.True(LocalHandoff.TryClaimInboxFile(f2, out string claimed2));
        Assert.True(LocalHandoff.RejectInboxFile(claimed2, "m.json", rejectedDir));
        Assert.Single(Directory.GetFiles(rejectedDir));
    }

    // ── Live IPC wire format ─────────────────────────────────────────────

    [Fact]
    public void IpcRequest_ParseAndSerialize_RoundTrip()
    {
        var req = LocalHandoff.ParseIpcRequest(
            "{\"token\":\"abc123\",\"cmd\":\"enqueue\",\"paths\":[\"C:\\\\a.pkg\",\"C:\\\\b.pkg\"]}");
        Assert.NotNull(req);
        Assert.Equal("abc123", req!.Token);
        Assert.Equal("enqueue", req.Cmd);
        Assert.Equal(new[] { "C:\\a.pkg", "C:\\b.pkg" }, req.Paths);
        string line = LocalHandoff.SerializeIpcRequest(req);
        Assert.DoesNotContain("\n", line);
        var again = LocalHandoff.ParseIpcRequest(line);
        Assert.Equal("abc123", again!.Token);
        Assert.Equal(req.Paths, again.Paths);
        Assert.Null(LocalHandoff.ParseIpcRequest("garbage"));
        Assert.Null(LocalHandoff.ParseIpcRequest(""));
        Assert.Null(LocalHandoff.ParseIpcRequest("null"));
    }

    [Fact]
    public void Replies_SerializeAsSpecified()
    {
        string ping = LocalHandoff.SerializeIpcReply(new HandoffIpcReply { Ok = true, App = "pkg-sender", Version = "1.3.6" });
        Assert.Equal("{\"ok\":true,\"app\":\"pkg-sender\",\"version\":\"1.3.6\"}", ping);
        string unauth = LocalHandoff.SerializeIpcReply(new HandoffIpcReply { Ok = false, Error = "unauthorized" });
        Assert.Equal("{\"ok\":false,\"error\":\"unauthorized\"}", unauth);
        var parsed = LocalHandoff.ParseIpcReply(ping);
        Assert.True(parsed!.Ok);
        Assert.Equal("pkg-sender", parsed.App);
        Assert.Equal("1.3.6", parsed.Version);
        Assert.Null(LocalHandoff.ParseIpcReply("HTTP/1.1 200 OK"));
    }

    [Fact]
    public void EnqueueReply_CountsAndOk()
    {
        var ok = LocalHandoff.EnqueueReply(new List<HandoffItemResult>
        {
            new() { Path = "a.pkg", Ok = true },
            new() { Path = "b.pkg", Ok = false, Error = "file not found" },
        });
        Assert.True(ok.Ok);
        Assert.Equal(1, ok.Queued);
        Assert.Equal(1, ok.Skipped);
        Assert.Null(ok.Error);
        Assert.Equal(2, ok.Items!.Count);

        var none = LocalHandoff.EnqueueReply(new List<HandoffItemResult>
        {
            new() { Path = "b.pkg", Ok = false, Error = "file not found" },
        });
        Assert.False(none.Ok);
        Assert.Equal(0, none.Queued);
        Assert.Equal(1, none.Skipped);
        Assert.Equal("file not found", none.Error);

        var empty = LocalHandoff.EnqueueReply(Array.Empty<HandoffItemResult>());
        Assert.False(empty.Ok);
        Assert.Equal("missing paths", empty.Error);
    }

    // ── ipc.json ─────────────────────────────────────────────────────────

    [Fact]
    public void IpcInfo_WriteReadAndOwnedRemoval()
    {
        string ipc = Path.Combine(_dir, "shared", "ipc.json");
        LocalHandoff.WriteAtomic(ipc, LocalHandoff.SerializeIpcInfo(new HandoffIpcInfo { Port = 45678, Token = "deadbeef", Pid = 1234 }));
        var info = LocalHandoff.ReadIpcInfo(ipc);
        Assert.NotNull(info);
        Assert.Equal(45678, info!.Port);
        Assert.Equal("deadbeef", info.Token);
        Assert.Equal(1234, info.Pid);
        Assert.Equal(new[] { ipc }, Directory.GetFiles(Path.GetDirectoryName(ipc)!)); // no temp leftover
        // Someone else's port/token: the file must stay.
        LocalHandoff.RemoveIpcInfoIfOwned(45679, "deadbeef", ipc);
        Assert.True(File.Exists(ipc));
        LocalHandoff.RemoveIpcInfoIfOwned(45678, "other", ipc);
        Assert.True(File.Exists(ipc));
        // Our own port+token: removed.
        LocalHandoff.RemoveIpcInfoIfOwned(45678, "deadbeef", ipc);
        Assert.False(File.Exists(ipc));
        // Overwriting an existing ipc.json is atomic and leaves no temp file.
        LocalHandoff.WriteAtomic(ipc, LocalHandoff.SerializeIpcInfo(new HandoffIpcInfo { Port = 1, Token = "t1", Pid = 1 }));
        LocalHandoff.WriteAtomic(ipc, LocalHandoff.SerializeIpcInfo(new HandoffIpcInfo { Port = 2, Token = "t2", Pid = 2 }));
        Assert.Equal(2, LocalHandoff.ReadIpcInfo(ipc)!.Port);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ipc)!));
        // Invalid shapes read as null (stale/corrupt files are the client's problem).
        File.WriteAllText(ipc, "{\"port\":0,\"token\":\"x\"}");
        Assert.Null(LocalHandoff.ReadIpcInfo(ipc));
        File.WriteAllText(ipc, "{\"port\":70000,\"token\":\"x\"}");
        Assert.Null(LocalHandoff.ReadIpcInfo(ipc));
        File.WriteAllText(ipc, "{\"port\":1234,\"token\":\"\"}");
        Assert.Null(LocalHandoff.ReadIpcInfo(ipc));
        File.WriteAllText(ipc, "garbage");
        Assert.Null(LocalHandoff.ReadIpcInfo(ipc));
        Assert.Null(LocalHandoff.ReadIpcInfo(Path.Combine(_dir, "missing.json")));
    }

    // ── Loopback client ──────────────────────────────────────────────────

    private static async Task<string> ServeOneReply(TcpListener listener, string replyLine)
    {
        using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var stream = client.GetStream();
        var buf = new byte[4096];
        var sb = new StringBuilder();
        while (!sb.ToString().Contains('\n'))
        {
            int n = await stream.ReadAsync(buf);
            if (n <= 0)
                break;
            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        byte[] rep = Encoding.UTF8.GetBytes(replyLine + "\n");
        await stream.WriteAsync(rep);
        return sb.ToString();
    }

    [Fact]
    public async Task TrySendEnqueue_TalksToLoopbackListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(() => ServeOneReply(listener, "{\"ok\":true,\"queued\":1,\"skipped\":0}"));
        string ipc = Path.Combine(_dir, "ipc.json");
        LocalHandoff.WriteAtomic(ipc, LocalHandoff.SerializeIpcInfo(new HandoffIpcInfo { Port = port, Token = "tok", Pid = 1 }));
        string pkg = Touch("q.pkg");
        try
        {
            bool handled = LocalHandoff.TrySendEnqueue(new[] { pkg }, out var reply, source: "unit-test", ipcPath: ipc);
            string seen = await server;
            Assert.True(handled);
            Assert.NotNull(reply);
            Assert.True(reply!.Ok);
            Assert.Equal(1, reply.Queued);
            Assert.Equal(0, reply.Skipped);
            Assert.EndsWith("\n", seen);
            var req = LocalHandoff.ParseIpcRequest(seen.Trim());
            Assert.NotNull(req);
            Assert.Equal("tok", req!.Token);
            Assert.Equal("enqueue", req.Cmd);
            Assert.Equal(new[] { pkg }, req.Paths);
            Assert.Equal("unit-test", req.Source);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task TrySendEnqueue_UnauthorizedReplyMeansStaleIpcFile()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(() => ServeOneReply(listener, "{\"ok\":false,\"error\":\"unauthorized\"}"));
        string ipc = Path.Combine(_dir, "ipc.json");
        LocalHandoff.WriteAtomic(ipc, LocalHandoff.SerializeIpcInfo(new HandoffIpcInfo { Port = port, Token = "old-token", Pid = 1 }));
        try
        {
            // Listener answered but rejected our token: caller must fall back
            // to starting normally instead of believing the stale ipc.json.
            bool handled = LocalHandoff.TrySendEnqueue(new[] { "C:\\a.pkg" }, out var reply, ipcPath: ipc);
            await server;
            Assert.False(handled);
            Assert.Null(reply);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void TrySendEnqueue_FalseWhenNoIpcFileOrNothingListening()
    {
        string ipc = Path.Combine(_dir, "ipc.json");
        Assert.False(LocalHandoff.TrySendEnqueue(new[] { "C:\\a.pkg" }, out var none, ipcPath: ipc));
        Assert.Null(none);
        // Closed port (crashed instance left ipc.json behind): treated as no listener.
        int deadPort;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        deadPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        LocalHandoff.WriteAtomic(ipc, LocalHandoff.SerializeIpcInfo(new HandoffIpcInfo { Port = deadPort, Token = "tok", Pid = 1 }));
        Assert.False(LocalHandoff.TrySendEnqueue(new[] { "C:\\a.pkg" }, out _, timeoutMs: 500, ipcPath: ipc));
        // Random garbage ipc.json: no listener.
        File.WriteAllText(ipc, "not json");
        Assert.False(LocalHandoff.TrySendEnqueue(new[] { "C:\\a.pkg" }, out _, ipcPath: ipc));
    }
}
