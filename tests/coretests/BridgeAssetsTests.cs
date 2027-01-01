using System;
using System.IO;
using System.Text;
using LoopDPI.Core;
using Xunit;

namespace LoopDPI.Core.Tests;

public class BridgeAssetsTests
{
    [Fact]
    public void GetScriptBytes_DecodesEmbeddedHeaderAndParser()
    {
        byte[]? header = BridgeAssets.GetScriptBytes(BridgeAssets.HeaderScriptName);
        byte[]? parser = BridgeAssets.GetScriptBytes(BridgeAssets.ParserScriptName);
        Assert.NotNull(header);
        Assert.NotNull(parser);
        string headerText = Encoding.UTF8.GetString(header!);
        string parserText = Encoding.UTF8.GetString(parser!);
        Assert.Contains("def load_pkgviewer", headerText);
        Assert.Contains("def parse_pkg", parserText);
        Assert.Null(BridgeAssets.GetScriptBytes("nope.py"));
    }

    [Fact]
    public void EmbeddedResources_AreNotPlaintextOrRawGzip()
    {
        var asm = typeof(BridgeAssets).Assembly;
        foreach (string res in new[] { BridgeAssets.HeaderResourceName, BridgeAssets.ParserResourceName })
        {
            using var s = asm.GetManifestResourceStream(res);
            Assert.NotNull(s);
            using var ms = new MemoryStream();
            s!.CopyTo(ms);
            byte[] raw = ms.ToArray();
            // Not stored verbatim as plain source.
            string asText = Encoding.UTF8.GetString(raw);
            Assert.DoesNotContain("def load_pkgviewer", asText);
            Assert.DoesNotContain("def parse_pkg", asText);
            // Not a bare gzip stream either (masked with the split XOR key).
            Assert.False(raw.Length >= 2 && raw[0] == 0x1F && raw[1] == 0x8B);
        }
    }

    [Fact]
    public void EnsureExtracted_WritesBothScriptsAndIsIdempotent()
    {
        string root = Path.Combine(Path.GetTempPath(), "pkgsender_bridge_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            string? headerPath = BridgeAssets.EnsureExtracted(root);
            Assert.NotNull(headerPath);
            Assert.True(File.Exists(headerPath));
            string dir = Path.GetDirectoryName(headerPath!)!;
            string parserPath = Path.Combine(dir, BridgeAssets.ParserScriptName);
            Assert.True(File.Exists(parserPath));
            Assert.Equal(BridgeAssets.GetScriptBytes(BridgeAssets.HeaderScriptName), File.ReadAllBytes(headerPath!));
            Assert.Equal(BridgeAssets.GetScriptBytes(BridgeAssets.ParserScriptName), File.ReadAllBytes(parserPath));
            // Both scripts sit in the same per-user cache dir, which is what
            // pkg_header.py's load_pkgviewer() expects.
            Assert.StartsWith(Path.GetFullPath(root), Path.GetFullPath(headerPath!));

            DateTime firstWrite = File.GetLastWriteTimeUtc(parserPath);
            string? again = BridgeAssets.EnsureExtracted(root);
            Assert.Equal(headerPath, again);
            Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(parserPath));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EmbeddedHeader_MatchesRepoSourcePkgHeaderPy()
    {
        // Drift guard: the embedded bridge must match library/pkg_header.py.
        // CI runs from the repo checkout; skip when the source tree is absent.
        string? dir = AppContext.BaseDirectory;
        string? source = null;
        for (int i = 0; i < 10 && !string.IsNullOrEmpty(dir); i++)
        {
            string cand = Path.Combine(dir!, "library", "pkg_header.py");
            if (File.Exists(cand) && File.Exists(Path.Combine(dir!, "README.md")))
            {
                source = cand;
                break;
            }
            dir = Path.GetDirectoryName(dir!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        if (source == null)
            return;
        // The embedded blob is packed from the canonical LF script (the git
        // blob). Windows checkouts with core.autocrlf=true have CRLF in the
        // worktree, so normalize newlines before comparing.
        byte[] want = NormalizeLf(File.ReadAllBytes(source));
        byte[] got = NormalizeLf(BridgeAssets.GetScriptBytes(BridgeAssets.HeaderScriptName)!);
        Assert.Equal(want, got);
    }

    private static byte[] NormalizeLf(byte[] data)
    {
        using var ms = new MemoryStream(data.Length);
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == (byte)'\r' && i + 1 < data.Length && data[i + 1] == (byte)'\n')
                continue;
            ms.WriteByte(data[i]);
        }
        return ms.ToArray();
    }
}
