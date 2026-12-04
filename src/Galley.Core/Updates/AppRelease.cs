using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Galley.Core.Updates;

/// <summary>A newer release of Galley on GitHub and its Windows installer.</summary>
public sealed record AppRelease(string Version, string InstallerName, string DownloadUrl, long Size, string Sha256);

/// <summary>
/// Updates: the app looks at the project's latest GitHub release, downloads the installer in the background and
/// checks it (size, and the checksum GitHub reports). Starting it is the owner's click. Nothing is sent to
/// GitHub but the request itself: no login, no identifiers.
/// </summary>
public static class AppUpdates
{
    public const string Repository = "bartoszclapinski/Galley";
    public const string LatestReleaseUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";

    public static string InstallerName(string version) => $"Galley-Setup-{version}.exe";

    /// <summary>
    /// The release in a "releases/latest" answer when it is newer than <paramref name="current"/> and carries
    /// the installer; otherwise null (also for drafts, pre-releases and anything not understood).
    /// </summary>
    public static AppRelease? Newer(string json, string current)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Flag(root, "draft") || Flag(root, "prerelease")
                || Text(root, "tag_name") is not { Length: > 0 } tag)
            {
                return null;
            }

            var version = tag.TrimStart('v', 'V');
            if (!IsNewer(version, current) || !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var asset in assets.EnumerateArray())
            {
                if (Text(asset, "name") == InstallerName(version)
                    && Text(asset, "browser_download_url") is { Length: > 0 } url
                    && url.StartsWith("https://github.com/" + Repository + "/", StringComparison.OrdinalIgnoreCase) // only from the project's own releases
                    && asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) && bytes > 0)
                {
                    var digest = Text(asset, "digest");
                    var sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 7 + 64 ? digest[7..].ToLowerInvariant() : null;
                    if (sha is null)
                    {
                        return null; // no checksum to hold the download to: such a release is not installed by itself
                    }

                    return new AppRelease(version, InstallerName(version), url, bytes, sha);
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether version <paramref name="candidate"/> (digits and dots) is higher than <paramref name="current"/>.</summary>
    public static bool IsNewer(string candidate, string current)
    {
        static int[]? Parts(string v) =>
            v.Split('.') is { Length: > 0 and <= 4 } parts && parts.All(p => p.Length is > 0 and <= 9 && p.All(char.IsAsciiDigit))
                ? parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray()
                : null;

        if (Parts(candidate) is not { } a || Parts(current.Split(' ', '+', '-')[0]) is not { } b)
        {
            return false;
        }

        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var (x, y) = (i < a.Length ? a[i] : 0, i < b.Length ? b[i] : 0);
            if (x != y)
            {
                return x > y;
            }
        }

        return false;
    }

    /// <summary>The downloaded file is the whole installer: the right size, and the right checksum when GitHub gave one.</summary>
    public static async Task<bool> IsIntactAsync(string file, AppRelease release, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(file) || new FileInfo(file).Length != release.Size)
        {
            return false;
        }

        await using var stream = File.OpenRead(file);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        return hash == release.Sha256;
    }

    /// <summary>
    /// Looks for a newer release and downloads its installer into <paramref name="directory"/>. Returns the
    /// release and the installer's path, or null when there is nothing newer or it could not be fetched whole.
    /// </summary>
    public static async Task<(AppRelease Release, string Installer)?> DownloadNewerAsync(
        HttpClient http, string current, string directory, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
        request.Headers.UserAgent.ParseAdd("Galley"); // GitHub's API wants a client name; nothing identifies the user
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var answer = await http.SendAsync(request, cancellationToken);
        if (!answer.IsSuccessStatusCode)
        {
            return null;
        }

        if (Newer(await answer.Content.ReadAsStringAsync(cancellationToken), current) is not { } release)
        {
            RemoveDownloads(directory, keep: null); // up to date: the installer that brought this version is not needed any more
            return null;
        }

        Directory.CreateDirectory(directory);
        RemoveDownloads(directory, keep: release.InstallerName); // older installers, and what an interrupted download left
        var installer = Path.Combine(directory, release.InstallerName);
        if (await IsIntactAsync(installer, release, cancellationToken))
        {
            return (release, installer); // downloaded earlier
        }

        var part = installer + ".part";
        using (var download = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl))
        {
            download.Headers.UserAgent.ParseAdd("Galley");
            using var file = await http.SendAsync(download, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!file.IsSuccessStatusCode)
            {
                return null;
            }

            // No more than the release says the installer is: a longer answer is not it, and is not kept growing on the disk.
            await using var target = File.Create(part);
            await using var source = await file.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[81920];
            long written = 0;
            int read;
            while (written <= release.Size && (read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                written += read;
            }
        }

        if (!await IsIntactAsync(part, release, cancellationToken))
        {
            File.Delete(part); // cut short or not what the release says: never started
            return null;
        }

        File.Move(part, installer, overwrite: true);
        return (release, installer);
    }

    /// <summary>Empties the folder downloads are kept in (it holds nothing else), except the file named. A file that cannot be removed stays.</summary>
    private static void RemoveDownloads(string directory, string? keep)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(directory).Where(f => !string.Equals(Path.GetFileName(f), keep, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // in use right now: the next check removes it
            }
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
