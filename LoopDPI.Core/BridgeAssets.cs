using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace LoopDPI.Core;

/// <summary>
/// Embedded Python header bridge scripts (pkg_header.py + pkgviewer.py).
/// Shipped builds carry no loose .py files: both scripts are stored
/// gzip-compressed and XOR-masked with a split key as assembly resources,
/// and extracted on demand to a per-user cache directory only when the
/// bridge is actually used (Python + mkpfs present).
/// This is obfuscation, not cryptography - see README "Semi-closed source".
/// Keep the key and packing format in sync with tools/pack_bridge.py.
/// Embedded snapshot: pkg_header.py from library/pkg_header.py
/// (sha256 483319fa578442995d33cfab359547c6a1e402da02349e398db35e5fd1f1656a);
/// pkgviewer.py from Loopayeh/pkg-viewer v1.20.6-pre2
/// (sha256 845c852a69e6dfd8d60fcd326af0f77fcaebc1153ef1eb4c6d738ee3a5a8db1e).
/// </summary>
public static class BridgeAssets
{
    public const string HeaderScriptName = "pkg_header.py";
    public const string ParserScriptName = "pkgviewer.py";
    public const string HeaderResourceName = "LoopDPI.Core.Bridge.pkg_header";
    public const string ParserResourceName = "LoopDPI.Core.Bridge.pkgviewer";

    // Split key: the packing key is derived from both halves at runtime.
    private static readonly byte[] KeyA =
    {
        0x4C, 0x6F, 0x6F, 0x70, 0x61, 0x79, 0x65, 0x68,
        0x2D, 0x42, 0x72, 0x69, 0x64, 0x67, 0x65, 0x31,
    };
    private static readonly byte[] KeyB =
    {
        0x37, 0x11, 0x5A, 0x2C, 0x0B, 0x63, 0x44, 0x19,
        0x7E, 0x22, 0x31, 0x55, 0x0A, 0x48, 0x5C, 0x66,
    };

    private static readonly object Gate = new();

    private static byte[] BuildKey()
    {
        var key = new byte[KeyA.Length];
        for (int i = 0; i < key.Length; i++)
            key[i] = (byte)(KeyA[i] ^ KeyB[(i * 5 + 3) % KeyB.Length]);
        return key;
    }

    private static byte[] Unpack(byte[] packed)
    {
        byte[] key = BuildKey();
        byte[] z = new byte[packed.Length];
        for (int i = 0; i < z.Length; i++)
            z[i] = (byte)(packed[i] ^ key[i % key.Length]);
        using var input = new MemoryStream(z, writable: false);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return output.ToArray();
    }

    private static byte[]? ReadResource(string name)
    {
        try
        {
            using var s = typeof(BridgeAssets).Assembly.GetManifestResourceStream(name);
            if (s == null)
                return null;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static string ResourceFor(string fileName) => fileName switch
    {
        HeaderScriptName => HeaderResourceName,
        ParserScriptName => ParserResourceName,
        _ => "",
    };

    /// <summary>
    /// Decoded script bytes for tests/tools. Returns null for unknown names,
    /// missing resources or corrupt data.
    /// </summary>
    public static byte[]? GetScriptBytes(string fileName)
    {
        string resource = ResourceFor(fileName);
        if (resource.Length == 0)
            return null;
        try
        {
            byte[]? packed = ReadResource(resource);
            return packed == null ? null : Unpack(packed);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Per-user cache root for the extracted bridge scripts.</summary>
    public static string DefaultCacheRoot()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(local))
                    return Path.Combine(local, "PKG Sender", "bridge");
            }
            else
            {
                string? xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                if (!string.IsNullOrWhiteSpace(xdg))
                    return Path.Combine(xdg.Trim(), "pkg-sender", "bridge");
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                    return Path.Combine(home, ".cache", "pkg-sender", "bridge");
            }
        }
        catch
        {
        }
        return Path.Combine(Path.GetTempPath(), "pkgsender-bridge");
    }

    /// <summary>
    /// Extract the embedded bridge scripts to a per-user cache directory and
    /// return the full path of pkg_header.py (pkgviewer.py lands next to it,
    /// where pkg_header.py looks for it). Returns null on any failure.
    /// Call only when the Python bridge is actually being used.
    /// </summary>
    public static string? EnsureExtracted(string? cacheRoot = null)
    {
        lock (Gate)
        {
            try
            {
                byte[]? headerPacked = ReadResource(HeaderResourceName);
                byte[]? parserPacked = ReadResource(ParserResourceName);
                if (headerPacked == null || parserPacked == null)
                    return null;
                byte[] header = Unpack(headerPacked);
                byte[] parser = Unpack(parserPacked);
                if (header.Length == 0 || parser.Length == 0)
                    return null;

                string root = string.IsNullOrWhiteSpace(cacheRoot) ? DefaultCacheRoot() : cacheRoot!;
                string dir = Path.Combine(root, ContentId(headerPacked, parserPacked));
                Directory.CreateDirectory(dir);
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(dir,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                    catch
                    {
                    }
                }
                string headerPath = Path.Combine(dir, HeaderScriptName);
                WriteAtomic(headerPath, header);
                WriteAtomic(Path.Combine(dir, ParserScriptName), parser);
                return File.Exists(headerPath) ? headerPath : null;
            }
            catch
            {
                return null;
            }
        }
    }

    private static string ContentId(byte[] a, byte[] b)
    {
        using var sha = SHA256.Create();
        byte[] ha = sha.ComputeHash(a);
        byte[] hb = sha.ComputeHash(b);
        return Convert.ToHexString(ha.AsSpan(0, 6)).ToLowerInvariant()
             + Convert.ToHexString(hb.AsSpan(0, 6)).ToLowerInvariant();
    }

    private static void WriteAtomic(string path, byte[] data)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length == data.Length)
                return;
        }
        catch
        {
        }
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, data);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                }
            }
            try
            {
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                // Another process may have placed the identical file first.
                if (!File.Exists(path))
                    throw;
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch
            {
            }
        }
    }
}
