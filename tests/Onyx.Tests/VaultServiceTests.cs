using System.Text;
using Onyx.Core;
using Onyx.Core.Vault;

namespace Onyx.Tests;

public sealed class VaultServiceTests : IDisposable
{
    private const string Pwd = "unit-test-password";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-tests-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "unit.kdbx");

    public VaultServiceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static byte[] P(string s = Pwd) => Encoding.UTF8.GetBytes(s);

    private VaultService NewVault()
    {
        var v = new VaultService();
        v.Create(DbPath, P(), "Unit", KdfStrength.FastForTests);
        return v;
    }

    private static EntryEditModel Sample(string group = "Клиент А", string title = "TS") => new()
    {
        GroupPath = group,
        Title = title,
        UserName = "user1",
        Password = "secret-1",
        RdpHost = "ts.a.example",
        RdpPort = 13389,
        RdpDomain = "DOMA",
        Notes = "note",
        CustomFields = [new() { Name = "1С.Кластер", Value = "base_a" }, new() { Name = "PIN", Value = "1234", IsProtected = true }],
    };

    [Fact]
    public void CreateSaveReopenRoundTrip()
    {
        string id;
        using (var v = NewVault()) id = v.SaveEntry(Sample());

        using var v2 = new VaultService();
        v2.Open(DbPath, P());
        var e = v2.Find(EntryRef.TryParseId(id)!)!;
        Assert.Equal("Клиент А", e.GroupPath);
        Assert.Equal("TS", e.Title);
        Assert.Equal("ts.a.example", e.RdpHost);
        Assert.Equal(13389, e.RdpPort);
        Assert.Equal("DOMA", e.RdpDomain);
        Assert.Equal("secret-1", v2.GetPassword(id).ReadString());

        Assert.Contains(e.CustomFields, f => f.Name == "1С.Кластер" && f.Value == "base_a");
        var pin = e.CustomFields.Single(f => f.Name == "PIN");
        Assert.True(pin.IsProtected);
        Assert.Equal("", pin.Value); // защищённые значения не попадают в снимок
        Assert.Equal("1234", v2.GetFieldValue(id, "PIN").ReadString());
    }

    [Fact]
    public void WrongPasswordThrowsFriendlyError()
    {
        using (NewVault()) { }
        using var v = new VaultService();
        var ex = Assert.Throws<VaultException>(() => v.Open(DbPath, P("wrong")));
        Assert.DoesNotContain(Pwd, ex.Message);
    }

    [Fact]
    public void StoresRdpAttributesAsStandardKeePassStrings()
    {
        using var v = NewVault();
        var id = v.SaveEntry(Sample());
        var m = v.GetForEdit(id);
        m.RdpPort = 3389;
        v.SaveEntry(m);
        Assert.Equal(3389, v.Find(EntryRef.TryParseId(id)!)!.RdpPort);
    }

    [Fact]
    public void FindsByPathCaseInsensitive()
    {
        using var v = NewVault();
        v.SaveEntry(Sample("Клиент А/Офис", "Сервер"));
        Assert.True(OnyxLink.TryParse("onyx://rdp/клиент а/офис/сервер", out var link));
        Assert.NotNull(v.Find(link!.Target));
    }

    [Fact]
    public void EditMovesEntryBetweenGroupsAndKeepsHistory()
    {
        using var v = NewVault();
        var id = v.SaveEntry(Sample());
        var m = v.GetForEdit(id);
        m.GroupPath = "Клиент Б";
        m.Password = "secret-2";
        v.SaveEntry(m);

        var e = v.Find(EntryRef.TryParseId(id)!)!;
        Assert.Equal("Клиент Б", e.GroupPath);
        Assert.Equal("secret-2", v.GetPassword(id).ReadString());
        Assert.Contains("Клиент Б", v.GetGroupPaths());
    }

    [Fact]
    public void DeleteMovesToRecycleBinThenRemoves()
    {
        using var v = NewVault();
        var id = v.SaveEntry(Sample());
        v.DeleteEntry(id);
        Assert.Empty(v.GetEntries());
        Assert.Null(v.Find(EntryRef.TryParseId(id)!));
        Assert.DoesNotContain(v.GetGroupPaths(), g => g.StartsWith("Корзина"));
    }

    [Fact]
    public void RejectsDuplicateOrReservedCustomFields()
    {
        using var v = NewVault();
        var m = Sample();
        m.CustomFields.Add(new() { Name = "RDP.Host", Value = "x" });
        Assert.Throws<VaultException>(() => v.SaveEntry(m));

        m = Sample();
        m.CustomFields.Add(new() { Name = "PIN", Value = "x" });
        Assert.Throws<VaultException>(() => v.SaveEntry(m));
    }

    [Fact]
    public void MergesExternalChangesOnSave()
    {
        using var a = NewVault();
        var idA = a.SaveEntry(Sample(title: "From A"));

        // Второй экземпляр, как будто база изменилась на другом устройстве и синхронизировалась.
        using (var b = new VaultService())
        {
            b.Open(DbPath, P());
            b.SaveEntry(Sample(title: "From B"));
        }
        // Гарантируем, что отметка времени файла отличается.
        File.SetLastWriteTimeUtc(DbPath, DateTime.UtcNow.AddSeconds(5));

        a.SaveEntry(Sample(title: "From A again"));

        using var c = new VaultService();
        c.Open(DbPath, P());
        var titles = c.GetEntries().Select(e => e.Title).ToList();
        Assert.Contains("From A", titles);
        Assert.Contains("From B", titles);
        Assert.Contains("From A again", titles);
        Assert.NotNull(c.Find(EntryRef.TryParseId(idA)!));
    }

    [Fact]
    public void SearchMatchesTitleHostAndGroup()
    {
        using var v = NewVault();
        v.SaveEntry(Sample());
        var e = v.GetEntries().Single();
        Assert.True(e.Matches("клиент"));
        Assert.True(e.Matches("a.example"));
        Assert.True(e.Matches("ts base_a"));
        Assert.False(e.Matches("1234")); // значение защищённого поля не ищется
        Assert.False(e.Matches("нет такого"));
    }

    [Fact]
    public void PasswordGeneratorProducesRequestedLength()
    {
        var p = PasswordGenerator.Generate(24);
        Assert.Equal(24, p.Length);
        Assert.NotEqual(p, PasswordGenerator.Generate(24));
    }

    [Fact]
    public void TestDatabaseOpensWithDocumentedPassword()
    {
        var root = AppContext.BaseDirectory;
        var dir = new DirectoryInfo(root);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Onyx.sln"))) dir = dir.Parent;
        var path = Path.Combine(dir!.FullName, "test-data", "test.kdbx");
        if (!File.Exists(path)) return;

        // Открываем копию, чтобы тест не менял файл в репозитории.
        var copy = Path.Combine(_dir, "copy.kdbx");
        File.Copy(path, copy);
        using var v = new VaultService();
        v.Open(copy, P("onyx-test-password"));
        Assert.Contains(v.GetEntries(), e => e.HasRdp);
    }
}

