using Onyx.Core.OneC;

namespace Onyx.Core.Vault;

/// <summary>Дополнительное поле записи (атрибут KeePass).</summary>
public sealed class CustomField
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public bool IsProtected { get; set; }
}

/// <summary>Группа KeePass. <see cref="EntryCount"/> — записи вместе с подгруппами.</summary>
public sealed record GroupInfo(string Id, string Path, string Name, int Depth, string? ParentId, int EntryCount);

/// <summary>
/// Элемент корзины верхнего уровня. <see cref="FromPath"/> — откуда удалён ("" — верхний уровень или группы уже нет).
/// <see cref="EntryCount"/> — для группы: сколько записей внутри.
/// </summary>
public sealed record BinItem(string Id, bool IsGroup, string Title, string FromPath, DateTime DeletedAt, int EntryCount, EntryKind Kind);

/// <summary>Тип записи — определяет иконку и фильтр. Вычисляется из данных, отдельно не хранится.</summary>
public enum EntryKind { Password, Rdp, OneC, Web, Ssh, Vpn, Note }

/// <summary>Метки (стандартные теги KeePass) со специальным смыслом.</summary>
public static class EntryTags
{
    /// <summary>Тег избранного. Обычный тег KeePass, поэтому виден и в KeePassXC.</summary>
    public const string Favorite = "Избранное";

    /// <summary>Разбирает строку меток: разделители — запятая и точка с запятой, как в KeePass.</summary>
    public static List<string> Parse(string? text) =>
        (text ?? "")
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}

/// <summary>
/// Снимок записи для отображения в списке. Пароля здесь нет —
/// его получают отдельно через <see cref="VaultService.GetPassword"/> в момент использования.
/// </summary>
public sealed record EntrySummary(
    string Id,
    string GroupPath,
    string Title,
    string UserName,
    string Url,
    string Notes,
    string RdpHost,
    int RdpPort,
    string RdpDomain,
    IReadOnlyList<CustomField> CustomFields,
    IReadOnlyList<string> Tags,
    DateTime LastModified)
{
    public bool HasRdp => !string.IsNullOrWhiteSpace(RdpHost);

    public bool HasUserName => UserName.Length > 0;

    /// <summary>Заполнен ли пароль. Сам пароль в снимок не попадает.</summary>
    public bool HasPassword { get; init; }

    public string OneCServer { get; init; } = "";
    public string OneCBase { get; init; } = "";
    public string OneCPath { get; init; } = "";
    public string OneCUrl { get; init; } = "";
    public string OneCVersion { get; init; } = "";
    public bool OneCAutoLogin { get; init; }

    /// <summary>Разрешено ли ИИ-агентам получать данные записи (включая пароль) командой <c>onyx info</c>.</summary>
    public bool AiAccess { get; init; }

    /// <summary>Проверенное расположение базы 1С или null, если 1С не настроена или указана с ошибкой.</summary>
    public OneCTarget? OneC =>
        OneCTarget.TryCreate(OneCServer, OneCBase, OneCPath, OneCUrl, OneCVersion, out var t, out _) ? t : null;

    public bool HasOneC => OneC != null;

    public bool HasOneCVersion => HasOneC && OneCVersion.Length > 0;

    /// <summary>Расположение базы 1С для карточки.</summary>
    public string OneCLocation => OneC?.Location ?? "";

    public string OneCKindText => OneC?.Kind switch
    {
        OneCBaseKind.Server => "Серверная",
        OneCBaseKind.File => "Файловая",
        OneCBaseKind.Web => "Веб",
        _ => "",
    };

    public string OneCLoginText => OneCAutoLogin ? "Автоматический" : "Ввод пароля вручную";

    public bool IsFavorite => Tags.Any(t => t.Equals(EntryTags.Favorite, StringComparison.CurrentCultureIgnoreCase));

    /// <summary>Метки для показа — без служебного тега избранного.</summary>
    public IReadOnlyList<string> DisplayTags =>
        Tags.Where(t => !t.Equals(EntryTags.Favorite, StringComparison.CurrentCultureIgnoreCase)).ToList();

    public EntryKind Kind
    {
        get
        {
            bool Tag(string t) => Tags.Any(x => x.Equals(t, StringComparison.CurrentCultureIgnoreCase));
            bool oneCFields = new[] { OneCServer, OneCBase, OneCPath, OneCUrl }.Any(v => v.Length > 0);
            if (oneCFields || Tag("1С") || Tag("1C") || CustomFields.Any(f => f.Name.StartsWith("1С", StringComparison.CurrentCultureIgnoreCase)
                                                             || f.Name.StartsWith("1C", StringComparison.OrdinalIgnoreCase)))
                return EntryKind.OneC;
            if (HasRdp) return EntryKind.Rdp;
            if (Tag("SSH")) return EntryKind.Ssh;
            if (Tag("VPN")) return EntryKind.Vpn;
            if (Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return EntryKind.Web;
            if (UserName.Length == 0 && Notes.Length > 0) return EntryKind.Note;
            return EntryKind.Password;
        }
    }

    /// <summary>Вторая строка карточки: хост, база 1С, URL или логин.</summary>
    public string Subtitle =>
        HasRdp ? (RdpPort == EntryFields.DefaultRdpPort ? RdpHost : $"{RdpHost}:{RdpPort}")
        : HasOneC ? OneCLocation
        : Url.Length > 0 ? Url
        : UserName;

    /// <summary>Вторая строка карточки в общем списке: адрес и группа.</summary>
    public string ListSubtitle =>
        string.Join(" · ", new[] { Subtitle, GroupPath }.Where(s => s.Length > 0));

    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return terms.All(t =>
            Contains(Title, t) || Contains(GroupPath, t) || Contains(RdpHost, t) ||
            Contains(OneCServer, t) || Contains(OneCBase, t) || Contains(OneCPath, t) || Contains(OneCUrl, t) ||
            Contains(UserName, t) || Contains(Url, t) ||
            Tags.Any(x => Contains(x, t)) ||
            CustomFields.Any(f => !f.IsProtected && (Contains(f.Value, t) || Contains(f.Name, t))));
    }

    private static bool Contains(string s, string t) => s.Contains(t, StringComparison.CurrentCultureIgnoreCase);
}

/// <summary>Данные формы создания или правки записи.</summary>
public sealed class EntryEditModel
{
    /// <summary>null — новая запись.</summary>
    public string? Id { get; set; }
    public string GroupPath { get; set; } = "";
    public string Title { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string Url { get; set; } = "";
    public string Notes { get; set; } = "";
    public string RdpHost { get; set; } = "";
    public int RdpPort { get; set; } = EntryFields.DefaultRdpPort;
    public string RdpDomain { get; set; } = "";
    public string OneCServer { get; set; } = "";
    public string OneCBase { get; set; } = "";
    public string OneCPath { get; set; } = "";
    public string OneCUrl { get; set; } = "";
    public string OneCVersion { get; set; } = "";
    public bool OneCAutoLogin { get; set; }
    public bool AiAccess { get; set; }
    public List<CustomField> CustomFields { get; set; } = new();
    /// <summary>Метки, включая тег избранного.</summary>
    public List<string> Tags { get; set; } = new();
}
