// Генерирует тестовую базу test-data/test.kdbx с выдуманными данными.
// Все хосты — из зарезервированных для документации диапазонов (*.example, 192.0.2.0/24).
// Запуск: dotnet run --project tools/Onyx.TestData [-- <путь к .kdbx>]
using System.Text;
using Onyx.Core.Vault;

const string Password = "onyx-test-password";
var path = args.Length > 0 ? args[0] : Path.Combine(FindRepoRoot(), "test-data", "test.kdbx");
Directory.CreateDirectory(Path.GetDirectoryName(path)!);
if (File.Exists(path)) File.Delete(path);

var pwd = Encoding.UTF8.GetBytes(Password);
using var vault = new VaultService();
vault.Create(path, pwd, "Тестовая база");
Array.Clear(pwd);

void Add(string group, string title, string user, string pass, string host = "", int port = 3389,
         string domain = "", string url = "", string notes = "", string tags = "",
         string oneCServer = "", string oneCBase = "", params (string, string, bool)[] extra)
{
    vault.SaveEntry(new EntryEditModel
    {
        GroupPath = group, Title = title, UserName = user, Password = pass,
        RdpHost = host, RdpPort = port, RdpDomain = domain, Url = url, Notes = notes,
        OneCServer = oneCServer, OneCBase = oneCBase,
        Tags = EntryTags.Parse(tags),
        CustomFields = extra.Select(x => new CustomField { Name = x.Item1, Value = x.Item2, IsProtected = x.Item3 }).ToList(),
    });
}

Add("ООО Ромашка", "Терминальный сервер", "ivanov", "Test-Pass-001", "ts.romashka.example", domain: "ROMASHKA",
    notes: "Выдуманная запись для тестов.", tags: "Сервер, RDP, Прод, Избранное");
Add("ООО Ромашка", "1С: Бухгалтерия", "buh1c", "Test-Pass-007", "app1c.romashka.example", domain: "ROMASHKA",
    tags: "1С, Прод, Избранное",
    oneCServer: "app1c.romashka.example", oneCBase: "buh_romashka");
Add("ООО Ромашка", "Сервер 1С (администратор кластера)", "admin1c", "Test-Pass-002", "192.0.2.10", 3390, tags: "1С, Сервер",
    extra: [("1С.Кластер", "192.0.2.10:1541", false), ("PIN", "0000", true)]);
Add("ИП Лютик", "RDP бухгалтерии", "buh", "Test-Pass-003", "rdp.lutik.example", 13389, tags: "RDP");
Add("ИП Лютик", "Личный кабинет хостинга", "lutik@mail.example", "Test-Pass-004", url: "https://hosting.example/login", tags: "Веб");
Add("ИП Лютик", "VPN офиса", "lutik-vpn", "Test-Pass-008", tags: "VPN");
Add("Завод Пример/Филиал Север", "Сервер СУБД", "sa", "Test-Pass-005", "db.north.zavod.example", domain: "ZAVOD", tags: "Сервер, Тест");
Add("", "Запись без группы", "user", "Test-Pass-006");

Console.WriteLine($"Тестовая база создана: {path}");
Console.WriteLine("Пароль — в test-data/README.md");

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Onyx.sln"))) dir = dir.Parent;
    return dir?.FullName ?? Directory.GetCurrentDirectory();
}