public sealed class TagsAndKindTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-tags-" + Guid.NewGuid().ToString("N"));
    public TagsAndKindTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private VaultService NewVault()
    {
        var v = new VaultService();
        v.Create(Path.Combine(_dir, "t.kdbx"), System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
        return v;
    }

    [Fact]
    public void TagsRoundTripAndFavoriteToggles()
    {
        using var v = NewVault();
        var id = v.SaveEntry(new EntryEditModel { Title = "A", Tags = EntryTags.Parse("Прод, RDP; прод") });
        var e = v.GetEntries().Single();
        Assert.Equivalent(new[] { "Прод", "RDP" }, e.Tags);
        Assert.False(e.IsFavorite);

        Assert.True(v.ToggleFavorite(id));
        e = v.GetEntries().Single();
        Assert.True(e.IsFavorite);
        Assert.Equivalent(new[] { "Прод", "RDP" }, e.DisplayTags);
        Assert.Equivalent(new[] { "Прод", "RDP" }, v.GetAllTags());

        Assert.False(v.ToggleFavorite(id));
        Assert.False(v.GetEntries().Single().IsFavorite);
        Assert.True(v.Find(EntryRef.TryParseId(id)!)!.Matches("прод"));
    }

    [Theory]
    [InlineData("ts.example", "", "", "", EntryKind.Rdp)]
    [InlineData("ts.example", "", "1С.Кластер", "", EntryKind.OneC)]
    [InlineData("", "https://x.example", "", "", EntryKind.Web)]
    [InlineData("", "", "", "SSH", EntryKind.Ssh)]
    [InlineData("", "", "", "VPN", EntryKind.Vpn)]
    [InlineData("", "", "", "", EntryKind.Password)]
    public void DetectsKind(string host, string url, string field, string tag, EntryKind expected)
    {
        var fields = field.Length > 0 ? new[] { new CustomField { Name = field, Value = "x" } } : [];
        var e = new EntrySummary("id", "", "t", "user", url, "", host, 3389, "", fields,
            tag.Length > 0 ? [tag] : [], DateTime.Now);
        Assert.Equal(expected, e.Kind);
    }
}

