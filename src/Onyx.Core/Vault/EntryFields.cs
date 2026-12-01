using KeePassLib;

namespace Onyx.Core.Vault;

/// <summary>Имена стандартных полей KeePass и атрибутов Onyx.</summary>
public static class EntryFields
{
    public const string Title = PwDefs.TitleField;
    public const string UserName = PwDefs.UserNameField;
    public const string Password = PwDefs.PasswordField;
    public const string Url = PwDefs.UrlField;
    public const string Notes = PwDefs.NotesField;

    public const string RdpHost = "RDP.Host";
    public const string RdpPort = "RDP.Port";
    public const string RdpDomain = "RDP.Domain";

    public const int DefaultRdpPort = 3389;

    // База 1С: заполнено одно из расположений — сервер + база, путь к файловой базе или веб-адрес.
    public const string OneCServer = "1С.Сервер";
    public const string OneCBase = "1С.База";
    public const string OneCPath = "1С.Путь";
    public const string OneCUrl = "1С.Адрес";
    public const string OneCVersion = "1С.Версия";
    /// <summary>Способ входа в 1С: значение <see cref="OneCLoginAuto"/> — автоматический, иначе — ввод пароля вручную.</summary>
    public const string OneCLogin = "1С.Вход";
    public const string OneCLoginAuto = "Автоматический";

    /// <summary>Доступ для ИИ-агентов: значение <see cref="AiAccessOn"/> — данные записи выдаются командой <c>onyx info</c>.</summary>
    public const string AiAccess = "Onyx.ИИ";
    public const string AiAccessOn = "да";

    /// <summary>Поля, которые показываются отдельными элементами, а не в списке «дополнительных».</summary>
    public static bool IsBuiltIn(string key) =>
        PwDefs.IsStandardField(key) || key is RdpHost or RdpPort or RdpDomain
            or OneCServer or OneCBase or OneCPath or OneCUrl or OneCVersion or OneCLogin or AiAccess;
}
