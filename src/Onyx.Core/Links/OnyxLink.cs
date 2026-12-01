using System.Text.RegularExpressions;

namespace Onyx.Core;

/// <summary>Ссылка на запись: UUID KeePass (16 байт) или путь «Группа/…/Запись».</summary>
public sealed class EntryRef
{
    private static readonly Regex HexId = new("^[0-9a-fA-F]{32}$", RegexOptions.CultureInvariant);
    private static readonly Regex GuidId = new("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.CultureInvariant);

    public byte[]? Uuid { get; }
    public IReadOnlyList<string>? Path { get; }

    private EntryRef(byte[]? uuid, IReadOnlyList<string>? path) { Uuid = uuid; Path = path; }

    /// <summary>Разбирает идентификатор: 32 hex-символа или GUID с дефисами (байты в том же порядке).</summary>
    public static EntryRef? TryParseId(string? s)
    {
        if (s == null) return null;
        if (GuidId.IsMatch(s)) s = s.Replace("-", "");
        if (!HexId.IsMatch(s)) return null;
        return new EntryRef(Convert.FromHexString(s), null);
    }

    public static EntryRef? FromPath(IReadOnlyList<string> segments)
    {
        if (segments.Count == 0 || segments.Count > 16) return null;
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg.Length > 256) return null;
            if (seg.Any(char.IsControl)) return null;
        }
        return new EntryRef(null, segments.ToArray());
    }

    public override string ToString() =>
        Uuid != null ? Convert.ToHexString(Uuid) : string.Join('/', Path!);
}

public enum LinkAction { Open, Rdp, OneCEnterprise, OneCDesigner }

/// <summary>
/// Ссылка вида <c>onyx://open/&lt;id&gt;</c>, <c>onyx://rdp/&lt;id&gt;</c>,
/// <c>onyx://1c-enterprise/&lt;id&gt;</c> или <c>onyx://1c-designer/&lt;id&gt;</c>.
/// &lt;id&gt; — UUID записи (32 hex) или URL-кодированный путь «Группа/Запись».
/// Разбор строгий: неизвестные действия и посторонние символы отклоняются.
/// </summary>
public sealed class OnyxLink
{
    public const string Scheme = "onyx";
    private const string Prefix = Scheme + "://";
    private const int MaxLength = 2048;
    private static readonly Regex BadEscape = new("%(?![0-9A-Fa-f]{2})", RegexOptions.CultureInvariant);

    public LinkAction Action { get; }
    public EntryRef Target { get; }

    private OnyxLink(LinkAction action, EntryRef target) { Action = action; Target = target; }

    public static bool TryParse(string? raw, out OnyxLink? link)
    {
        link = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.Length > MaxLength) return false;
        if (!s.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        s = s[Prefix.Length..];

        // Параметры и якоря не поддерживаются — отбрасываем.
        int cut = s.IndexOfAny(['?', '#']);
        if (cut >= 0) s = s[..cut];
        s = s.TrimEnd('/');

        var parts = s.Split('/');
        if (parts.Length < 2) return false;

        LinkAction action;
        switch (parts[0].ToLowerInvariant())
        {
            case "open": action = LinkAction.Open; break;
            case "rdp": action = LinkAction.Rdp; break;
            case "1c-enterprise": action = LinkAction.OneCEnterprise; break;
            case "1c-designer": action = LinkAction.OneCDesigner; break;
            default: return false;
        }

        var segments = new List<string>();
        foreach (var p in parts.Skip(1))
        {
            if (BadEscape.IsMatch(p)) return false;
            string decoded;
            try { decoded = Uri.UnescapeDataString(p); }
            catch (UriFormatException) { return false; }
            segments.Add(decoded.Trim());
        }

        EntryRef? target = segments.Count == 1 ? EntryRef.TryParseId(segments[0]) : null;
        target ??= EntryRef.FromPath(segments);
        if (target == null) return false;

        link = new OnyxLink(action, target);
        return true;
    }

    public static string Build(LinkAction action, string entryId) =>
        $"{Prefix}{ActionName(action)}/{entryId.ToLowerInvariant()}";

    private static string ActionName(LinkAction action) => action switch
    {
        LinkAction.Rdp => "rdp",
        LinkAction.OneCEnterprise => "1c-enterprise",
        LinkAction.OneCDesigner => "1c-designer",
        _ => "open",
    };

    public override string ToString() => Build(Action, Target.ToString());
}