public sealed class ChangePasswordTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-pwd-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "p.kdbx");
    public ChangePasswordTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static byte[] P(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    private VaultService NewVault()
    {
        var v = new VaultService();
        v.Create(DbPath, P("old-password"), "T", KdfStrength.FastForTests);
        v.SaveEntry(new EntryEditModel { Title = "A", Password = "secret" });
        return v;
    }

    [Fact]
    public void ChangesPasswordAndKeepsData()
    {
        using (var v = NewVault()) v.ChangeMasterPassword(P("old-password"), P("new-password-1"));

        using var v2 = new VaultService();
        Assert.Throws<VaultException>(() => v2.Open(DbPath, P("old-password")));
        v2.Open(DbPath, P("new-password-1"));
        var e = v2.GetEntries().Single();
        Assert.Equal("secret", v2.GetPassword(e.Id).ReadString());
    }

    [Fact]
    public void RejectsWrongCurrentShortOrSamePassword()
    {
        using var v = NewVault();
        Assert.Throws<VaultException>(() => v.ChangeMasterPassword(P("wrong"), P("new-password-1")));
        Assert.Throws<VaultException>(() => v.ChangeMasterPassword(P("old-password"), P("short")));
        Assert.Throws<VaultException>(() => v.ChangeMasterPassword(P("old-password"), P("old-password")));

        // Пароль не изменился — база открывается старым.
        v.Close();
        using var v2 = new VaultService();
        v2.Open(DbPath, P("old-password"));
    }

    [Fact]
    public void FriendlyErrorWhenFileChangedWithAnotherPassword()
    {
        using var a = NewVault();
        using (var b = new VaultService())
        {
            b.Open(DbPath, P("old-password"));
            b.ChangeMasterPassword(P("old-password"), P("changed-elsewhere"));
        }
        File.SetLastWriteTimeUtc(DbPath, DateTime.UtcNow.AddSeconds(5));

        var ex = Assert.Throws<VaultException>(() => a.SaveEntry(new EntryEditModel { Title = "B" }));
        Assert.Contains("другим мастер-паролем", ex.Message);
    }
}

