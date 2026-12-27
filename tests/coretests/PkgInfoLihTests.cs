using System;
using System.IO;
using System.Text;
using LoopDPI.Core;
using Xunit;

namespace LoopDPI.Core.Tests;

public class PkgInfoLihTests
{
    private const string ContentId = "EP1805-PPSA12544_00-HKSILKSONGPS5000";

    private static byte[] PutBe32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24);
        b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8);
        b[o + 3] = (byte)v;
        return b;
    }

    private static byte[] PutLe64(byte[] b, int o, ulong v)
    {
        for (int i = 0; i < 8; i++)
            b[o + i] = (byte)(v >> (8 * i));
        return b;
    }

    /// <summary>Minimal synthetic LIH wrapper + CNT with param.json only.</summary>
    private static byte[] BuildSyntheticLih(uint contentFlags = 0x4A420000, string? jsonOverride = null)
    {
        string json = jsonOverride ?? "{\"contentId\":\"" + ContentId + "\",\"contentVersion\":\"01.000.011\"," +
                      "\"localizedParameters\":{\"defaultLanguage\":\"en-GB\",\"en-GB\":{\"titleName\":\"Hollow Knight: Silksong\"}}," +
                      "\"titleId\":\"PPSA12544\",\"originContentVersion\":\"01.000.010\"}";
        byte[] pj = Encoding.UTF8.GetBytes(json);

        const int cntBase = 0x1000;
        const int tableOff = 0x5A0;
        const int dataOff = tableOff + 0x40;
        byte[] cnt = new byte[0x1000];
        cnt[0] = 0x7F; cnt[1] = (byte)'C'; cnt[2] = (byte)'N'; cnt[3] = (byte)'T';
        PutBe32(cnt, 0x10, 1);
        PutBe32(cnt, 0x18, tableOff);
        Encoding.ASCII.GetBytes(ContentId).CopyTo(cnt, 0x40);
        PutBe32(cnt, 0x78, contentFlags);
        // Entry 0: id 0x2000 (param.json), data at CNT+dataOff.
        PutBe32(cnt, tableOff + 0x00, 0x2000);
        PutBe32(cnt, tableOff + 0x10, dataOff);
        PutBe32(cnt, tableOff + 0x14, (uint)pj.Length);
        pj.CopyTo(cnt, dataOff);

        byte[] file = new byte[cntBase + cnt.Length];
        file[0] = 0x7F; file[1] = (byte)'L'; file[2] = (byte)'I'; file[3] = (byte)'H';
        file[6] = 1; // LIH version 1
        PutLe64(file, 0x30, cntBase);
        cnt.CopyTo(file, cntBase);
        return file;
    }

    [Fact]
    public void Read_LihDeltaUpdate_ParsesMetadataAndMarksPatch()
    {
        byte[] file = BuildSyntheticLih();
        using var ms = new MemoryStream(file);
        var info = PkgReader.Read(ms);

        Assert.NotNull(info);
        Assert.Equal("PS5", info!.Platform);
        Assert.Equal("Hollow Knight: Silksong", info.Title);
        Assert.Equal("PPSA12544", info.TitleId);
        Assert.Equal(ContentId, info.ContentId);
        Assert.Equal("01.000.011", info.Version);
        Assert.Equal("gp", info.ContentType);
        Assert.False(info.IsDlc);
        Assert.Equal(file.Length, info.PackageSize);
        Assert.Contains("Update", info.Description);
    }

    [Fact]
    public void Read_LihFullGameBackportWithoutPatchMarkers_IsNotPatch()
    {
        // LIH wrapper alone must not mark a package as an update: full-game
        // scene backports use LIH too and have no patch flag/originContentVersion.
        string json = "{\"contentId\":\"" + ContentId + "\",\"contentVersion\":\"01.000.010\"," +
                      "\"localizedParameters\":{\"defaultLanguage\":\"en-GB\",\"en-GB\":{\"titleName\":\"Hollow Knight: Silksong\"}}," +
                      "\"titleId\":\"PPSA12544\"}";
        byte[] file = BuildSyntheticLih(contentFlags: 0x0A020000, jsonOverride: json);
        using var ms = new MemoryStream(file);
        var info = PkgReader.Read(ms);

        Assert.NotNull(info);
        Assert.Equal("", info!.ContentType);
        Assert.DoesNotContain("Update", info.Description);
    }

    [Fact]
    public void Read_LihWithOriginVersionButNoFlag_StillMarksPatch()
    {
        byte[] file = BuildSyntheticLih(contentFlags: 0x0A020000);
        using var ms = new MemoryStream(file);
        var info = PkgReader.Read(ms);

        Assert.NotNull(info);
        Assert.Equal("gp", info!.ContentType);
    }

    [Fact]
    public void Read_TruncatedLih_ReturnsNull()
    {
        byte[] file = BuildSyntheticLih();
        using var ms = new MemoryStream(file, 0, 0x200);
        var info = PkgReader.Read(ms);
        Assert.Null(info);
    }
}
