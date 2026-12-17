using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TelltaleModding.App.Services;

/// <summary>A published release on GitHub.</summary>
public sealed record ReleaseInfo(
    Version? Version, string Tag, string Title, string Notes, string PageUrl,
    IReadOnlyList<ReleaseAsset> Assets, bool IsDraft, bool IsPrerelease);

/// <summary>A file attached to a release.</summary>
public sealed record ReleaseAsset(string Name, string DownloadUrl);

public enum UpdateStatus { UpToDate, UpdateAvailable, Failed }

/// <summary>What a check found: the newer release, or why it could not tell.</summary>
public sealed record UpdateCheckResult(UpdateStatus Status, ReleaseInfo? Release = null, string? Error = null)
{
    public static UpdateCheckResult UpToDate { get; } = new(UpdateStatus.UpToDate);
    public static UpdateCheckResult Failed(string error) => new(UpdateStatus.Failed, Error: error);
}

/// <summary>
/// Asks GitHub for the latest release and compares it with the running version.
/// Failures come back as a <see cref="UpdateStatus.Failed"/> result, not an exception.
/// </summary>
public sealed class UpdateChecker
{
    public const string LatestReleaseUrl = "https://api.github.com/repos/infernokun/TelltaleModdingStudio/releases/latest";

    /// <summary>The releases page, used when a release has no link of its own.</summary>
    public const string ReleasesPage = "https://github.com/infernokun/TelltaleModdingStudio/releases";

    private static readonly Lazy<HttpClient> SharedClient = new(() => new HttpClient());

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    /// <param name="http">The client to send requests with.</param>
    /// <param name="currentVersion">The running version. Defaults to the app's own.</param>
    /// <param name="timeout">How long to wait for GitHub before giving up.</param>
    public UpdateChecker(HttpClient? http = null, string? currentVersion = null, TimeSpan? timeout = null)
    {
        _http = http ?? SharedClient.Value;
        CurrentVersionText = CleanVersion(currentVersion ?? AppVersion());
        CurrentVersion = TryParseVersion(CurrentVersionText);
        _timeout = timeout ?? TimeSpan.FromSeconds(10);
    }

    /// <summary>The running version as shown to the user.</summary>
    public string CurrentVersionText { get; }

    /// <summary>The running version, or null when it could not be read.</summary>
    public Version? CurrentVersion { get; }

    /// <summary>Fetches the latest release and reports whether it is newer than this build.</summary>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        string json;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
            request.Headers.UserAgent.ParseAdd($"TelltaleModdingStudio/{CurrentVersionText}");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return UpdateCheckResult.Failed(DescribeStatus(response));
            json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return UpdateCheckResult.Failed("GitHub took too long to answer.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return UpdateCheckResult.Failed("Couldn't reach GitHub. Check your internet connection.");
        }