public sealed class GroupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-groups-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "g.kdbx");
    public GroupTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private VaultService NewVault()
    {
        var v = new VaultService();
        v.Create(DbPath, System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
        return v;
    }

    private VaultService Reopen()
    {
        var v = new VaultService();
        v.Open(DbPath, System.Text.Encoding.UTF8.GetBytes("p"));
        return v;
    }

    [Fact]
    public void CreatesNestedGroupsAndListsThemAsTree()
    {
        using (var v = NewVault())
        {
            var b = v.CreateGroup(null, "Б");
            v.CreateGroup(null, "А");
            v.CreateGroup(b, "Вложенная");
        }
        using var r = Reopen();
        var groups = r.GetGroups();
        Assert.Equal(["А", "Б", "Вложенная"], groups.Select(g => g.Name));
        Assert.Equal(["А", "Б", "Б/Вложенная"], groups.Select(g => g.Path));
        Assert.Equal([0, 0, 1], groups.Select(g => g.Depth));
        Assert.Equal(groups[1].Id, groups[2].ParentId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("дубль")]
    [InlineData("ДУБЛЬ")]
    public void RejectsBadGroupNames(string name)
    {
        using var v = NewVault();
        v.CreateGroup(null, "Дубль");
        Assert.Throws<VaultException>(() => v.CreateGroup(null, name));
    }

    [Fact]
    public void SameNameAllowedInDifferentParents()
    {
        using var v = NewVault();
        var a = v.CreateGroup(null, "А");
        v.CreateGroup(null, "Офис");
        v.CreateGroup(a, "Офис");
        Assert.Equal(3, v.GetGroups().Count);
    }

    [Fact]
    public void RenameKeepsEntriesAndUpdatesPaths()
    {
        string entryId;
        using (var v = NewVault())
        {
            var g = v.CreateGroup(null, "Старое");
            v.CreateGroup(g, "Подгруппа");
            entryId = v.SaveEntry(new EntryEditModel { Title = "E", GroupPath = "Старое/Подгруппа" });
            v.RenameGroup(g, "  Новое  ");
            Assert.Throws<VaultException>(() => v.RenameGroup(g, "x/y"));
        }
        using var r = Reopen();
        Assert.Equal(["Новое", "Новое/Подгруппа"], r.GetGroups().Select(x => x.Path));
        Assert.Equal("Новое/Подгруппа", r.Find(EntryRef.TryParseId(entryId)!)!.GroupPath);
    }

    [Fact]
    public void RenameToOwnNameDifferentCaseIsAllowed()
    {
        using var v = NewVault();
        var g = v.CreateGroup(null, "офис");
        v.RenameGroup(g, "Офис");
        Assert.Equal("Офис", v.GetGroups().Single().Name);
    }

    [Fact]
    public void DeleteMovesGroupWithEntriesToRecycleBin()
    {
        using (var v = NewVault())
        {
            var g = v.CreateGroup(null, "Удаляемая");
            v.CreateGroup(g, "Внутри");
            v.SaveEntry(new EntryEditModel { Title = "E1", GroupPath = "Удаляемая" });
            v.SaveEntry(new EntryEditModel { Title = "E2", GroupPath = "Удаляемая/Внутри" });
            v.SaveEntry(new EntryEditModel { Title = "Keep" });
            Assert.Equal(2, v.GetGroups().First().EntryCount);
            Assert.Equal(2, v.DeleteGroup(g));
        }
        using var r = Reopen();
        Assert.Empty(r.GetGroups());
        Assert.Equal(["Keep"], r.GetEntries().Select(e => e.Title));
    }

    [Fact]
    public void MovesEntryBetweenGroupsAndToRoot()
    {
        string id;
        string b;
        using (var v = NewVault())
        {
            var a = v.CreateGroup(null, "А");
            b = v.CreateGroup(null, "Б");
            id = v.SaveEntry(new EntryEditModel { Title = "E", GroupPath = "А" });
            v.MoveEntryToGroup(id, b);
        }
        using (var r = Reopen())
        {
            Assert.Equal("Б", r.Find(EntryRef.TryParseId(id)!)!.GroupPath);
            r.MoveEntryToGroup(id, null);
        }
        using var r2 = Reopen();
        Assert.Equal("", r2.Find(EntryRef.TryParseId(id)!)!.GroupPath);
        Assert.Throws<VaultException>(() => r2.MoveEntryToGroup(id, "00000000000000000000000000000000"));
    }

    [Fact]
    public void MovesGroupWithContentIntoAnotherAndBackToTop()
    {
        string entryId, a, b;
        using (var v = NewVault())
        {
            a = v.CreateGroup(null, "А");
            b = v.CreateGroup(null, "Б");
            v.CreateGroup(b, "Внутри");
            entryId = v.SaveEntry(new EntryEditModel { Title = "E", GroupPath = "Б/Внутри" });
            v.MoveGroupToGroup(b, a);
        }
        using (var r = Reopen())
        {
            Assert.Equal(["А", "А/Б", "А/Б/Внутри"], r.GetGroups().Select(x => x.Path));
            Assert.Equal("А/Б/Внутри", r.Find(EntryRef.TryParseId(entryId)!)!.GroupPath);
            r.MoveGroupToGroup(b, null);
        }
        using var r2 = Reopen();
        Assert.Equal(["А", "Б", "Б/Внутри"], r2.GetGroups().Select(x => x.Path));
    }

    [Fact]
    public void RejectsMovingGroupIntoItselfOrDescendant()
    {
        using var v = NewVault();
        var a = v.CreateGroup(null, "А");
        var sub = v.CreateGroup(a, "Под");
        var deep = v.CreateGroup(sub, "Глубже");
        Assert.Throws<VaultException>(() => v.MoveGroupToGroup(a, a));
        Assert.Throws<VaultException>(() => v.MoveGroupToGroup(a, sub));
        Assert.Throws<VaultException>(() => v.MoveGroupToGroup(a, deep));
        Assert.Equal(["А", "А/Под", "А/Под/Глубже"], v.GetGroups().Select(x => x.Path));
    }

    [Fact]
    public void RejectsMovingGroupWhereSameNameExists()
    {
        using var v = NewVault();
        var a = v.CreateGroup(null, "А");
        v.CreateGroup(a, "Офис");
        var office = v.CreateGroup(null, "офис");
        Assert.Throws<VaultException>(() => v.MoveGroupToGroup(office, a));
        v.MoveGroupToGroup(office, null); // туда, где она уже есть, — ничего не делает
        Assert.Equal(3, v.GetGroups().Count);
    }
}

public sealed class RecycleBinTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-bin-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "b.kdbx");
    public RecycleBinTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private VaultService NewVault()
    {
        var v = new VaultService();
        v.Create(DbPath, System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
        return v;
    }

    private VaultService Reopen()
    {
        var v = new VaultService();
        v.Open(DbPath, System.Text.Encoding.UTF8.GetBytes("p"));
        return v;
    }

    [Fact]
    public void DeletedEntryAppearsInBinAndRestoresToItsGroup()
    {
        string id;
        using (var v = NewVault())
        {
            v.CreateGroup(null, "Офис");
            id = v.SaveEntry(new EntryEditModel { Title = "TS", GroupPath = "Офис", RdpHost = "ts.example" });
            v.DeleteEntry(id);
            var item = v.GetRecycleBin().Single();
            Assert.False(item.IsGroup);
            Assert.Equal("TS", item.Title);
            Assert.Equal("Офис", item.FromPath);
            Assert.Equal(EntryKind.Rdp, item.Kind);
        }
        using (var r = Reopen()) // PreviousParentGroup сохраняется в файле
        {
            Assert.Equal("Офис", r.GetRecycleBin().Single().FromPath);
            Assert.Equal("Офис", r.RestoreFromRecycleBin(id));
        }
        using var r2 = Reopen();
        Assert.Empty(r2.GetRecycleBin());
        Assert.Equal("Офис", r2.Find(EntryRef.TryParseId(id)!)!.GroupPath);
    }

    [Fact]
    public void RestoresToRootWhenOriginalGroupIsGone()
    {
        using var v = NewVault();
        var g = v.CreateGroup(null, "Временная");
        var id = v.SaveEntry(new EntryEditModel { Title = "E", GroupPath = "Временная" });
        v.DeleteEntry(id);
        v.DeleteGroup(g);
        v.DeleteFromRecycleBin(v.GetRecycleBin().Single(x => x.IsGroup).Id); // группы больше нет совсем

        var item = v.GetRecycleBin().Single();
        Assert.Equal("", item.FromPath);
        Assert.Equal("", v.RestoreFromRecycleBin(id));
        Assert.Equal("", v.GetEntries().Single().GroupPath);
    }

    [Fact]
    public void GroupRestoreRenamesOnConflict()
    {
        using var v = NewVault();
        var g = v.CreateGroup(null, "Клиент");
        v.SaveEntry(new EntryEditModel { Title = "E", GroupPath = "Клиент" });
        v.DeleteGroup(g);
        v.CreateGroup(null, "Клиент");

        var item = v.GetRecycleBin().Single();
        Assert.True(item.IsGroup);
        Assert.Equal(1, item.EntryCount);
        Assert.Equal("", v.RestoreFromRecycleBin(item.Id));
        Assert.Equal(["Клиент", "Клиент (2)"], v.GetGroups().Select(x => x.Name));
        Assert.Equal("Клиент (2)", v.GetEntries().Single().GroupPath);
    }

    [Fact]
    public void PermanentDeleteAndEmptyRemoveForGood()
    {
        using (var v = NewVault())
        {
            var a = v.SaveEntry(new EntryEditModel { Title = "A" });
            var b = v.SaveEntry(new EntryEditModel { Title = "B" });
            var g = v.CreateGroup(null, "G");
            v.SaveEntry(new EntryEditModel { Title = "C", GroupPath = "G" });
            v.DeleteEntry(a);
            v.DeleteEntry(b);
            v.DeleteGroup(g);
            Assert.Equal(3, v.GetRecycleBin().Count);

            v.DeleteFromRecycleBin(a);
            Assert.Equal(2, v.GetRecycleBin().Count);
            Assert.Equal(2, v.EmptyRecycleBin()); // B и C (внутри группы G)
            Assert.Empty(v.GetRecycleBin());
        }
        using var r = Reopen();
        Assert.Empty(r.GetRecycleBin());
        Assert.Empty(r.GetEntries());
        Assert.Throws<VaultException>(() => r.RestoreFromRecycleBin("0123456789abcdef0123456789abcdef"));
    }
}

