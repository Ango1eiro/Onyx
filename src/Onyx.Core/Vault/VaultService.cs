using KeePassLib;
using KeePassLib.Cryptography.KeyDerivation;
using KeePassLib.Keys;
using KeePassLib.Security;
using KeePassLib.Serialization;
using Onyx.Core.OneC;

namespace Onyx.Core.Vault;

/// <summary>Сила функции формирования ключа для новой базы.</summary>
public enum KdfStrength
{
    /// <summary>Argon2id с параметрами библиотеки по умолчанию.</summary>
    Default,
    /// <summary>Минимальные параметры — только для автотестов.</summary>
    FastForTests,
}

/// <summary>
/// Обёртка над KeePassLib. Всё шифрование и формат файла — в библиотеке,
/// здесь только операции над группами и записями.
/// </summary>
public sealed class VaultService : IDisposable
{
    /// <summary>
    /// KeePassLib не потокобезопасен. Все публичные операции идут под этим замком,
    /// поэтому сохранение (с Argon2 оно занимает до секунды) можно выполнять в фоне.
    /// </summary>
    private readonly object _sync = new();
    private PwDatabase? _db;
    private DateTime _fileStampUtc;
    private long _fileLength;

    public bool IsOpen { get { lock (_sync) return _db?.IsOpen == true; } }
    public string? FilePath { get; private set; }
    public string DatabaseName { get { lock (_sync) return _db?.Name ?? ""; } }

    /// <summary>Создаёт новую базу KDBX 4. Байты пароля вызывающий код должен затереть сам.</summary>
    public void Create(string path, byte[] passwordUtf8, string name, KdfStrength kdf = KdfStrength.Default)
    {
        lock (_sync)
        {
            Close();
            var db = new PwDatabase();
            db.New(IOConnectionInfo.FromPath(path), MakeKey(passwordUtf8));
            db.Name = name;
            db.RecycleBinEnabled = true;

            var argon = new Argon2Kdf(Argon2Type.ID);
            var p = argon.GetDefaultParameters();
            if (kdf == KdfStrength.Default)
            {
                // 64 МиБ, 2 потока; итерации подняты так, чтобы открытие занимало порядка полсекунды.
                p.SetUInt64(Argon2Kdf.ParamIterations, 10);
                p.SetUInt64(Argon2Kdf.ParamMemory, 64UL * 1024 * 1024);
                p.SetUInt32(Argon2Kdf.ParamParallelism, 2);
            }
            else
            {
                p.SetUInt64(Argon2Kdf.ParamIterations, 1);
                p.SetUInt64(Argon2Kdf.ParamMemory, 1024 * 1024);
                p.SetUInt32(Argon2Kdf.ParamParallelism, 1);
            }
            db.KdfParameters = p;

            db.Save(null);
            _db = db;
            FilePath = path;
            RememberFileStamp();
        }
    }

    /// <summary>Открывает базу. Байты пароля вызывающий код должен затереть сам.</summary>
    public void Open(string path, byte[] passwordUtf8)
    {
        lock (_sync)
        {
            Close();
            var db = new PwDatabase();
            try
            {
                db.Open(IOConnectionInfo.FromPath(path), MakeKey(passwordUtf8), null);
            }
            catch (InvalidCompositeKeyException)
            {
                throw new VaultException("Неверный мастер-пароль.");
            }
            catch (FileNotFoundException)
            {
                throw new VaultException("Файл базы не найден.");
            }
            _db = db;
            FilePath = path;
            RememberFileStamp();
        }
    }

    public void Close()
    {
        lock (_sync)
        {
            if (_db != null)
            {
                if (_db.IsOpen) _db.Close();
                _db = null;
            }
            FilePath = null;
        }
    }

    public void Dispose() => Close();

    // ---------- Чтение ----------

    public IReadOnlyList<string> GetGroupPaths()
    {
        lock (_sync)
        {
            var db = Db;
            var result = new List<string>();
            foreach (var g in db.RootGroup.GetGroups(true))
            {
                if (IsInRecycleBin(g)) continue;
                result.Add(GetGroupPath(g));
            }
            result.Sort(StringComparer.CurrentCultureIgnoreCase);
            return result;
        }
    }

