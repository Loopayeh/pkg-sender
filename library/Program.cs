using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.ReactiveUI;
using LoopDPI.Core;

namespace PkgSender;

internal static class Program
{
    // Set by the installer launch ("PkgSender.exe --first-install"):
    // forces the About (support links) dialog on this run, even if a
    // previous install already set AboutShown in settings.json.
    internal static bool ForceAbout;

    // "--enqueue <path>..." paths that found no running instance: the main
    // window queues them once it is up (together with the inbox drain).
    private static readonly List<string> PendingEnqueue = new();

    // Live handoff listener (PKG Viewer and other local apps); started once
    // the main window is up, disposed on window close / app exit.
    private static HandoffIpcListener? _handoff;

    [STAThread]
    public static int Main(string[] args)
    {
        LoopDPI.Core.UpdateService.CleanupOldBinary();
        foreach (var a in args)
            if (a.Equals("--first-install", StringComparison.OrdinalIgnoreCase))
                ForceAbout = true;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--selftest", StringComparison.OrdinalIgnoreCase))
                return SelfTest(args[i + 1]);
        }
        ParseEnqueueArgs(args);
        if (PendingEnqueue.Count > 0)
        {
            // Handoff launch (PKG Viewer / CLI): if a running PKG Sender
            // answers on its live endpoint, it queues the files and we exit
            // without opening a second window. No listener -> start normally;
            // the main window drains PendingEnqueue after startup.
            string[] pending = SnapshotPendingEnqueue();
            if (LocalHandoff.TrySendEnqueue(pending, out var reply, source: "command line"))
                return reply is { Ok: true } ? 0 : 1;
        }
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>
    /// "--enqueue &lt;path&gt;" (repeatable; several paths may follow one flag
    /// until the next --flag). Normal launches without it are untouched.
    /// </summary>
    private static void ParseEnqueueArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals("--enqueue", StringComparison.OrdinalIgnoreCase))
                continue;
            int j = i + 1;
            for (; j < args.Length && !args[j].StartsWith("--", StringComparison.Ordinal); j++)
            {
                if (!string.IsNullOrWhiteSpace(args[j]))
                    PendingEnqueue.Add(args[j]);
            }
            i = j - 1; // resume scanning at the next flag
        }
    }

    private static string[] SnapshotPendingEnqueue()
    {
        lock (PendingEnqueue)
            return PendingEnqueue.ToArray();
    }

    /// <summary>Paths from --enqueue that still need queueing after startup.</summary>
    internal static string[] TakePendingEnqueue()
    {
        lock (PendingEnqueue)
        {
            var copy = PendingEnqueue.ToArray();
            PendingEnqueue.Clear();
            return copy;
        }
    }

    /// <summary>Start the live handoff listener (idempotent, best-effort: the inbox still works without it).</summary>
    internal static void StartHandoff(Func<HandoffIpcRequest, Task<HandoffIpcReply>> onEnqueue)
    {
        if (_handoff != null)
            return;
        var listener = new HandoffIpcListener(onEnqueue);
        try
        {
            listener.Start();
            _handoff = listener;
        }
        catch
        {
            try
            {
                listener.Dispose();
            }
            catch
            {
            }
        }
    }

    /// <summary>Stop the live handoff listener and remove our ipc.json (idempotent).</summary>
    internal static void StopHandoff()
    {
        var h = Interlocked.Exchange(ref _handoff, null);
        try
        {
            h?.Dispose();
        }
        catch
        {
        }
    }

    // Headless check: serve every .pkg in <dir> as /pkg/{id}, download each
    // back fully + one byte-range, compare. No console needed.
    private static int SelfTest(string dir)
    {
        var files = Directory.GetFiles(dir, "*.pkg").OrderBy(f => f).ToArray();
        if (files.Length == 0)
        {
            Console.WriteLine("no .pkg files in " + dir);
            return 2;
        }
        var map = new Dictionary<string, string>();
        for (int i = 0; i < files.Length; i++)
            map[i.ToString()] = files[i];
        using var server = new LoopDPI.Core.RangeFileServer(map, 19898);
        server.Start();
        using var http = new System.Net.Http.HttpClient() { Timeout = TimeSpan.FromSeconds(30) };
        bool ok = true;
        for (int i = 0; i < files.Length; i++)
        {
            string url = $"http://127.0.0.1:19898/pkg/{i}";
            byte[] want = File.ReadAllBytes(files[i]);
            byte[] got;
            try
            {
                got = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{i}] FULL FAIL: {ex.Message}");
                ok = false;
                continue;
            }
            bool full = got.SequenceEqual(want);
            Console.WriteLine($"[{i}] {Path.GetFileName(files[i])} full={got.Length} match={full}");
            ok &= full;
            try
            {
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(10, 109);
                using var resp = http.SendAsync(req).GetAwaiter().GetResult();
                byte[] part = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                bool range = (int)resp.StatusCode == 206 && part.SequenceEqual(want.Skip(10).Take(100).ToArray());
                Console.WriteLine($"[{i}] range 10-109: {(int)resp.StatusCode} match={range}");
                ok &= range;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{i}] RANGE FAIL: {ex.Message}");
                ok = false;
            }
        }
        Console.WriteLine(ok ? "SELFTEST PASS" : "SELFTEST FAIL");
        return ok ? 0 : 1;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace()
            .UseReactiveUI();

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0)
            return "";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        int u = 0;
        while (size >= 1024 && u < units.Length - 1)
        {
            size /= 1024;
            u++;
        }
        return $"{size:0.#} {units[u]}";
    }
}