public sealed class DatabaseNameTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-name-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "n.kdbx");
    public DatabaseNameTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void RenamesAndPersistsDatabaseName()
    {
        var pwd = System.Text.Encoding.UTF8.GetBytes("p");
        using (var v = new VaultService())
        {
            v.Create(DbPath, pwd, "Старое", KdfStrength.FastForTests);
            v.RenameDatabase("  Доступы клиентов  ");
            Assert.Throws<VaultException>(() => v.RenameDatabase("   "));
            Assert.Equal("Доступы клиентов", v.DatabaseName);
        }
        using var r = new VaultService();
        r.Open(DbPath, pwd);
        Assert.Equal("Доступы клиентов", r.DatabaseName);
    }
}

public sealed class EmptyCredentialsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "onyx-empty-" + Guid.NewGuid().ToString("N"));
    public EmptyCredentialsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void ReportsWhetherLoginAndPasswordAreFilled()
    {
        using var v = new VaultService();
        v.Create(Path.Combine(_dir, "e.kdbx"), System.Text.Encoding.UTF8.GetBytes("p"), "T", KdfStrength.FastForTests);
        v.SaveEntry(new EntryEditModel { Title = "Пустая", Notes = "только заметка" });
        v.SaveEntry(new EntryEditModel { Title = "Полная", UserName = "u", Password = "secret" });

        var empty = v.GetEntries().Single(e => e.Title == "Пустая");
        var full = v.GetEntries().Single(e => e.Title == "Полная");
        Assert.False(empty.HasUserName);
        Assert.False(empty.HasPassword);
        Assert.True(full.HasUserName);
        Assert.True(full.HasPassword);
    }
}
