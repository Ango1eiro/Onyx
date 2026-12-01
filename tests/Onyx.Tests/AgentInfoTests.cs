using System.Text.Json;
using Onyx.Core;
using Onyx.Core.Vault;

namespace Onyx.Tests;

public sealed class AgentInfoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-ai-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "a.kdbx");
    public AgentInfoTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private VaultService NewVault()
    {
        var v = new VaultService();
        v.Create(DbPath, System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
        return v;
    }

    private static EntryEditModel Sample(bool ai) => new()
    {
        GroupPath = "ООО Ромашка", Title = "ЗУП тест", UserName = "Админ", Password = "test-pass-1",
        OneCServer = "srv1c.example", OneCBase = "zup_test", OneCVersion = "8.3.24.1548",
        CustomFields = [new() { Name = "MCP.URL", Value = "http://mcp.example/zup" },
                        new() { Name = "MCP.Token", Value = "test-token", IsProtected = true }],
        Tags = ["1С", "Тест"],
        AiAccess = ai,
    };

    [Fact]
    public void ReturnsAllDataIncludingSecretsWhenAllowed()
    {
        string id;
        using (var v = NewVault()) id = v.SaveEntry(Sample(ai: true));

        using var r = new VaultService();
        r.Open(DbPath, System.Text.Encoding.UTF8.GetBytes("p"));
        Assert.True(r.GetEntries().Single().AiAccess);
        using var doc = JsonDocument.Parse(r.GetAgentInfoJson(EntryRef.TryParseId(id)!));
        var root = doc.RootElement;
        Assert.Equal("ЗУП тест", root.GetProperty("title").GetString());
        Assert.Equal("ООО Ромашка", root.GetProperty("group").GetString());
        Assert.Equal("Админ", root.GetProperty("userName").GetString());
        Assert.Equal("test-pass-1", root.GetProperty("password").GetString());
        var onec = root.GetProperty("onec");
        Assert.Equal("server", onec.GetProperty("kind").GetString());
        Assert.Equal(@"srv1c.example\zup_test", onec.GetProperty("location").GetString());
        Assert.Equal("8.3.24.1548", onec.GetProperty("version").GetString());
        Assert.Equal("test-token", root.GetProperty("fields").GetProperty("MCP.Token").GetString());
        Assert.Equal("http://mcp.example/zup", root.GetProperty("fields").GetProperty("MCP.URL").GetString());
        Assert.False(root.GetProperty("fields").TryGetProperty(EntryFields.AiAccess, out _)); // служебное поле не дублируется
        Assert.False(root.TryGetProperty("rdp", out _));
    }

    [Fact]
    public void RefusesWithoutAiAccessAndDoesNotRevealPassword()
    {
        using var v = NewVault();
        var id = v.SaveEntry(Sample(ai: false));
        var ex = Assert.Throws<VaultException>(() => v.GetAgentInfoJson(EntryRef.TryParseId(id)!));
        Assert.Contains("ЗУП тест", ex.Message);
        Assert.DoesNotContain("test-pass-1", ex.Message);
    }

    [Fact]
    public void AiAccessIsStoredAsStandardStringAndCanBeTurnedOff()
    {
        using var v = NewVault();
        var id = v.SaveEntry(Sample(ai: true));
        var edit = v.GetForEdit(id);
        Assert.True(edit.AiAccess);
        Assert.DoesNotContain(edit.CustomFields, f => f.Name == EntryFields.AiAccess);
        edit.AiAccess = false;
        v.SaveEntry(edit);
        Assert.False(v.GetEntries().Single().AiAccess);
        Assert.Throws<VaultException>(() => v.GetAgentInfoJson(EntryRef.TryParseId(id)!));
    }

    [Fact]
    public void CopyKeepsAiAccess()
    {
        using var v = NewVault();
        var id = v.SaveEntry(Sample(ai: true));
        Assert.True(v.GetCopyForEdit(id).AiAccess);
    }

    [Theory]
    [InlineData("onyx://1c-designer/0123456789abcdef0123456789abcdef")]
    [InlineData("onyx://rdp/0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("  01234567-89ab-cdef-0123-456789abcdef ")]
    public void ParsesLinkOrId(string arg) =>
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF", AgentInfo.ParseTarget(arg)!.ToString());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("onyx://evil/0123456789abcdef0123456789abcdef")]
    [InlineData("not-an-id")]
    public void RejectsBadTargets(string? arg) => Assert.Null(AgentInfo.ParseTarget(arg));

    [Fact]
    public void AsciiModeEscapesCyrillic()
    {
        var json = AgentInfo.ToAscii(AgentInfo.Error("Onyx заблокирован"));
        Assert.All(json, ch => Assert.True(ch < 128));
        Assert.Equal("Onyx заблокирован", JsonDocument.Parse(json).RootElement.GetProperty("error").GetString());
    }
}

public class PathRegistrationTests
{
    [Theory]
    [InlineData("", @"C:\Tools\Onyx", @"C:\Tools\Onyx")]
    [InlineData(@"C:\A;C:\B", @"C:\Tools\Onyx", @"C:\A;C:\B;C:\Tools\Onyx")]
    [InlineData(@"C:\A;", @"C:\Tools\Onyx\", @"C:\A;C:\Tools\Onyx")]
    [InlineData(@"C:\A;c:\tools\onyx\;C:\B", @"C:\Tools\Onyx", @"C:\A;c:\tools\onyx\;C:\B")]
    public void AddsDirOnce(string path, string dir, string expected) =>
        Assert.Equal(expected, PathRegistration.Add(path, dir));

    [Fact]
    public void ShimsCallTheExeWithArgs()
    {
        var cmd = PathRegistration.CmdShim(@"G:\Tools\Программы\Onyx\Onyx.exe");
        Assert.Contains("\"G:\\Tools\\Программы\\Onyx\\Onyx.exe\" %* --ascii", cmd);
        Assert.StartsWith("@echo off", cmd);
        // До переключения на UTF-8 в файле только ASCII: cmd читает их в текущей кодовой странице.
        var beforeSwitch = cmd[..cmd.IndexOf("chcp 65001", StringComparison.Ordinal)];
        Assert.All(beforeSwitch, ch => Assert.True(ch < 128));
        Assert.EndsWith("exit /b %ONYX_RC%\r\n", cmd);
        var sh = PathRegistration.ShShim(@"G:\Tools\Программы\Onyx\Onyx.exe");
        Assert.StartsWith("#!/bin/sh\n", sh);
        Assert.Contains("exec \"/g/Tools/Программы/Onyx/Onyx.exe\" \"$@\"", sh);
        Assert.DoesNotContain("\r", sh);
        Assert.Equal("//nas/tools/Onyx.exe", PathRegistration.ToPosixPath(@"\\nas\tools\Onyx.exe"));
    }

    [Fact]
    public void RemovesOnlyOurDirAndKeepsOrderAndVariables()
    {
        var path = @"%USERPROFILE%\bin;G:\Old\Onyx;C:\B;g:\old\onyx\";
        Assert.Equal(@"%USERPROFILE%\bin;C:\B", PathRegistration.Remove(path, @"G:\Old\Onyx"));
        Assert.True(PathRegistration.Contains(path, @"g:\OLD\onyx"));
        Assert.False(PathRegistration.Contains(path, @"G:\Old"));
    }
}