    /// <summary>Группы в виде дерева (обход в глубину, внутри уровня — по имени). Корзина не входит.</summary>
    public IReadOnlyList<GroupInfo> GetGroups()
    {
        lock (_sync)
        {
            var db = Db;
            var result = new List<GroupInfo>();
            void Walk(PwGroup parent, int depth)
            {
                foreach (var g in parent.Groups
                             .Where(x => !IsInRecycleBin(x))
                             .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    result.Add(new GroupInfo(
                        g.Uuid.ToHexString(), GetGroupPath(g), g.Name, depth,
                        parent == db.RootGroup ? null : parent.Uuid.ToHexString(),
                        g.GetEntries(true).Count(e => !IsInRecycleBin(e.ParentGroup))));
                    Walk(g, depth + 1);
                }
            }
            Walk(db.RootGroup, 0);
            return result;
        }
    }

    public IReadOnlyList<EntrySummary> GetEntries()
    {
        lock (_sync)
        {
            var db = Db;
            var list = new List<EntrySummary>();
            foreach (var e in db.RootGroup.GetEntries(true))
            {
                if (e.ParentGroup != null && IsInRecycleBin(e.ParentGroup)) continue;
                list.Add(ToSummary(e));
            }
            return list
                .OrderBy(e => e.GroupPath.Length == 0)
                .ThenBy(e => e.GroupPath, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    /// <summary>Ищет запись по UUID (32 hex-символа) или по пути «Группа/Подгруппа/Запись».</summary>
    public EntrySummary? Find(EntryRef reference)
    {
        lock (_sync)
        {
            var e = FindEntry(reference);
            return e == null ? null : ToSummary(e);
        }
    }

    /// <summary>Пароль записи. Возвращается в защищённой обёртке; читать как можно позже.</summary>
    public ProtectedString GetPassword(string id)
    {
        lock (_sync) return GetEntryById(id).Strings.GetSafe(EntryFields.Password);
    }

    public EntryEditModel GetForEdit(string id)
    {
        lock (_sync)
        {
            var e = GetEntryById(id);
            var s = ToSummary(e);
            return new EntryEditModel
            {
                Id = s.Id,
                GroupPath = s.GroupPath,
                Title = s.Title,
                UserName = s.UserName,
                Password = e.Strings.ReadSafe(EntryFields.Password),
                Url = s.Url,
                Notes = s.Notes,
                RdpHost = s.RdpHost,
                RdpPort = s.RdpPort,
                RdpDomain = s.RdpDomain,
                OneCServer = s.OneCServer,
                OneCBase = s.OneCBase,
                OneCPath = s.OneCPath,
                OneCUrl = s.OneCUrl,
                OneCVersion = s.OneCVersion,
                OneCAutoLogin = s.OneCAutoLogin,
                AiAccess = s.AiAccess,
                CustomFields = e.Strings
                    .Where(kv => !EntryFields.IsBuiltIn(kv.Key))
                    .Select(kv => new CustomField { Name = kv.Key, Value = kv.Value.ReadString(), IsProtected = kv.Value.IsProtected })
                    .ToList(),
                Tags = e.Tags.ToList(),
            };
        }
    }

    /// <summary>
    /// Данные для новой записи — копии существующей: все поля, пароль и метки, кроме избранного.
    /// Сама запись не создаётся, пока модель не сохранят через <see cref="SaveEntry"/>.
    /// </summary>
    public EntryEditModel GetCopyForEdit(string id)
    {
        lock (_sync)
        {
            var m = GetForEdit(id);
            m.Id = null;
            m.Title += " (копия)";
            m.Tags.RemoveAll(t => t.Equals(EntryTags.Favorite, StringComparison.CurrentCultureIgnoreCase));
            return m;
        }
    }

    /// <summary>
    /// Все данные записи для ИИ-агента в JSON, включая пароль и скрытые поля.
    /// Только для записей с включённым доступом для ИИ (<see cref="EntryFields.AiAccess"/>), иначе — <see cref="VaultException"/>.
    /// </summary>
    public string GetAgentInfoJson(EntryRef target)
    {
        lock (_sync)
        {
            var e = FindEntry(target) ?? throw new VaultException("Запись не найдена в открытой базе.");
            var s = ToSummary(e);
            if (!s.AiAccess)
                throw new VaultException($"Доступ для ИИ-агентов в записи «{s.Title}» не разрешён. " +
                                         "Его включает пользователь в редакторе записи.");
            return AgentInfo.ToJson(s,
                e.Strings.ReadSafe(EntryFields.Password),
                e.Strings.Where(kv => !EntryFields.IsBuiltIn(kv.Key))
                         .OrderBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
                         .Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value.ReadString())));
        }
    }

    // ---------- Изменение ----------

    /// <summary>Создаёт или обновляет запись и сразу сохраняет базу. Возвращает id записи.</summary>
    public string SaveEntry(EntryEditModel m)
    {
        lock (_sync)
        {
            var db = Db;
            if (string.IsNullOrWhiteSpace(m.Title)) throw new VaultException("Название записи не может быть пустым.");
            if (m.RdpPort is < 1 or > 65535) throw new VaultException("Порт RDP должен быть от 1 до 65535.");
            var names = m.CustomFields.Select(f => f.Name.Trim()).Where(n => n.Length > 0).ToList();
            if (names.Any(EntryFields.IsBuiltIn)) throw new VaultException("Имя дополнительного поля совпадает со стандартным.");
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Count) throw new VaultException("Имена дополнительных полей повторяются.");
            bool hasOneC = new[] { m.OneCServer, m.OneCBase, m.OneCPath, m.OneCUrl }.Any(v => !string.IsNullOrWhiteSpace(v));
            if (hasOneC && !OneCTarget.TryCreate(m.OneCServer, m.OneCBase, m.OneCPath, m.OneCUrl, m.OneCVersion, out _, out var oneCError))
                throw new VaultException(oneCError!);

            var targetGroup = EnsureGroup(m.GroupPath);
            PwEntry e;
            if (m.Id == null)
            {
                e = new PwEntry(true, true);
                targetGroup.AddEntry(e, true);
            }
            else
            {
                e = GetEntryById(m.Id);
                e.CreateBackup(db);
                if (e.ParentGroup != targetGroup) MoveEntry(e, targetGroup);
            }

            bool protectPwd = db.MemoryProtection.ProtectPassword;
            SetString(e, EntryFields.Title, m.Title.Trim(), db.MemoryProtection.ProtectTitle);
            SetString(e, EntryFields.UserName, m.UserName, db.MemoryProtection.ProtectUserName);
            SetString(e, EntryFields.Password, m.Password, protectPwd);
            SetString(e, EntryFields.Url, m.Url.Trim(), db.MemoryProtection.ProtectUrl);
            SetString(e, EntryFields.Notes, m.Notes, db.MemoryProtection.ProtectNotes);

            SetOptional(e, EntryFields.RdpHost, m.RdpHost.Trim());
            SetOptional(e, EntryFields.RdpDomain, m.RdpDomain.Trim());
            if (string.IsNullOrWhiteSpace(m.RdpHost) || m.RdpPort == EntryFields.DefaultRdpPort)
                e.Strings.Remove(EntryFields.RdpPort);
            else
                e.Strings.Set(EntryFields.RdpPort, new ProtectedString(false, m.RdpPort.ToString()));

            SetOptional(e, EntryFields.OneCServer, m.OneCServer.Trim());
            SetOptional(e, EntryFields.OneCBase, m.OneCBase.Trim());
            SetOptional(e, EntryFields.OneCPath, m.OneCPath.Trim());
            SetOptional(e, EntryFields.OneCUrl, m.OneCUrl.Trim());
            SetOptional(e, EntryFields.OneCVersion, hasOneC ? m.OneCVersion.Trim() : "");
            SetOptional(e, EntryFields.OneCLogin, hasOneC && m.OneCAutoLogin ? EntryFields.OneCLoginAuto : "");
            SetOptional(e, EntryFields.AiAccess, m.AiAccess ? EntryFields.AiAccessOn : "");

            foreach (var key in e.Strings.GetKeys().Where(k => !EntryFields.IsBuiltIn(k)).ToList())
                e.Strings.Remove(key);
            foreach (var f in m.CustomFields.Where(f => f.Name.Trim().Length > 0))
                e.Strings.Set(f.Name.Trim(), new ProtectedString(f.IsProtected, f.Value));

            e.Tags.Clear();
            foreach (var tag in m.Tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.CurrentCultureIgnoreCase))
                e.AddTag(tag);

            e.Touch(true, false);
            e.MaintainBackups(db);
            Save();
            return e.Uuid.ToHexString();
        }
    }

    /// <summary>Добавляет или снимает тег избранного и сохраняет базу. Возвращает новое состояние.</summary>
    public bool ToggleFavorite(string id)
    {
        lock (_sync)
        {
            var db = Db;
            var e = GetEntryById(id);
            var existing = e.Tags.FirstOrDefault(t => t.Equals(EntryTags.Favorite, StringComparison.CurrentCultureIgnoreCase));
            e.CreateBackup(db);
            bool now = existing == null;
            if (now) e.AddTag(EntryTags.Favorite); else e.RemoveTag(existing!);
            e.Touch(true, false);
            e.MaintainBackups(db);
            Save();
            return now;
        }
    }

    /// <summary>Все метки базы (без служебного тега избранного) — для подсказок в редакторе.</summary>
    public IReadOnlyList<string> GetAllTags()
    {
        lock (_sync) return Db.RootGroup.GetEntries(true)
            .Where(e => !IsInRecycleBin(e.ParentGroup))
            .SelectMany(e => e.Tags)
            .Where(t => !t.Equals(EntryTags.Favorite, StringComparison.CurrentCultureIgnoreCase))
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Удаляет запись: в корзину KeePass, а из корзины — окончательно.</summary>
    public void DeleteEntry(string id)
    {
        lock (_sync)
        {
            var db = Db;
            var e = GetEntryById(id);
            var parent = e.ParentGroup;
            bool inBin = parent != null && IsInRecycleBin(parent);

            if (db.RecycleBinEnabled && !inBin)
            {
                MoveEntry(e, EnsureRecycleBin());
            }
            else
            {
                parent?.Entries.Remove(e);
                db.DeletedObjects.Add(new PwDeletedObject(e.Uuid, DateTime.UtcNow));
            }
            Save();
        }
    }

    // ---------- Корзина ----------

    /// <summary>Содержимое корзины KeePass верхнего уровня: удалённые записи и группы.</summary>
    public IReadOnlyList<BinItem> GetRecycleBin()
    {
        lock (_sync)
        {
            var bin = FindRecycleBin();
            if (bin == null) return [];
            var items = new List<BinItem>();
            foreach (var g in bin.Groups)
                items.Add(new BinItem(g.Uuid.ToHexString(), true, g.Name, PreviousLocation(PreviousParent(g.PreviousParentGroup, g.CustomData)),
                    g.LocationChanged.ToLocalTime(), (int)g.GetEntries(true).UCount, EntryKind.Password));
            foreach (var e in bin.Entries)
            {
                var summary = ToSummary(e);
                items.Add(new BinItem(summary.Id, false, summary.Title, PreviousLocation(PreviousParent(e.PreviousParentGroup, e.CustomData)),
                    e.LocationChanged.ToLocalTime(), 0, summary.Kind));
            }
            return items.OrderByDescending(x => x.DeletedAt).ToList();
        }
    }

    /// <summary>
    /// Возвращает запись или группу из корзины туда, откуда её удалили. Если той группы уже нет —
    /// на верхний уровень. Возвращает путь группы, куда восстановлено ("" — верхний уровень).
    /// </summary>
    public string RestoreFromRecycleBin(string id)
    {
        lock (_sync)
        {
            var (entry, group) = GetBinItem(id);
            var prev = entry != null
                ? PreviousParent(entry.PreviousParentGroup, entry.CustomData)
                : PreviousParent(group!.PreviousParentGroup, group.CustomData);
            var target = prev == null || prev.Equals(PwUuid.Zero) ? null : Db.RootGroup.FindGroup(prev, true);
            if (target == null || IsInRecycleBin(target)) target = Db.RootGroup;

            if (entry != null)
            {
                MoveEntry(entry, target);
            }
            else
            {
                // Имя могли занять, пока группа лежала в корзине — тогда добавляем номер.
                var name = group!.Name;
                for (int n = 2; target.Groups.Any(x => !IsInRecycleBin(x) &&
                         string.Equals(x.Name, name, StringComparison.CurrentCultureIgnoreCase)); n++)
                    name = $"{group.Name} ({n})";
                group.Name = name;
                MoveGroup(group, target);
            }
            Save();
            return target == Db.RootGroup ? "" : GetGroupPath(target);
        }
    }

    /// <summary>Окончательно удаляет запись или группу из корзины.</summary>
    public void DeleteFromRecycleBin(string id)
    {
        lock (_sync)
        {
            var (entry, group) = GetBinItem(id);
            var now = DateTime.UtcNow;
            if (entry != null) RemovePermanently(entry, now);
            else RemovePermanently(group!, now);
            Save();
        }
    }

    /// <summary>Очищает корзину. Возвращает число окончательно удалённых записей.</summary>
    public int EmptyRecycleBin()
    {
        lock (_sync)
        {
            var bin = FindRecycleBin();
            if (bin == null) return 0;
            int count = (int)bin.GetEntries(true).UCount;
            var now = DateTime.UtcNow;
            foreach (var e in bin.Entries.ToList()) RemovePermanently(e, now);
            foreach (var g in bin.Groups.ToList()) RemovePermanently(g, now);
            Save();
            return count;
        }
    }

    private PwGroup? FindRecycleBin()
    {
        var db = Db;
        if (!db.RecycleBinEnabled || db.RecycleBinUuid.Equals(PwUuid.Zero)) return null;
        return db.RootGroup.FindGroup(db.RecycleBinUuid, true);
    }

    /// <summary>Только элементы верхнего уровня корзины.</summary>
    private (PwEntry? Entry, PwGroup? Group) GetBinItem(string id)
    {
        var r = EntryRef.TryParseId(id) ?? throw new VaultException("Некорректный идентификатор.");
        var bin = FindRecycleBin() ?? throw new VaultException("Корзина пуста.");
        var uuid = new PwUuid(r.Uuid!);
        var e = bin.Entries.FirstOrDefault(x => x.Uuid.Equals(uuid));
        if (e != null) return (e, null);
        var g = bin.Groups.FirstOrDefault(x => x.Uuid.Equals(uuid));
        if (g != null) return (null, g);
        throw new VaultException("Элемент не найден в корзине.");
    }

    private string PreviousLocation(PwUuid? prev)
    {
        if (prev == null || prev.Equals(PwUuid.Zero)) return "";
        var g = Db.RootGroup.FindGroup(prev, true);
        return g == null || IsInRecycleBin(g) || g == Db.RootGroup ? "" : GetGroupPath(g);
    }

    /// <summary>Удаление без корзины; отметки в DeletedObjects нужны для синхронизации с другими копиями базы.</summary>
    private void RemovePermanently(PwEntry e, DateTime now)
    {
        e.ParentGroup?.Entries.Remove(e);
        Db.DeletedObjects.Add(new PwDeletedObject(e.Uuid, now));
    }

    private void RemovePermanently(PwGroup g, DateTime now)
    {
        var db = Db;
        foreach (var e in g.GetEntries(true)) db.DeletedObjects.Add(new PwDeletedObject(e.Uuid, now));
        foreach (var sub in g.GetGroups(true)) db.DeletedObjects.Add(new PwDeletedObject(sub.Uuid, now));
        db.DeletedObjects.Add(new PwDeletedObject(g.Uuid, now));
        g.ParentGroup?.Groups.Remove(g);
    }

    // ---------- Группы ----------

    /// <summary>Создаёт группу внутри <paramref name="parentId"/> (null — на верхнем уровне). Возвращает id.</summary>
    public string CreateGroup(string? parentId, string name)
    {
        lock (_sync)
        {
            var parent = parentId == null ? Db.RootGroup : GetGroupById(parentId);
            name = ValidateGroupName(parent, name, except: null);
            var g = new PwGroup(true, true, name, PwIcon.Folder);
            parent.AddGroup(g, true);
            Save();
            return g.Uuid.ToHexString();
        }
    }

    /// <summary>Меняет название базы (стандартное поле KeePass, видно и в KeePassXC).</summary>
    public void RenameDatabase(string newName)
    {
        lock (_sync)
        {
            var db = Db;
            newName = (newName ?? "").Trim();
            if (newName.Length == 0) throw new VaultException("Название базы не может быть пустым.");
            if (newName.Length > 128) throw new VaultException("Название базы — не длиннее 128 символов.");
            if (newName.Any(char.IsControl)) throw new VaultException("Название базы содержит недопустимые символы.");
            if (db.Name == newName) return;
            db.Name = newName;
            db.NameChanged = DateTime.UtcNow;
            Save();
        }
    }

    public void RenameGroup(string id, string newName)
    {
        lock (_sync)
        {
            var g = GetGroupById(id);
            newName = ValidateGroupName(g.ParentGroup!, newName, except: g);
            if (g.Name == newName) return;
            g.Name = newName;
            g.Touch(true, false);
            Save();
        }
    }

    /// <summary>
    /// Удаляет группу вместе с подгруппами и записями: в корзину KeePass
    /// (если она выключена — окончательно). Возвращает число затронутых записей.
    /// </summary>
    public int DeleteGroup(string id)
    {
        lock (_sync)
        {
            var db = Db;
            var g = GetGroupById(id);
            int entries = (int)g.GetEntries(true).UCount;

            if (db.RecycleBinEnabled)
            {
                MoveGroup(g, EnsureRecycleBin());
            }
            else
            {
                var now = DateTime.UtcNow;
                foreach (var e in g.GetEntries(true)) db.DeletedObjects.Add(new PwDeletedObject(e.Uuid, now));
                foreach (var sub in g.GetGroups(true)) db.DeletedObjects.Add(new PwDeletedObject(sub.Uuid, now));
                db.DeletedObjects.Add(new PwDeletedObject(g.Uuid, now));
                g.ParentGroup!.Groups.Remove(g);
            }
            Save();
            return entries;
        }
    }

    /// <summary>Переносит запись в группу <paramref name="groupId"/> (null — на верхний уровень, «Без группы»).</summary>
    public void MoveEntryToGroup(string entryId, string? groupId)
    {
        lock (_sync)
        {
            var e = GetEntryById(entryId);
            var target = groupId == null ? Db.RootGroup : GetGroupById(groupId);
            if (e.ParentGroup == target) return;
            MoveEntry(e, target);
            Save();
        }
    }

    /// <summary>
    /// Переносит группу вместе с записями и подгруппами внутрь <paramref name="parentId"/>
    /// (null — на верхний уровень). Внутрь самой себя или своей подгруппы перенести нельзя.
    /// </summary>
    public void MoveGroupToGroup(string groupId, string? parentId)
    {
        lock (_sync)
        {
            var g = GetGroupById(groupId);
            var target = parentId == null ? Db.RootGroup : GetGroupById(parentId);
            if (g.ParentGroup == target) return;
            for (var p = target; p != null; p = p.ParentGroup)
                if (p == g) throw new VaultException("Группу нельзя перенести внутрь неё самой или её подгруппы.");
            ValidateGroupName(target, g.Name, except: g);
            MoveGroup(g, target);
            Save();
        }
    }

    private PwGroup GetGroupById(string id)
    {
        var r = EntryRef.TryParseId(id) ?? throw new VaultException("Некорректный идентификатор группы.");
        var g = Db.RootGroup.FindGroup(new PwUuid(r.Uuid!), true);
        if (g == null || IsInRecycleBin(g)) throw new VaultException("Группа не найдена.");
        return g;
    }

    private string ValidateGroupName(PwGroup parent, string name, PwGroup? except)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new VaultException("Название группы не может быть пустым.");
        if (name.Length > 128) throw new VaultException("Название группы — не длиннее 128 символов.");
        if (name.Contains('/')) throw new VaultException("Символ «/» в названии группы недопустим: он разделяет вложенные группы.");
        if (name.Any(char.IsControl)) throw new VaultException("Название группы содержит недопустимые символы.");
        if (parent.Groups.Any(x => x != except && !IsInRecycleBin(x) &&
                                   string.Equals(x.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            throw new VaultException($"Группа «{name}» здесь уже есть.");
        return name;
    }

    /// <summary>
    /// Сохраняет базу. Если файл изменён снаружи (например, синхронизирован облаком
    /// с другого устройства), сначала сливает изменения средствами KeePassLib.
    /// </summary>
    public void Save()
    {
        lock (_sync)
        {
            var db = Db;
            if (FileChangedOnDisk())
            {
                var other = OpenOnDiskWithCurrentKey();
                try { db.MergeIn(other, PwMergeMethod.Synchronize); }
                finally { other.Close(); }
            }
            db.Save(null);
            RememberFileStamp();
        }
    }

    /// <summary>
    /// Меняет мастер-пароль открытой базы. Ключ, KDF и шифрование — средствами KeePassLib.
    /// Байты паролей вызывающий код затирает сам.
    /// </summary>
    public void ChangeMasterPassword(byte[] currentUtf8, byte[] newUtf8)
    {
        lock (_sync)
        {
            var db = Db;
            if (!MakeKey(currentUtf8).EqualsValue(db.MasterKey))
                throw new VaultException("Текущий мастер-пароль указан неверно.");
            if (newUtf8.Length < 8)
                throw new VaultException("Новый мастер-пароль — не короче 8 символов.");

            var newKey = MakeKey(newUtf8);
            if (newKey.EqualsValue(db.MasterKey))
                throw new VaultException("Новый мастер-пароль совпадает с текущим.");

            // Сначала забираем изменения с других устройств — пока файл ещё под старым паролем.
            if (FileChangedOnDisk()) Save();

            db.MasterKey = newKey;
            db.MasterKeyChanged = DateTime.UtcNow;
            db.Save(null);
            RememberFileStamp();
        }
    }

    /// <summary>
    /// Перечитывает файл тем же ключом, если он изменён снаружи (облачная синхронизация).
    /// Несохранённых изменений у нас не бывает — каждая правка сразу пишется в файл.
    /// </summary>
    public bool ReloadIfChanged()
    {
        lock (_sync)
        {
            if (!IsOpen || !FileChangedOnDisk()) return false;
            var db = Db;
            var fresh = OpenOnDiskWithCurrentKey();
            db.Close();
            _db = fresh;
            RememberFileStamp();
            return true;
        }
    }

    // ---------- Внутреннее ----------

    private PwDatabase Db => _db is { IsOpen: true } db ? db : throw new VaultException("База не открыта.");

    /// <summary>Открывает файл с диска ключом текущей сессии (для синхронизации).</summary>
    private PwDatabase OpenOnDiskWithCurrentKey()
    {
        var other = new PwDatabase();
        try
        {
            other.Open(IOConnectionInfo.FromPath(FilePath!), Db.MasterKey, null);
        }
        catch (InvalidCompositeKeyException)
        {
            // Например, пароль сменили на другом устройстве, и облако привезло новую версию файла.
            throw new VaultException(
                "Файл базы изменён снаружи и защищён другим мастер-паролем. Заблокируйте базу и откройте её заново.");
        }
        return other;
    }

    private static CompositeKey MakeKey(byte[] passwordUtf8)
    {
        var key = new CompositeKey();
        // bVerify = false: KeePassLib хранит только хеш пароля, а не сам пароль.
        key.AddUserKey(new KcpPassword(passwordUtf8, false));
        return key;
    }

    private PwEntry? FindEntry(EntryRef r)
    {
        var db = Db;
        if (r.Uuid != null)
        {
            var e = db.RootGroup.FindEntry(new PwUuid(r.Uuid), true);
            return e != null && !IsInRecycleBin(e.ParentGroup) ? e : null;
        }
        var path = r.Path!;
        var groupPath = string.Join('/', path.Take(path.Count - 1));
        var title = path[^1];
        return db.RootGroup.GetEntries(true).FirstOrDefault(e =>
            !IsInRecycleBin(e.ParentGroup) &&
            string.Equals(e.Strings.ReadSafe(EntryFields.Title), title, StringComparison.CurrentCultureIgnoreCase) &&
            string.Equals(GetGroupPath(e.ParentGroup), groupPath, StringComparison.CurrentCultureIgnoreCase));
    }

    private PwEntry GetEntryById(string id)
    {
        var r = EntryRef.TryParseId(id) ?? throw new VaultException("Некорректный идентификатор записи.");
        return FindEntry(r) ?? throw new VaultException("Запись не найдена.");
    }

    private EntrySummary ToSummary(PwEntry e)
    {
        string Read(string k) => e.Strings.ReadSafe(k);
        int port = int.TryParse(Read(EntryFields.RdpPort), out var p) && p is > 0 and <= 65535 ? p : EntryFields.DefaultRdpPort;
        return new EntrySummary(
            e.Uuid.ToHexString(),
            GetGroupPath(e.ParentGroup),
            Read(EntryFields.Title),
            Read(EntryFields.UserName),
            Read(EntryFields.Url),
            Read(EntryFields.Notes),
            Read(EntryFields.RdpHost),
            port,
            Read(EntryFields.RdpDomain),
            e.Strings
                .Where(kv => !EntryFields.IsBuiltIn(kv.Key))
                .Select(kv => new CustomField
                {
                    Name = kv.Key,
                    // Значения защищённых полей в снимок не попадают.
                    Value = kv.Value.IsProtected ? "" : kv.Value.ReadString(),
                    IsProtected = kv.Value.IsProtected,
                })
                .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList(),
            e.Tags.ToList(),
            e.LastModificationTime.ToLocalTime())
        {
            HasPassword = !e.Strings.GetSafe(EntryFields.Password).IsEmpty,
            OneCServer = Read(EntryFields.OneCServer),
            OneCBase = Read(EntryFields.OneCBase),
            OneCPath = Read(EntryFields.OneCPath),
            OneCUrl = Read(EntryFields.OneCUrl),
            OneCVersion = Read(EntryFields.OneCVersion),
            OneCAutoLogin = string.Equals(Read(EntryFields.OneCLogin), EntryFields.OneCLoginAuto, StringComparison.CurrentCultureIgnoreCase),
            AiAccess = string.Equals(Read(EntryFields.AiAccess), EntryFields.AiAccessOn, StringComparison.CurrentCultureIgnoreCase),
        };
    }

    /// <summary>Значение защищённого дополнительного поля.</summary>
    public ProtectedString GetFieldValue(string id, string fieldName)
    {
        lock (_sync) return GetEntryById(id).Strings.GetSafe(fieldName);
    }

    private string GetGroupPath(PwGroup? g)
    {
        var parts = new List<string>();
        var root = Db.RootGroup;
        while (g != null && g != root)
        {
            parts.Add(g.Name);
            g = g.ParentGroup;
        }
        parts.Reverse();
        return string.Join('/', parts);
    }

    private bool IsInRecycleBin(PwGroup? g)
    {
        var db = Db;
        if (db.RecycleBinUuid.Equals(PwUuid.Zero)) return false;
        while (g != null)
        {
            if (g.Uuid.Equals(db.RecycleBinUuid)) return true;
            g = g.ParentGroup;
        }
        return false;
    }

    private PwGroup EnsureGroup(string path)
    {
        var g = Db.RootGroup;
        foreach (var raw in path.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var child = g.Groups.FirstOrDefault(x =>
                string.Equals(x.Name, raw, StringComparison.CurrentCultureIgnoreCase) && !IsInRecycleBin(x));
            if (child == null)
            {
                child = new PwGroup(true, true, raw, PwIcon.Folder);
                g.AddGroup(child, true);
            }
            g = child;
        }
        return g;
    }

    private PwGroup EnsureRecycleBin()
    {
        var db = Db;
        var bin = db.RootGroup.FindGroup(db.RecycleBinUuid, true);
        if (bin != null) return bin;
        bin = new PwGroup(true, true, "Корзина", PwIcon.TrashBin)
        {
            EnableAutoType = false,
            EnableSearching = false,
        };
        db.RootGroup.AddGroup(bin, true);
        db.RecycleBinUuid = bin.Uuid;
        db.RecycleBinChanged = DateTime.UtcNow;
        return bin;
    }

    private static void MoveEntry(PwEntry e, PwGroup target)
    {
        var from = e.ParentGroup;
        from?.Entries.Remove(e);
        target.AddEntry(e, true, true);
        if (from != null)
        {
            e.PreviousParentGroup = from.Uuid;
            e.CustomData.Set(PrevGroupKey, from.Uuid.ToHexString());
        }
        e.LocationChanged = DateTime.UtcNow;
    }

    private static void MoveGroup(PwGroup g, PwGroup target)
    {
        var from = g.ParentGroup;
        from?.Groups.Remove(g);
        target.AddGroup(g, true, true);
        if (from != null)
        {
            g.PreviousParentGroup = from.Uuid;
            g.CustomData.Set(PrevGroupKey, from.Uuid.ToHexString());
        }
        g.LocationChanged = DateTime.UtcNow;
    }

    /// <summary>
    /// Прежняя группа записи или группы. Поле KeePass PreviousParentGroup сохраняется в файл только
    /// в формате KDBX 4.1, а библиотека выбирает 4.1 не всегда — поэтому дублируем его в CustomData
    /// (есть в KDBX 4.0, в интерфейсе KeePassXC не показывается).
    /// </summary>
    private const string PrevGroupKey = "Onyx.PreviousParentGroup";

    private static PwUuid? PreviousParent(PwUuid previous, KeePassLib.Collections.StringDictionaryEx customData)
    {
        if (!previous.Equals(PwUuid.Zero)) return previous;
        var hex = customData.Get(PrevGroupKey);
        return hex != null && EntryRef.TryParseId(hex) is { Uuid: { } bytes } ? new PwUuid(bytes) : null;
    }

    private static void SetString(PwEntry e, string key, string value, bool protect) =>
        e.Strings.Set(key, new ProtectedString(protect, value ?? ""));

    private static void SetOptional(PwEntry e, string key, string value)
    {
        if (string.IsNullOrEmpty(value)) e.Strings.Remove(key);
        else e.Strings.Set(key, new ProtectedString(false, value));
    }

    private void RememberFileStamp()
    {
        var fi = new FileInfo(FilePath!);
        _fileStampUtc = fi.LastWriteTimeUtc;
        _fileLength = fi.Length;
    }

    private bool FileChangedOnDisk()
    {
        var fi = new FileInfo(FilePath!);
        return fi.Exists && (fi.LastWriteTimeUtc != _fileStampUtc || fi.Length != _fileLength);
    }
}

/// <summary>Ошибка, текст которой можно показать пользователю (без секретов).</summary>
public sealed class VaultException(string message) : Exception(message);
