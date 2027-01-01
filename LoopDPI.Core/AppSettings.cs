using System;
using System.IO;
using System.Text.Json;

namespace LoopDPI.Core;

public sealed class AppSettings
{
    public string PsIp { get; set; } = "192.168.1.105";
    public string PcIp { get; set; } = "192.168.1.100";
    public string RemoteDir { get; set; } = "/data/homebrew";
    public int ChunkSize { get; set; } = 2 * 1024 * 1024;
    public bool UpdateCheck { get; set; } = true;
    public bool UpdatePrerelease { get; set; } = false;
    public bool AboutShown { get; set; } = false;
    /// <summary>Optional release-repository override "owner/repo" for self-update (env PKGSENDER_UPDATE_REPO wins).</summary>
    public string UpdateRepo { get; set; } = "";
    /// <summary>Last folder-picker location (parent of the last pick) — the picker reopens there.</summary>
    public string LastPickFolder { get; set; } = "";

    public AppSettings()
    {
    }

    public AppSettings(string psIp, string pcIp)
    {
        PsIp = psIp;
        PcIp = pcIp;
    }

    public static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LoopDPI-Sender", "settings.json");

    public static AppSettings Load()
    {
        var s = new AppSettings();
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                if (loaded == null)
                    return s;
                if (!string.IsNullOrWhiteSpace(loaded.PsIp))
                    s.PsIp = loaded.PsIp.Trim();
                if (!string.IsNullOrWhiteSpace(loaded.PcIp))
                    s.PcIp = loaded.PcIp.Trim();
                if (!string.IsNullOrWhiteSpace(loaded.RemoteDir))
                    s.RemoteDir = loaded.RemoteDir.Trim();
                if (loaded.ChunkSize >= 64 * 1024 && loaded.ChunkSize <= 64 * 1024 * 1024)
                    s.ChunkSize = loaded.ChunkSize;
                s.UpdateCheck = loaded.UpdateCheck;
                s.UpdatePrerelease = loaded.UpdatePrerelease;
                s.AboutShown = loaded.AboutShown;
                if (!string.IsNullOrWhiteSpace(loaded.UpdateRepo))
                    s.UpdateRepo = loaded.UpdateRepo.Trim();
                if (!string.IsNullOrWhiteSpace(loaded.LastPickFolder))
                    s.LastPickFolder = loaded.LastPickFolder.Trim();
                return s;
            }
        }
        catch
        {
        }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch
        {
        }
    }
}
