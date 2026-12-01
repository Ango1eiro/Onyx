using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Onyx.Core.Updates;

/// <summary>Новая версия: ссылка на архив своего варианта сборки и на страницу релиза («Что нового»).</summary>
public sealed record UpdateInfo(Version Version, string DownloadUrl, string ReleaseUrl);

/// <summary>
/// Проверка обновлений: один GET к GitHub API за последним релизом. Onyx ничего не скачивает и не запускает —
/// только показывает ссылки, которые открывает браузер. Ссылки строятся здесь из номера версии по шаблону
/// репозитория, а не берутся из ответа сети, поэтому открыть произвольный адрес ответ не может.
/// </summary>
public static partial class UpdateChecker
{
    public const string LatestReleaseApi = "https://api.github.com/repos/Ango1eiro/Onyx/releases/latest";
    private const string ReleasesBase = "https://github.com/Ango1eiro/Onyx/releases/";

    /// <summary>Имя архива в релизе — как в release.yml.</summary>
    public static string AssetName(Version version, bool lite) =>
        $"Onyx-{version.ToString(3)}-win-x64{(lite ? "-lite" : "")}.zip";

    public static string ReleaseUrl(Version version) => $"{ReleasesBase}tag/v{version.ToString(3)}";

    public static string DownloadUrl(Version version, bool lite) =>
        $"{ReleasesBase}download/v{version.ToString(3)}/{AssetName(version, lite)}";

    [GeneratedRegex(@"^v(\d{1,5})\.(\d{1,5})\.(\d{1,5})$")]
    private static partial Regex TagRegex();

    /// <summary>
    /// Разбирает ответ GitHub о последнем релизе. Возвращает null, если релиз не новее текущей версии,
    /// это черновик или предварительный выпуск, либо ответ не похож на ожидаемый.
    /// Если архива нужного варианта в релизе нет, ссылка «скачать» ведёт на страницу релиза.
    /// </summary>
    public static UpdateInfo? Parse(string json, Version current, bool lite)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (IsTrue(root, "draft") || IsTrue(root, "prerelease")) return null;
            if (!root.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) return null;

            var m = TagRegex().Match(tag.GetString()!);
            if (!m.Success) return null;
            var latest = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
            if (latest <= Normalize(current)) return null;

            var asset = AssetName(latest, lite);
            var hasAsset = root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array &&
                assets.EnumerateArray().Any(a => a.ValueKind == JsonValueKind.Object &&
                    a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() == asset);

            var release = ReleaseUrl(latest);
            return new UpdateInfo(latest, hasAsset ? DownloadUrl(latest, lite) : release, release);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Спрашивает GitHub о последнем релизе. Любая ошибка сети или ответа — null, без сообщений пользователю.</summary>
    public static async Task<UpdateInfo?> CheckAsync(Version current, bool lite, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            // GitHub API требует User-Agent; передаём только название и версию программы.
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Onyx", Normalize(current).ToString(3)));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return Parse(json, current, lite);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            return null;
        }
    }

    private static bool IsTrue(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>Версия сборки бывает из 4 частей (0.4.0.0) — сравниваем по трём.</summary>
    private static Version Normalize(Version v) => new(Math.Max(v.Major, 0), Math.Max(v.Minor, 0), Math.Max(v.Build, 0));
}
