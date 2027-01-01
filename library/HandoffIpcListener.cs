using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LoopDPI.Core;

namespace PkgSender;

/// <summary>
/// Live local handoff endpoint (PKG Viewer -> PKG Sender): TCP on 127.0.0.1
/// with an ephemeral port, guarded by a random token and advertised
/// atomically in %LOCALAPPDATA%\Loopayeh\Handoff\pkg-sender\ipc.json.
/// Requests/replies are one-line JSON (see LoopDPI.Core.LocalHandoff).
/// Enqueue work is forwarded to the callback, which marshals it onto the
/// Avalonia UI thread; the socket thread never touches UI state.
/// </summary>
internal sealed class HandoffIpcListener : IDisposable
{
    private readonly Func<HandoffIpcRequest, Task<HandoffIpcReply>> _onEnqueue;
    private readonly string _token;
    private readonly string _version;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private int _port;
    private int _disposed;

    public HandoffIpcListener(Func<HandoffIpcRequest, Task<HandoffIpcReply>> onEnqueue)
    {
        _onEnqueue = onEnqueue;
        // 16 random bytes -> 32 hex chars.
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var v = typeof(HandoffIpcListener).Assembly.GetName().Version;
        _version = v != null
            ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}"
            : UpdateService.AppVersion.TrimStart('v', 'V');
    }

    public int Port => _port;

    public void Start()
    {
        if (_listener != null)
            return;
        Directory.CreateDirectory(LocalHandoff.SharedDir);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        // Advertise only after the socket is accepting, so a client that sees
        // ipc.json never connects to a dead port.
        LocalHandoff.WriteAtomic(LocalHandoff.IpcFilePath, LocalHandoff.SerializeIpcInfo(new HandoffIpcInfo
        {
            Port = _port,
            Token = _token,
            Pid = Environment.ProcessId,
        }));
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener;
        if (listener == null)
            return;
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested)
                    break;
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                string? line = await ReadLineAsync(stream, LocalHandoff.MaxLineBytes, timeout.Token).ConfigureAwait(false);
                var reply = line == null
                    ? new HandoffIpcReply { Ok = false, Error = "bad request" }
                    : await ProcessLineAsync(line).ConfigureAwait(false);
                byte[] outBytes = Encoding.UTF8.GetBytes(LocalHandoff.SerializeIpcReply(reply) + "\n");
                await stream.WriteAsync(outBytes, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // Client went away, timed out, or listener was disposed.
            }
        }
    }

    /// <summary>Parse + authorize + dispatch one request line (socket thread).</summary>
    private async Task<HandoffIpcReply> ProcessLineAsync(string line)
    {
        var req = LocalHandoff.ParseIpcRequest(line);
        if (req == null)
            return new HandoffIpcReply { Ok = false, Error = "bad request" };
        if (!TokenMatches(req.Token))
            return new HandoffIpcReply { Ok = false, Error = "unauthorized" };
        string cmd = (req.Cmd ?? "").Trim().ToLowerInvariant();
        switch (cmd)
        {
            case "ping":
                return new HandoffIpcReply { Ok = true, App = LocalHandoff.AppId, Version = _version };
            case "enqueue":
                if (req.Paths == null || req.Paths.Count == 0)
                    return new HandoffIpcReply { Ok = false, Error = "missing paths", Queued = 0, Skipped = 0 };
                if (req.Paths.Count > LocalHandoff.MaxPathsPerRequest)
                    return new HandoffIpcReply { Ok = false, Error = "too many paths" };
                try
                {
                    // The callback marshals to the UI thread and awaits it, so
                    // the reply reflects what actually landed in the queue.
                    return await _onEnqueue(req).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return new HandoffIpcReply { Ok = false, Error = "enqueue failed: " + ex.Message };
                }
            default:
                return new HandoffIpcReply { Ok = false, Error = "unknown command" };
        }
    }

    private bool TokenMatches(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate))
            return false;
        byte[] a = Encoding.UTF8.GetBytes(candidate);
        byte[] b = Encoding.UTF8.GetBytes(_token);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async Task<string?> ReadLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buf = new byte[2048];
        using var ms = new MemoryStream();
        while (ms.Length <= maxBytes)
        {
            int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0)
                break;
            int nl = Array.IndexOf(buf, (byte)'\n', 0, n);
            if (nl >= 0)
            {
                ms.Write(buf, 0, nl);
                if (ms.Length > maxBytes)
                    return null;
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).TrimEnd('\r');
            }
            ms.Write(buf, 0, n);
        }
        if (ms.Length == 0 || ms.Length > maxBytes)
            return null;
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).TrimEnd('\r');
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
        try
        {
            _listener?.Stop();
        }
        catch
        {
        }
        // Graceful exit only: remove ipc.json if it still advertises us (a
        // newer instance may already have replaced it with its own port/token).
        LocalHandoff.RemoveIpcInfoIfOwned(_port, _token);
        try
        {
            _cts.Dispose();
        }
        catch
        {
        }
    }
}
