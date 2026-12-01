using Onyx.Core;
using Onyx.Core.OneC;
using Onyx.Core.Vault;

namespace Onyx.Tests;

public class OneCTargetTests
{
    private static OneCTarget Ok(string? server = null, string? baseName = null, string? path = null, string? url = null, string? version = null)
    {
        Assert.True(OneCTarget.TryCreate(server, baseName, path, url, version, out var t, out var err), err);
        return t!;
    }

    private static void Bad(string? server = null, string? baseName = null, string? path = null, string? url = null, string? version = null)
    {
        Assert.False(OneCTarget.TryCreate(server, baseName, path, url, version, out var t, out var err));
        Assert.Null(t);
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Theory]
    [InlineData("srv1c.example", "buh", @"srv1c.example\buh")]
    [InlineData("srv1c:1541", "Бухгалтерия_2024", @"srv1c:1541\Бухгалтерия_2024")]
    [InlineData("192.0.2.10:1541,192.0.2.11:1541", "zup", @"192.0.2.10:1541,192.0.2.11:1541\zup")]
    [InlineData("  srv  ", " buh prod ", @"srv\buh prod")]
    public void AcceptsServerBases(string server, string baseName, string location)
    {
        var t = Ok(server, baseName);
        Assert.Equal(OneCBaseKind.Server, t.Kind);
        Assert.Equal(location, t.Location);
        Assert.Equal($"/S\"{location}\"", t.LocationArgument);
    }

    [Theory]
    [InlineData("srv", "")]
    [InlineData("", "buh")]
    [InlineData("srv\" /P\"x", "buh")]
    [InlineData("srv", "buh\" /N\"admin")]
    [InlineData("srv /DumpIB", "buh")]
    [InlineData("srv:99999", "buh")]
    [InlineData("srv", "buh\\other")]
    [InlineData("-srv", "buh")]
    public void RejectsBadServerBases(string server, string baseName) => Bad(server, baseName);