        var release = ParseRelease(json);
        if (release is null)
            return UpdateCheckResult.Failed("GitHub's reply couldn't be read.");
        return IsNewer(release) ? new UpdateCheckResult(UpdateStatus.UpdateAvailable, release) : UpdateCheckResult.UpToDate;
    }

    /// <summary>True for a published, stable release with a higher version than this build.</summary>
    public bool IsNewer(ReleaseInfo release) =>
        !release.IsDraft && !release.IsPrerelease &&
        release.Version is { } latest && CurrentVersion is { } current && latest > current;

    private static string DescribeStatus(HttpResponseMessage response) => response.StatusCode switch
    {
        HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests =>
            "GitHub is limiting requests right now. Try again in a while.",
        HttpStatusCode.NotFound => "No published release was found on GitHub.",
        _ => $"GitHub answered with an error ({(int)response.StatusCode}).",
    };

    // ---- Versions -----------------------------------------------------------------

    /// <summary>The app's informational version.</summary>
    private static string AppVersion()
    {
        var assembly = typeof(UpdateChecker).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? assembly.GetName().Version?.ToString() ?? "";
    }

    /// <summary>Drops build metadata and surrounding space.</summary>
    public static string CleanVersion(string version)
    {
        var plus = version.IndexOf('+');
        return (plus >= 0 ? version[..plus] : version).Trim();
    }

    /// <summary>
    /// Reads a tag or version, ignoring any prerelease part. Missing parts count as zero.
    /// Null when it is not a version.
    /// </summary>
    public static Version? TryParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var core = CleanVersion(text);
        if (core.StartsWith('v') || core.StartsWith('V'))
            core = core[1..];
        var dash = core.IndexOf('-');
        if (dash >= 0)
            core = core[..dash];
        var parts = core.Split('.');
        if (parts.Length is < 1 or > 4)
            return null;
        var numbers = new int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || !parts[i].All(char.IsAsciiDigit) || !int.TryParse(parts[i], out numbers[i]))
                return null;
        }
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    /// <summary>The version as three parts, or four when the last one is set.</summary>
    public static string FormatVersion(Version version) =>
        version.Revision > 0 ? version.ToString(4) : version.ToString(3);

    // ---- Release JSON ---------------------------------------------------------------

    /// <summary>Reads a GitHub release object. Null when the JSON is unusable.</summary>
    public static ReleaseInfo? ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var tag = ReadString(root, "tag_name") ?? "";
            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in list.EnumerateArray())
                {
                    if (asset.ValueKind == JsonValueKind.Object &&
                        ReadString(asset, "name") is { Length: > 0 } name &&
                        ReadString(asset, "browser_download_url") is { Length: > 0 } url)
                        assets.Add(new ReleaseAsset(name, url));
                }
            }
            var title = ReadString(root, "name");
            return new ReleaseInfo(
                TryParseVersion(tag), tag,
                string.IsNullOrWhiteSpace(title) ? tag : title.Trim(),
                ReadString(root, "body") ?? "",
                ReadString(root, "html_url") ?? ReleasesPage,
                assets,
                ReadBool(root, "draft"), ReadBool(root, "prerelease"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    // ---- Downloads and notes ----------------------------------------------------------

    /// <summary>The end of the release file built for this OS, or null where there is none.</summary>
    public static string? AssetSuffixForThisOs() =>
        OperatingSystem.IsWindows() ? "-win-x64.zip"
        : OperatingSystem.IsLinux() ? "-linux-x64.tar.gz"
        : null;

    /// <summary>The release file whose name ends with <paramref name="suffix"/>, if any.</summary>
    public static ReleaseAsset? PickAsset(IEnumerable<ReleaseAsset> assets, string? suffix) =>
        suffix is null ? null : assets.FirstOrDefault(a => a.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    /// <summary>This OS's download, or the release page if there isn't one.</summary>
    public static string DownloadUrl(ReleaseInfo release, string? suffix) =>
        PickAsset(release.Assets, suffix)?.DownloadUrl ?? release.PageUrl;

    /// <summary>
    /// Splits the release notes into sections by heading. A heading is a markdown heading
    /// </summary>
    public static IReadOnlyList<NoteSection> ParseNotes(string notes)
    {
        var sections = new List<NoteSection>();
        var title = "";
        var lines = new List<NoteLine>();

        void Flush()
        {
            if (lines.Count > 0)
                sections.Add(new NoteSection(title, lines.ToList()));
            lines.Clear();
        }

        foreach (var raw in notes.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            if (Regex.Match(raw, @"^\s{0,3}#{1,6}\s+(.+)$") is { Success: true } heading)
            {
                Flush();
                title = Plain(heading.Groups[1].Value).TrimEnd(':', ' ');
                continue;
            }
            if (Regex.Match(raw, @"^\s*\*\*([^*]+)\*\*:?\s*$") is { Success: true } bold)
            {
                Flush();
                title = Plain(bold.Groups[1].Value).TrimEnd(':', ' ');
                continue;
            }

            var kind = NoteKind.Text;
            var body = raw.Trim();
            if (Regex.Match(raw, @"^(\s*)[-*+]\s+(.*)$") is { Success: true } bullet)
            {
                kind = bullet.Groups[1].Length >= 2 ? NoteKind.SubBullet : NoteKind.Bullet;
                body = bullet.Groups[2].Value;
            }

            var lead = Regex.Match(body, @"^\*\*(.+?)\*\*\s*(.*)$");
            lines.Add(lead.Success
                ? new NoteLine(kind, Plain(lead.Groups[1].Value), Plain(lead.Groups[2].Value))
                : new NoteLine(kind, "", Plain(body)));
        }
        Flush();
        return sections;
    }

    private static string Plain(string text)
    {
        text = text.Replace("**", "").Replace("__", "");
        text = Regex.Replace(text, @"`([^`\n]*)`", "$1");
        text = Regex.Replace(text, @"\[([^\]\n]+)\]\([^)\s]+\)", "$1");
        return text.Trim();
    }
}

public enum NoteKind { Bullet, SubBullet, Text }

/// <summary>One line of the release notes. <see cref="Lead"/> is the bold start, if any.</summary>
public sealed record NoteLine(NoteKind Kind, string Lead, string Text)
{
    public string LeadText => Lead.Length > 0 && Text.Length > 0 ? Lead + " " : Lead;
    public bool IsSub => Kind == NoteKind.SubBullet;
    public bool IsText => Kind == NoteKind.Text;
}

/// <summary>A heading of the release notes and the lines under it.</summary>
public sealed record NoteSection(string Title, IReadOnlyList<NoteLine> Lines)
{
    public int Count => Lines.Count(l => l.Kind == NoteKind.Bullet);
    public bool HasTitle => Title.Length > 0;
    public bool HasCount => Count > 0;
}
