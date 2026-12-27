using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LoopDPI.Core;
using Xunit;

namespace LoopDPI.Core.Tests;

public class ReceiverDeployerTests
{
    /// <summary>Tiny loopback HTTP server that records method, path, headers and full body.</summary>
    private sealed class MiniHttp : IDisposable
    {
        public sealed record Request(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

        private readonly TcpListener _listener;
        private readonly Func<Request, (int Status, string Body)> _handler;
        private readonly CancellationTokenSource _cts = new();
        public int Port { get; }
        public List<Request> Requests { get; } = new();

        public MiniHttp(Func<Request, (int Status, string Body)> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
                catch { return; }
                _ = HandleAsync(client);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream ns = client.GetStream();
                    using var headBuf = new MemoryStream();
                    var one = new byte[1];
                    while (true)
                    {
                        int n = await ns.ReadAsync(one.AsMemory(0, 1)).ConfigureAwait(false);
                        if (n <= 0) return;
                        headBuf.WriteByte(one[0]);
                        if (headBuf.Length >= 4)
                        {
                            byte[] a = headBuf.GetBuffer()!;
                            int l = (int)headBuf.Length;
                            if (a[l - 4] == '\r' && a[l - 3] == '\n' && a[l - 2] == '\r' && a[l - 1] == '\n')
                                break;
                        }
                    }
                    string head = Encoding.ASCII.GetString(headBuf.ToArray());
                    string[] lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    string[] requestLine = lines[0].Split(' ');
                    string method = requestLine[0];
                    string path = requestLine.Length > 1 ? requestLine[1] : "/";
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string line in lines.Skip(1))
                    {
                        int i = line.IndexOf(':');
                        if (i > 0)
                            headers[line[..i].Trim()] = line[(i + 1)..].Trim();
                    }
                    int len = headers.TryGetValue("Content-Length", out string? cl) && int.TryParse(cl, out int v) ? v : 0;
                    var body = new byte[len];
                    int got = 0;
                    while (got < len)
                    {
                        int n = await ns.ReadAsync(body.AsMemory(got, len - got)).ConfigureAwait(false);
                        if (n <= 0) break;
                        got += n;
                    }
                    var req = new Request(method, path, headers, body);
                    lock (Requests) Requests.Add(req);
                    var (status, respBody) = _handler(req);
                    byte[] payload = Encoding.UTF8.GetBytes(respBody ?? "");
                    string reason = status switch
                    {
                        200 => "OK",
                        400 => "Bad Request",
                        403 => "Forbidden",
                        404 => "Not Found",
                        405 => "Method Not Allowed",
                        500 => "Internal Server Error",
                        503 => "Service Unavailable",
                        _ => "Status",
                    };
                    string resp = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\n" +
                                  $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                    await ns.WriteAsync(Encoding.ASCII.GetBytes(resp)).ConfigureAwait(false);
                    await ns.WriteAsync(payload).ConfigureAwait(false);
                    await ns.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
        }
    }

    private const string ReceiverApi = "{\"status\":\"fail\",\"error\":\"Unsupported method: use POST /api/install\"}";