    [Theory]
    [InlineData(@"C:\Базы\Бухгалтерия", @"C:\Базы\Бухгалтерия")]
    [InlineData(@"D:\1C\Buh\", @"D:\1C\Buh")]
    [InlineData(@"\\nas.example\bases\buh", @"\\nas.example\bases\buh")]
    public void AcceptsFileBases(string path, string location)
    {
        var t = Ok(path: path);
        Assert.Equal(OneCBaseKind.File, t.Kind);
        Assert.Equal(location, t.Location);
        Assert.Equal($"/F\"{location}\"", t.LocationArgument);
    }

    [Theory]
    [InlineData(@"Базы\Бухгалтерия")]
    [InlineData(@"C:\Базы\Бух"" /P""x")]
    [InlineData("C:\\Базы\nБух")]
    [InlineData(@"\\\bad")]
    public void RejectsBadFilePaths(string path) => Bad(path: path);

    [Fact]
    public void AcceptsWebBaseAndRejectsOtherSchemes()
    {
        var t = Ok(url: "https://1c.example/buh");
        Assert.Equal(OneCBaseKind.Web, t.Kind);
        Assert.Equal("/WS\"https://1c.example/buh\"", t.LocationArgument);
        Bad(url: "file:///C:/base");
        Bad(url: "https://1c.example/buh\" /P\"x");
        Bad(url: "1c.example/buh");
    }

    [Theory]
    [InlineData("8.3.24.1548", true)]
    [InlineData("8.5.1.100", true)]
    [InlineData("8.3", false)]
    [InlineData("..\\..\\Windows", false)]
    [InlineData("8.3.24.1548\\..\\..", false)]
    public void ChecksVersion(string version, bool valid)
    {
        Assert.Equal(valid, OneCTarget.TryCreate("srv", "buh", null, null, version, out var t, out _));
        if (valid) Assert.Equal(version, t!.Version);
    }

    [Fact]
    public void EmptyLocationIsNotA1CBase() => Bad();

    [Fact]
    public void ServerWinsOverPathWhenBothFilled() =>
        Assert.Equal(OneCBaseKind.Server, Ok("srv", "buh", @"C:\base").Kind);
}

public class OneCLauncherTests
{
    private static readonly OneCTarget Server = Make("srv1c.example", "buh");

    private static OneCTarget Make(string server, string baseName)
    {
        OneCTarget.TryCreate(server, baseName, null, null, null, out var t, out _);
        return t!;
    }

    [Fact]
    public void BuildsEnterpriseAndDesignerArguments()
    {
        Assert.Equal("ENTERPRISE /S\"srv1c.example\\buh\" /N\"Иванов\"",
            OneCLauncher.BuildArguments(OneCMode.Enterprise, Server, "Иванов", null));
        Assert.Equal("DESIGNER /S\"srv1c.example\\buh\" /N\"Иванов\"",
            OneCLauncher.BuildArguments(OneCMode.Designer, Server, " Иванов ", ""));
    }

    [Fact]
    public void PasswordIsAddedOnlyWhenGiven()
    {
        Assert.Equal("ENTERPRISE /S\"srv1c.example\\buh\" /N\"Иванов\" /P\"test-1c-pass\"",
            OneCLauncher.BuildArguments(OneCMode.Enterprise, Server, "Иванов", "test-1c-pass"));
        Assert.Equal("ENTERPRISE /S\"srv1c.example\\buh\"",
            OneCLauncher.BuildArguments(OneCMode.Enterprise, Server, "", "test-1c-pass"));
    }

    [Theory]
    [InlineData("Ива\"нов", null)]
    [InlineData("Иванов", "pa\"ss")]
    [InlineData("Иванов", "pa\nss")]
    public void RejectsQuotesInUserOrPassword(string user, string? password) =>
        Assert.Throws<OneCException>(() => OneCLauncher.BuildArguments(OneCMode.Enterprise, Server, user, password));

    [Fact]
    public void QuoteErrorDoesNotRevealPassword()
    {
        var ex = Assert.Throws<OneCException>(() => OneCLauncher.BuildArguments(OneCMode.Enterprise, Server, "u", "se\"cret"));
        Assert.DoesNotContain("se\"cret", ex.Message);
    }

    [Fact]
    public void FindsStarterOrExactVersion()
    {
        var root = Path.Combine(Path.GetTempPath(), "onyx-1c-" + Guid.NewGuid().ToString("N"));
        try
        {
            var starter = Path.Combine(root, "1cv8", "common", "1cestart.exe");
            var exact = Path.Combine(root, "1cv8", "8.3.24.1548", "bin", "1cv8.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(starter)!);
            Directory.CreateDirectory(Path.GetDirectoryName(exact)!);
            File.WriteAllText(starter, "");
            File.WriteAllText(exact, "");

            Assert.Equal(starter, OneCLauncher.FindExecutable(null, [root]));
            Assert.Equal(exact, OneCLauncher.FindExecutable("8.3.24.1548", [root]));
            var ex = Assert.Throws<OneCException>(() => OneCLauncher.FindExecutable("8.3.25.1000", [root]));
            Assert.Contains("8.3.25.1000", ex.Message);
            Assert.Throws<OneCException>(() => OneCLauncher.FindExecutable(null, [Path.Combine(root, "nothing")]));
        }
        finally { Directory.Delete(root, true); }
    }
}

public class OneCLinkTests
{
    [Theory]
    [InlineData("onyx://1c-enterprise/0123456789abcdef0123456789abcdef", LinkAction.OneCEnterprise)]
    [InlineData("onyx://1C-Designer/0123456789abcdef0123456789abcdef", LinkAction.OneCDesigner)]
    public void ParsesOneCActions(string raw, LinkAction action)
    {
        Assert.True(OnyxLink.TryParse(raw, out var link));
        Assert.Equal(action, link!.Action);
    }

    [Theory]
    [InlineData("onyx://1c/0123456789abcdef0123456789abcdef")]
    [InlineData("onyx://1c-config/0123456789abcdef0123456789abcdef")]
    public void RejectsUnknownOneCActions(string raw) => Assert.False(OnyxLink.TryParse(raw, out _));

    [Fact]
    public void BuildsOneCLinks()
    {
        const string id = "0123456789ABCDEF0123456789ABCDEF";
        Assert.Equal("onyx://1c-enterprise/0123456789abcdef0123456789abcdef", OnyxLink.Build(LinkAction.OneCEnterprise, id));
        Assert.Equal("onyx://1c-designer/0123456789abcdef0123456789abcdef", OnyxLink.Build(LinkAction.OneCDesigner, id));
    }
}

public sealed class OneCVaultTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-1cv-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "c.kdbx");
    public OneCVaultTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void StoresOneCFieldsAsKeePassStringsAndReadsThemBack()
    {
        string id;
        using (var v = new VaultService())
        {
            v.Create(DbPath, System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
            id = v.SaveEntry(new EntryEditModel
            {
                Title = "Бухгалтерия", UserName = "Иванов", Password = "x",
                OneCServer = "srv1c.example", OneCBase = "buh", OneCVersion = "8.3.24.1548", OneCAutoLogin = true,
            });
        }
        using var r = new VaultService();
        r.Open(DbPath, System.Text.Encoding.UTF8.GetBytes("p"));
        var s = r.GetEntries().Single();
        Assert.True(s.HasOneC);
        Assert.Equal(EntryKind.OneC, s.Kind);
        Assert.Equal(@"srv1c.example\buh", s.OneCLocation);
        Assert.Equal(@"srv1c.example\buh", s.Subtitle);
        Assert.True(s.OneCAutoLogin);
        Assert.Empty(s.CustomFields); // поля 1С не дублируются в дополнительных

        var edit = r.GetForEdit(id);
        Assert.Equal("8.3.24.1548", edit.OneCVersion);
        edit.OneCAutoLogin = false;
        r.SaveEntry(edit);
        Assert.False(r.GetEntries().Single().OneCAutoLogin);
    }

    [Fact]
    public void CopyGetsAllFieldsExceptFavoriteAndBecomesSeparateEntry()
    {
        using var v = new VaultService();
        v.Create(DbPath, System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
        var id = v.SaveEntry(new EntryEditModel
        {
            GroupPath = "Клиент", Title = "Бухгалтерия", UserName = "Иванов", Password = "test-pass", Notes = "заметка",
            OneCServer = "srv1c.example", OneCBase = "buh", OneCAutoLogin = true,
            CustomFields = [new() { Name = "PIN", Value = "1234", IsProtected = true }],
            Tags = ["1С", EntryTags.Favorite],
        });

        var copy = v.GetCopyForEdit(id);
        Assert.Null(copy.Id);
        Assert.Equal("Бухгалтерия (копия)", copy.Title);
        Assert.Equal(["1С"], copy.Tags);
        Assert.Equal("test-pass", copy.Password);
        Assert.Equal("1234", copy.CustomFields.Single().Value);
        Assert.Single(v.GetEntries()); // пока не сохранили — копии нет

        copy.OneCBase = "zup";
        var copyId = v.SaveEntry(copy);
        Assert.NotEqual(id, copyId);
        var saved = v.GetEntries().Single(e => e.Id == copyId);
        Assert.Equal("Клиент", saved.GroupPath);
        Assert.Equal(@"srv1c.example\zup", saved.OneCLocation);
        Assert.True(saved.OneCAutoLogin);
        Assert.False(saved.IsFavorite);
        Assert.Equal(@"srv1c.example\buh", v.GetEntries().Single(e => e.Id == id).OneCLocation);
        Assert.Equal("test-pass", v.GetPassword(copyId).ReadString());
    }

    [Fact]
    public void RejectsInvalidOneCFieldsOnSave()
    {
        using var v = new VaultService();
        v.Create(DbPath, System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
        Assert.Throws<VaultException>(() => v.SaveEntry(new EntryEditModel { Title = "E", OneCServer = "srv" }));
        Assert.Throws<VaultException>(() => v.SaveEntry(new EntryEditModel { Title = "E", OneCPath = "relative\\path" }));
        Assert.Throws<VaultException>(() => v.SaveEntry(new EntryEditModel { Title = "E", OneCServer = "s", OneCBase = "b", OneCVersion = "8.3" }));
    }

    [Fact]
    public void VersionAndLoginModeAreDroppedWithoutLocation()
    {
        using var v = new VaultService();
        v.Create(DbPath, System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
        var id = v.SaveEntry(new EntryEditModel { Title = "E", OneCVersion = "8.3.24.1548", OneCAutoLogin = true });
        var edit = v.GetForEdit(id);
        Assert.Equal("", edit.OneCVersion);
        Assert.False(edit.OneCAutoLogin);
    }
}
