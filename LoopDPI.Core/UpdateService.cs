using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace LoopDPI.Core;

/// <summary>
/// Self-update helper, mirroring pkg-viewer/updater.py.
/// Windows installed builds: checks GitHub releases, downloads the Setup
/// installer, runs it silent and exits so Setup can overwrite the exe.
/// Linux tar.gz builds: downloads the tar.gz and swaps the binary in place.
/// </summary>
public static class UpdateService
{
    public const string AppVersion = "v1.3.6";
    public const string UpdateRepo = "Loopayeh/pkg-sender";
    public const string UpdateRepoEnv = "PKGSENDER_UPDATE_REPO";
    private static readonly Regex RepoPattern = new(
        @"^[A-Za-z0-9](?:[A-Za-z0-9_.-]*[A-Za-z0-9])?/[A-Za-z0-9_.-]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Normalize an update repository override to "owner/repo".
    /// Accepts "owner/repo", "owner/repo.git" or a full
    /// https://github.com/owner/repo URL. Returns "" for empty/invalid input.
    /// Mirrors PayloadSync updater.normalize_update_repo.
    /// </summary>
    public static string NormalizeUpdateRepo(string? value)
    {
        string text = (value ?? "").Trim();
        if (text.Length == 0) return "";
        text = Regex.Replace(text, @"^https?://(?:www\.)?github\.com/", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = text.Trim().Trim('/');
        if (text.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            text = text[..^4];
        text = text.Trim('/');
        if (!RepoPattern.IsMatch(text)) return "";
        int slash = text.IndexOf('/');
        string name = text[(slash + 1)..];
        if (name == "." || name == "..") return "";
        return text;
    }

    /// <summary>
    /// Resolve the release repository used by the self-update check.
    /// Priority: PKGSENDER_UPDATE_REPO environment variable > "UpdateRepo"
    /// setting in settings.json > defaultRepo. Invalid overrides are ignored
    /// so a typo never breaks updates.
    /// </summary>
    public static string ResolveUpdateRepo(string defaultRepo, string? setting = null, string? envValue = null)
    {
        string baseline = NormalizeUpdateRepo(defaultRepo);
        if (baseline.Length == 0)
            baseline = (defaultRepo ?? "").Trim();
        string fromEnv = NormalizeUpdateRepo(envValue);
        if (fromEnv.Length > 0) return fromEnv;
        string fromSetting = NormalizeUpdateRepo(setting);
        if (fromSetting.Length > 0) return fromSetting;
        return baseline;
    }

    /// <summary>Effective update repo: env > settings.json UpdateRepo > default.</summary>
    public static string CurrentUpdateRepo()
    {
        string? env = null;
        try { env = Environment.GetEnvironmentVariable(UpdateRepoEnv); } catch { }
        string? setting = null;
        try { setting = AppSettings.Load().UpdateRepo; } catch { }
        return ResolveUpdateRepo(UpdateRepo, setting, env);
    }

    /// <summary>How this build is packaged; only TarGz self-updates on Linux.</summary>
    public enum LinuxFlavor { None, TarGz, Deb, AppImage }

    public static LinuxFlavor Flavor()
    {
        if (!OperatingSystem.IsLinux()) return LinuxFlavor.None;
        string p = Environment.ProcessPath ?? "";
        if (p.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase)) return LinuxFlavor.AppImage;
        // Official .deb layout: /usr/lib/pkgsender/pkgsender (CI linux-deb.yml).
        if (p.StartsWith("/usr/lib/pkgsender/", StringComparison.OrdinalIgnoreCase)) return LinuxFlavor.Deb;
        return LinuxFlavor.TarGz;
    }

    public sealed record Asset(string Name, string Url, long Size);
    public sealed record Release(string Tag, string Name, string Body, List<Asset> Assets);

    public static int[] ParseVersion(string? s)
    {
        s = (s ?? "").Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];
        var out_ = new List<int>();
        foreach (var p in s.Split('.'))
        {
            string d = new string(p.TakeWhile(char.IsDigit).ToArray());
            out_.Add(int.TryParse(d, out int v) ? v : 0);
        }
        return out_.Count == 0 ? new[] { 0 } : out_.ToArray();
    }

    private readonly record struct PreToken(int Kind, int Number, string Text, int TextNumber);

    private static (List<int> Nums, bool Final, List<PreToken> Tokens) ParseKey(string? s)
    {
        s = (s ?? "").Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];
        int dash = s.IndexOf('-');
        string main = dash >= 0 ? s[..dash] : s;
        string pre = dash >= 0 ? s[(dash + 1)..] : "";
        var nums = new List<int>();
        foreach (var p in main.Split('.'))
        {
            string d = new string(p.TakeWhile(char.IsDigit).ToArray());
            nums.Add(int.TryParse(d, out int v) ? v : 0);
        }
        if (nums.Count == 0) nums.Add(0);
        var tokens = new List<PreToken>();
        if (!string.IsNullOrWhiteSpace(pre))
        {
            foreach (var tok in pre.ToLowerInvariant().Split(
                         new[] { '.', '-', '_', '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (tok.All(char.IsDigit))
                {
                    tokens.Add(new PreToken(0, int.TryParse(tok, out int n) ? n : 0, "", 0));
                    continue;
                }
                int i = 0;
                while (i < tok.Length && char.IsLetter(tok[i])) i++;
                string letters = tok[..i];
                string rest = tok[i..];
                if (letters.Length > 0 && rest.Length > 0 && rest.All(char.IsDigit))
                    tokens.Add(new PreToken(1, 0, letters, int.TryParse(rest, out int n2) ? n2 : 0));
                else
                    tokens.Add(new PreToken(1, 0, tok, 0));
            }
        }
        return (nums, string.IsNullOrEmpty(pre), tokens);
    }

    private static int CompareTokens(PreToken a, PreToken b)
    {
        if (a.Kind != b.Kind) return a.Kind.CompareTo(b.Kind);
        if (a.Kind == 0) return a.Number.CompareTo(b.Number);
        int c = string.CompareOrdinal(a.Text, b.Text);
        return c != 0 ? c : a.TextNumber.CompareTo(b.TextNumber);
    }

    public static bool IsNewer(string latestTag, string current)
    {
        var a = ParseKey(latestTag);
        var b = ParseKey(current);
        int n = Math.Max(a.Nums.Count, b.Nums.Count);
        for (int i = 0; i < n; i++)
        {
            int x = i < a.Nums.Count ? a.Nums[i] : 0;
            int y = i < b.Nums.Count ? b.Nums[i] : 0;
            if (x != y) return x > y;
        }
        if (a.Final || b.Final)
        {
            if (a.Final != b.Final) return a.Final;
            return false;
        }
        int m = Math.Min(a.Tokens.Count, b.Tokens.Count);
        for (int i = 0; i < m; i++)
        {
            int c = CompareTokens(a.Tokens[i], b.Tokens[i]);
            if (c != 0) return c > 0;
        }
        return a.Tokens.Count > b.Tokens.Count;
    }

    public static bool IsPrereleaseTag(string? tag)
    {
        string s = (tag ?? "").Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];
        int dash = s.IndexOf('-');
        return dash >= 0 && dash < s.Length - 1;
    }

    public static async Task<Release?> FetchLatestAsync(string? repo = null, bool includePrereleases = false)
    {
        string resolved = NormalizeUpdateRepo(repo);
        if (resolved.Length == 0)
            resolved = CurrentUpdateRepo();
        // List releases (not /releases/latest) so pre-release opt-in can see
        // them; the best non-draft match is picked below.
        string api = Environment.GetEnvironmentVariable("PKGSENDER_UPDATE_API")
            ?? $"https://api.github.com/repos/{resolved}/releases?per_page=100";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
            http.DefaultRequestHeaders.Add("User-Agent", resolved + " updater");
            http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            using var resp = await http.GetAsync(api);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var candidates = new List<JsonElement>();
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray()) candidates.Add(el);
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tag_name", out _))
            {
                candidates.Add(root);
            }
            else
            {
                return null;
            }
            JsonElement best = default;
            string bestTag = "";
            bool haveBest = false;
            foreach (var el in candidates)
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!el.TryGetProperty("tag_name", out var tagEl)) continue;
                string tag = tagEl.GetString() ?? "";
                if (string.IsNullOrEmpty(tag)) continue;
                if (el.TryGetProperty("draft", out var dEl) && dEl.ValueKind == JsonValueKind.True) continue;
                bool pre = (el.TryGetProperty("prerelease", out var pEl) && pEl.ValueKind == JsonValueKind.True)
                           || IsPrereleaseTag(tag);
                if (pre && !includePrereleases) continue;
                if (!haveBest || IsNewer(tag, bestTag))
                {
                    best = el;
                    bestTag = tag;
                    haveBest = true;
                }
            }
            if (!haveBest) return null;
            string name = best.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? bestTag) : bestTag;
            if (string.IsNullOrWhiteSpace(name)) name = bestTag;
            string body = best.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? "") : "";
            var assets = new List<Asset>();
            if (best.TryGetProperty("assets", out var aEl) && aEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in aEl.EnumerateArray())
                {
                    string url = a.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                    if (string.IsNullOrEmpty(url)) continue;
                    string an = a.TryGetProperty("name", out var anEl) ? (anEl.GetString() ?? "") : "";
                    long sz = a.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long s) ? s : 0;
                    assets.Add(new Asset(an, url, sz));
                }
            }
            return new Release(bestTag, name, body, assets);
        }
        catch { return null; }
    }

    public static Asset? PickSetupAsset(Release? info)
    {
        var assets = info?.Assets ?? new();
        if (OperatingSystem.IsLinux())
        {
            // PkgSender-<ver>-linux-x64.tar.gz (same naming scheme as the APK).
            foreach (var a in assets)
            {
                string n = (a.Name ?? "").ToLowerInvariant();
                if (n.Contains("linux") && n.EndsWith(".tar.gz") && !string.IsNullOrEmpty(a.Url))
                    return a;
            }
            return null;
        }
        foreach (var a in assets)
        {
            string n = (a.Name ?? "").ToLowerInvariant();
            if (n.StartsWith("pkgsender-setup") && n.EndsWith(".exe") && !string.IsNullOrEmpty(a.Url))
                return a;
        }
        return assets.FirstOrDefault(a =>
            (a.Name ?? "").ToLowerInvariant().Contains("setup") && a.Name.ToLowerInvariant().EndsWith(".exe"));
    }

    public static async Task DownloadAsync(string url, string dest, Action<long, long>? progress = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.Add("User-Agent", "updater");
        using var resp = await http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0;
        using var src = await resp.Content.ReadAsStreamAsync();
        using var dst = File.Create(dest);
        byte[] buf = new byte[256 * 1024];
        long got = 0;
        int r;
        while ((r = await src.ReadAsync(buf)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, r));
            got += r;
            try { progress?.Invoke(got, total); } catch { }
        }
    }

    /// <summary>Install dir when running as installed exe, else null.</summary>
    public static string? InstallDir()
    {
        try
        {
            string d = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
            if (File.Exists(Path.Combine(d, "unins000.exe")))
                return d;
        }
        catch { }
        return null;
    }

    public static bool IsInstalled() => InstallDir() != null;

    /// <summary>Launch Setup installer silent and return true. Caller must exit immediately.</summary>
    public static bool RunSetupAndExit(string setupPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(setupPath,
                "/SP- /SILENT /NORESTART /CLOSEAPPLICATIONS") { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Linux tar.gz self-update: extract the new PkgSender binary from the
    /// downloaded tar.gz next to the current one (old binary kept as
    /// PkgSender.old, removed on next start), relaunch and return true.
    /// Caller must exit immediately.
    /// </summary>
    public static bool RunTarGzUpdateAndExit(string tarGzPath) =>
        RunTarGzUpdateAndExit(tarGzPath, Environment.ProcessPath ?? "");

    /// <summary>Swap logic with the install location explicit, so the E2E
    /// test can exercise a real swap without touching the running binary.</summary>
    public static bool RunTarGzUpdateAndExit(string tarGzPath, string exePath)
    {
        try
        {
            string exe = exePath;
            string dir = Path.GetDirectoryName(exe) ?? "";
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe) || Flavor() != LinuxFlavor.TarGz) return false;
            string tmp = Path.Combine(Path.GetTempPath(), "pkgsender_upd_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            // tar keeps the stored exec bit, so no chmod pass needed;
            // only the named member is ever extracted.
            var psi = new ProcessStartInfo("tar") { UseShellExecute = false };
            psi.ArgumentList.Add("-xzf");
            psi.ArgumentList.Add(tarGzPath);
            psi.ArgumentList.Add("--no-same-owner");
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(tmp);
            psi.ArgumentList.Add("PkgSender");
            using (var proc = Process.Start(psi))
            {
                if (proc == null || !proc.WaitForExit(120000) || proc.ExitCode != 0) return false;
            }
            string fresh = Path.Combine(tmp, "PkgSender");
            var fi = new FileInfo(fresh);
            // A symlinked or empty member must never replace the binary.
            if (!fi.Exists || fi.LinkTarget != null || fi.Length <= 0) return false;
            string old = exe + ".old";
            try { File.Delete(old); } catch { }
            File.Move(exe, old);
            File.Move(fresh, exe);
            try { Directory.Delete(tmp, true); } catch { }
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = dir });
            return true;
        }
        catch { return false; }
    }

    /// <summary>Remove the binary left behind by a previous tar.gz self-update.</summary>
    public static void CleanupOldBinary()
    {
        try
        {
            if (!OperatingSystem.IsLinux()) return;
            string old = (Environment.ProcessPath ?? "") + ".old";
            if (File.Exists(old)) File.Delete(old);
        }
        catch { }
    }
}