    private static byte[] SampleElf()
    {
        var b = new byte[256];
        b[0] = 0x7F;
        b[1] = (byte)'E';
        b[2] = (byte)'L';
        b[3] = (byte)'F';
        for (int i = 4; i < b.Length; i++) b[i] = (byte)(i * 7);
        return b;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static MiniHttp Receiver(Func<bool> online) =>
        new(req => online() && req.Path == "/api" ? (200, ReceiverApi) : (503, "starting"));

    [Fact]
    public async Task SendAsync_UsesPayloadManager_UploadsAndLaunches()
    {
        byte[] elf = SampleElf();
        bool receiverUp = false;
        const string storedPath = "/data/pldmgr/payloads/local/pkg-receiver/pkg-receiver.elf";
        using var pldmgr = new MiniHttp(req =>
        {
            string p = req.Path;
            if (p == "/version") return (200, "0.6.6");
            if (p.StartsWith("/manage:check"))
                return (200, "{\"status\":\"ok\",\"folder_exists\":true,\"file_exists\":true,\"folder_name\":\"pkg-receiver\",\"existing\":{\"slot\":\"local/pkg-receiver\",\"filename\":\"pkg-receiver.elf\"}}");
            if (p.StartsWith("/manage:upload"))
            {
                if (!req.Headers.ContainsKey("X-PLDMGR-Request")) return (403, "forbidden");
                if (req.Method != "POST") return (405, "POST only");
                // PLDMGR 0.6 refuses to overwrite without mode=replace (HTTP 500)
                if (!p.Contains("mode=replace")) return (500, "{\"error\":\"Failed to receive or save request\"}");
                return (200, "OK");
            }
            if (p == "/list_payloads")
                return (200,
                    "{\"items\":[" +
                    "{\"slot\":\"repo/elfldr@x\",\"kind\":\"repo\",\"filename\":\"elfldr.elf\",\"path\":\"/data/pldmgr/payloads/repo/elfldr@x/elfldr.elf\"}," +
                    "{\"slot\":\"local/pkg-receiver\",\"kind\":\"local\",\"filename\":\"pkg-receiver.elf\",\"path\":\"" + storedPath + "\"}" +
                    "],\"payloads\":[]}");
            if (p.StartsWith("/loadpayload:"))
            {
                if (req.Method != "POST") return (405, "POST only");
                if (!req.Headers.ContainsKey("X-PLDMGR-Request")) return (403, "forbidden");
                if (p != "/loadpayload:" + storedPath) return (400, "Invalid payload name");
                receiverUp = true;
                return (200, "OK");
            }
            return (404, "not found");
        });
        using var receiver = Receiver(() => receiverUp);
        try
        {
            var res = await ReceiverDeployer.SendAsync("127.0.0.1", elf,
                pldmgrPort: pldmgr.Port, elfldrPort: FreePort(), receiverPort: receiver.Port, waitSeconds: 3);
            Assert.True(res.Ok, res.Message);
            Assert.Equal("pldmgr", res.Route);
            Assert.False(res.AlreadyRunning);

            MiniHttp.Request upload;
            MiniHttp.Request launch;
            lock (pldmgr.Requests)
            {
                upload = pldmgr.Requests.Single(r => r.Path.StartsWith("/manage:upload"));
                launch = pldmgr.Requests.Single(r => r.Path.StartsWith("/loadpayload:"));
            }
            Assert.Equal("POST", upload.Method);
            Assert.Equal("/manage:upload?filename=pkg-receiver.elf&mode=replace", upload.Path);
            Assert.Equal(elf, upload.Body);
            Assert.True(upload.Headers.ContainsKey("X-PLDMGR-Request"));
            Assert.Equal("POST", launch.Method);
            Assert.Equal("/loadpayload:" + storedPath, launch.Path);
            Assert.True(launch.Headers.ContainsKey("X-PLDMGR-Request"));
        }
        finally
        {
            pldmgr.Dispose();
            receiver.Dispose();
        }
    }

    [Fact]
    public async Task SendAsync_ParsesOldPayloadManagerList()
    {
        byte[] elf = SampleElf();
        bool receiverUp = false;
        const string oldPath = "/data/pldmgr/payloads/pkg-receiver/pkg-receiver.elf";
        using var pldmgr = new MiniHttp(req =>
        {
            string p = req.Path;
            if (p == "/version") return (200, "0.5.2");
            if (p.StartsWith("/manage:check")) return (404, "unknown route");
            if (p.StartsWith("/manage:upload")) return (200, "OK");
            if (p == "/list_payloads")
                return (200, "{\"payloads\":[\"/mnt/usb0/elfldr.elf\",\"" + oldPath + "\"]}");
            if (p == "/loadpayload:" + oldPath)
            {
                receiverUp = true;
                return (200, "OK");
            }
            return (400, "Invalid payload name");
        });
        using var receiver = Receiver(() => receiverUp);
        try
        {
            var res = await ReceiverDeployer.SendAsync("127.0.0.1", elf,
                pldmgrPort: pldmgr.Port, elfldrPort: FreePort(), receiverPort: receiver.Port, waitSeconds: 3);
            Assert.True(res.Ok, res.Message);
            Assert.Equal("pldmgr", res.Route);
        }
        finally
        {
            pldmgr.Dispose();
            receiver.Dispose();
        }
    }

    [Fact]
    public async Task SendAsync_FallsBackToElfldr_WhenNoPayloadManager()
    {
        byte[] elf = SampleElf();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var elfldr = new TcpListener(IPAddress.Loopback, 0);
        elfldr.Start();
        int elfldrPort = ((IPEndPoint)elfldr.LocalEndpoint).Port;
        bool receiverUp = false;
        _ = Task.Run(async () =>
        {
            try
            {
                using var c = await elfldr.AcceptTcpClientAsync();
                NetworkStream ns = c.GetStream();
                using var ms = new MemoryStream();
                var buf = new byte[4096];
                while (true)
                {
                    int n;
                    try { n = await ns.ReadAsync(buf); } catch { break; }
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                }
                receiverUp = true;
                received.TrySetResult(ms.ToArray());
                // quiet close, like elfldr on success
            }
            catch
            {
                received.TrySetException(new Exception("mock elfldr failed"));
            }
        });
        using var receiver = Receiver(() => receiverUp);
        try
        {
            var res = await ReceiverDeployer.SendAsync("127.0.0.1", elf,
                pldmgrPort: FreePort(), elfldrPort: elfldrPort, receiverPort: receiver.Port, waitSeconds: 3);
            Assert.True(res.Ok, res.Message);
            Assert.Equal("elfldr", res.Route);
            byte[] got = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(elf, got);
        }
        finally
        {
            elfldr.Stop();
            receiver.Dispose();
        }
    }

    [Fact]
    public async Task SendAsync_ReportsElfldrError()
    {
        byte[] elf = SampleElf();
        var elfldr = new TcpListener(IPAddress.Loopback, 0);
        elfldr.Start();
        int elfldrPort = ((IPEndPoint)elfldr.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var c = await elfldr.AcceptTcpClientAsync();
                NetworkStream ns = c.GetStream();
                var buf = new byte[4096];
                while (await ns.ReadAsync(buf) > 0) { }
                await ns.WriteAsync(Encoding.ASCII.GetBytes("[elfldr.elf] Error spawning payload\n\r\0"));
                await ns.FlushAsync();
            }
            catch
            {
            }
        });
        using var receiver = Receiver(() => false);
        try
        {
            var res = await ReceiverDeployer.SendAsync("127.0.0.1", elf,
                pldmgrPort: FreePort(), elfldrPort: elfldrPort, receiverPort: receiver.Port, waitSeconds: 1);
            Assert.False(res.Ok);
            Assert.Contains("elfldr", res.Message);
            Assert.Contains("Error spawning payload", res.Message);
        }
        finally
        {
            elfldr.Stop();
            receiver.Dispose();
        }
    }

    [Fact]
    public async Task SendAsync_AlreadyRunning_DoesNotTouchLoaders()
    {
        byte[] elf = SampleElf();
        using var receiver = Receiver(() => true);
        using var pldmgr = new MiniHttp(_ => (200, "0.6.6"));
        try
        {
            var res = await ReceiverDeployer.SendAsync("127.0.0.1", elf,
                pldmgrPort: pldmgr.Port, elfldrPort: FreePort(), receiverPort: receiver.Port, waitSeconds: 1);
            Assert.True(res.Ok);
            Assert.True(res.AlreadyRunning);
            Assert.Equal("receiver", res.Route);
            lock (pldmgr.Requests) Assert.Empty(pldmgr.Requests);
        }
        finally
        {
            receiver.Dispose();
            pldmgr.Dispose();
        }
    }

    [Fact]
    public async Task SendAsync_RefusesForeignPayloadManagerFolder()
    {
        byte[] elf = SampleElf();
        using var pldmgr = new MiniHttp(req =>
        {
            if (req.Path == "/version") return (200, "0.6.6");
            if (req.Path.StartsWith("/manage:check"))
                return (200, "{\"status\":\"ok\",\"folder_exists\":true,\"file_exists\":false,\"folder_name\":\"elfldr\"}");
            return (500, "must not be called");
        });
        using var receiver = Receiver(() => false);
        try
        {
            var res = await ReceiverDeployer.SendAsync("127.0.0.1", elf,
                pldmgrPort: pldmgr.Port, elfldrPort: FreePort(), receiverPort: receiver.Port, waitSeconds: 1);
            Assert.False(res.Ok);
            Assert.Contains("refusing", res.Message);
            lock (pldmgr.Requests)
            {
                Assert.DoesNotContain(pldmgr.Requests, r => r.Path.StartsWith("/manage:upload"));
                Assert.DoesNotContain(pldmgr.Requests, r => r.Path.StartsWith("/loadpayload"));
            }
        }
        finally
        {
            pldmgr.Dispose();
            receiver.Dispose();
        }
    }

    [Fact]
    public async Task SendAsync_NoLoader_ExplainsBothPorts()
    {
        byte[] elf = SampleElf();
        using var receiver = Receiver(() => false);
        try
        {
            var res = await ReceiverDeployer.SendAsync("127.0.0.1", elf,
                pldmgrPort: FreePort(), elfldrPort: FreePort(), receiverPort: receiver.Port, waitSeconds: 1);
            Assert.False(res.Ok);
            Assert.Equal("none", res.Route);
            Assert.Contains("Payload Manager", res.Message);
            Assert.Contains("elfldr", res.Message);
        }
        finally
        {
            receiver.Dispose();
        }
    }

    [Fact]
    public void LoadElf_ReturnsEmbeddedReceiver()
    {
        byte[]? elf = ReceiverDeployer.LoadElf();
        Assert.NotNull(elf);
        Assert.True(ReceiverDeployer.LooksLikeElf(elf));
        Assert.True(elf!.Length > 100_000);
    }

    [Fact]
    public void RankCandidates_PrefersReceiver_ThenPldmgr_ThenElfldr_AndDropsExcluded()
    {
        var found = new[]
        {
            new LoaderFound("192.168.1.10", Receiver: false, Pldmgr: false, Elfldr: true),
            new LoaderFound("192.168.1.11", Receiver: false, Pldmgr: true, Elfldr: false),
            new LoaderFound("192.168.1.12", Receiver: true, Pldmgr: false, Elfldr: false),
            new LoaderFound("192.168.1.13", Receiver: false, Pldmgr: true, Elfldr: false),
        };
        var ranked = ReceiverDeployer.RankCandidates(found);
        Assert.Equal(new[] { "192.168.1.12", "192.168.1.11", "192.168.1.13", "192.168.1.10" },
            ranked.Select(h => h.Ip).ToArray());

        var filtered = ReceiverDeployer.RankCandidates(found, new HashSet<string> { "192.168.1.12", "192.168.1.11" });
        Assert.Equal(new[] { "192.168.1.13", "192.168.1.10" }, filtered.Select(h => h.Ip).ToArray());
    }

    [Fact]
    public async Task SweepLoaders_DetectsReceiverVerifiedByApi()
    {
        using var receiver = new MiniHttp(req => req.Path == "/api" ? (200, ReceiverApi) : (404, "no"));
        var found = await NetDiscovery.SweepLoadersAsync(
            new[] { IPAddress.Loopback }, receiver.Port, FreePort(), FreePort(), timeoutMs: 300);
        var h = Assert.Single(found);
        Assert.True(h.Receiver);
        Assert.False(h.Pldmgr);
        Assert.False(h.Elfldr);
    }

    [Fact]
    public async Task SweepLoaders_IgnoresNonReceiverOnReceiverPort()
    {
        using var notReceiver = new MiniHttp(_ => (404, "not the receiver"));
        var found = await NetDiscovery.SweepLoadersAsync(
            new[] { IPAddress.Loopback }, notReceiver.Port, FreePort(), FreePort(), timeoutMs: 300);
        Assert.Empty(found);
    }

    [Fact]
    public async Task SweepLoaders_DetectsPayloadManagerPort()
    {
        using var pldmgr = new MiniHttp(_ => (200, "0.6.6"));
        var found = await NetDiscovery.SweepLoadersAsync(
            new[] { IPAddress.Loopback }, FreePort(), pldmgr.Port, FreePort(), timeoutMs: 300);
        var h = Assert.Single(found);
        Assert.True(h.Pldmgr);
        Assert.False(h.Receiver);
        Assert.False(h.Elfldr);
    }

    [Fact]
    public async Task SweepLoaders_DetectsElfldrPort()
    {
        var elfldr = new TcpListener(IPAddress.Loopback, 0);
        elfldr.Start();
        int elfldrPort = ((IPEndPoint)elfldr.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var c = await elfldr.AcceptTcpClientAsync(cts.Token);
                }
                catch { break; }
            }
        });
        try
        {
            var found = await NetDiscovery.SweepLoadersAsync(
                new[] { IPAddress.Loopback }, FreePort(), FreePort(), elfldrPort, timeoutMs: 300);
            var h = Assert.Single(found);
            Assert.True(h.Elfldr);
            Assert.False(h.Receiver);
            Assert.False(h.Pldmgr);
        }
        finally
        {
            cts.Cancel();
            elfldr.Stop();
        }
    }

    [Fact]
    public async Task SweepLoaders_ReturnsEmptyWhenNothingIsOpen()
    {
        var found = await NetDiscovery.SweepLoadersAsync(
            new[] { IPAddress.Loopback }, FreePort(), FreePort(), FreePort(), timeoutMs: 250);
        Assert.Empty(found);
    }
}
