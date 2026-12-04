using System.Net;
using System.Security.Cryptography;
using Galley.Core.Updates;

namespace Galley.Core.Tests.Updates;

public sealed class AppUpdatesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "galley-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static string Release(string tag, string asset, long size, string? digest = null, bool draft = false, string host = "https://github.com/bartoszclapinski/Galley") => $$"""
        {"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":false,
         "assets":[{"name":"notes.txt","browser_download_url":"{{host}}/releases/download/{{tag}}/notes.txt","size":3},
                   {"name":"{{asset}}","browser_download_url":"{{host}}/releases/download/{{tag}}/{{asset}}","size":{{size}}{{(digest is null ? "" : $",\"digest\":\"{digest}\"")}}}]}
        """;

    [Theory]
    [InlineData("0.2.1", "0.2.0", true)]
    [InlineData("0.10.0", "0.9.9", true)] // numbers, not text
    [InlineData("1.0", "0.9.9", true)]
    [InlineData("0.2.0", "0.2.0", false)]
    [InlineData("0.1.9", "0.2.0", false)]
    [InlineData("0.2.1", "0.2.0 (not installed)", true)]
    [InlineData("latest", "0.2.0", false)]
    [InlineData("0.2.1-beta", "0.2.0", false)]
    public void A_version_is_newer_only_when_its_numbers_are_higher(string candidate, string current, bool newer) =>
        Assert.Equal(newer, AppUpdates.IsNewer(candidate, current));

    [Fact]
    public void A_newer_release_with_the_installer_is_recognised_and_anything_else_is_not()
    {
        var sha = new string('a', 64);
        var release = AppUpdates.Newer(Release("v0.3.0", "Galley-Setup-0.3.0.exe", 1234, "sha256:" + sha), "0.2.0");

        Assert.Equal(new AppRelease("0.3.0", "Galley-Setup-0.3.0.exe", "https://github.com/bartoszclapinski/Galley/releases/download/v0.3.0/Galley-Setup-0.3.0.exe", 1234, sha), release);
        Assert.Null(AppUpdates.Newer(Release("v0.2.0", "Galley-Setup-0.2.0.exe", 1234), "0.2.0")); // not newer
        Assert.Null(AppUpdates.Newer(Release("v0.3.0", "Galley-Setup-0.3.0.exe", 1234), "0.2.0")); // no checksum: nothing to hold the download to
        Assert.Null(AppUpdates.Newer(Release("v0.3.0", "Galley-Setup-0.3.0.exe", 1234, "md5:abc"), "0.2.0"));
        Assert.Null(AppUpdates.Newer(Release("v0.3.0", "Galley-Setup-0.3.0.exe", 1234, draft: true), "0.2.0"));
        Assert.Null(AppUpdates.Newer(Release("v0.3.0", "Galley-0.3.0.zip", 1234), "0.2.0")); // no installer in it
        Assert.Null(AppUpdates.Newer(Release("v0.3.0", "Galley-Setup-0.3.0.exe", 1234, host: "https://example.com/x"), "0.2.0")); // not from the project's releases
        Assert.Null(AppUpdates.Newer("not json", "0.2.0"));
    }

    [Fact]
    public async Task A_newer_installer_is_downloaded_and_kept_only_when_it_is_whole()
    {
        var bytes = "the installer"u8.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var requests = new List<string>();
        HttpClient Http(string json, byte[] served) => new(new Handler(request =>
        {
            requests.Add(request.RequestUri!.ToString());
            Assert.Equal("Galley", request.Headers.UserAgent.ToString()); // nothing that identifies the user
            return request.RequestUri!.Host == "api.github.com"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served) };
        }));
        var json = Release("v0.3.0", "Galley-Setup-0.3.0.exe", bytes.Length, "sha256:" + sha);

        // Cut short, or changed on the way: not kept.
        Assert.Null(await AppUpdates.DownloadNewerAsync(Http(json, bytes[..5]), "0.2.0", _dir));
        Assert.Null(await AppUpdates.DownloadNewerAsync(Http(json, "THE installer"u8.ToArray()), "0.2.0", _dir));
        Assert.Empty(Directory.GetFiles(_dir));

        var got = await AppUpdates.DownloadNewerAsync(Http(json, bytes), "0.2.0", _dir);
        Assert.Equal(("0.3.0", Path.Combine(_dir, "Galley-Setup-0.3.0.exe")), (got!.Value.Release.Version, got.Value.Installer));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(got.Value.Installer));

        // Already there and whole: not fetched again. Up to date: nothing happens.
        requests.Clear();
        Assert.NotNull(await AppUpdates.DownloadNewerAsync(Http(json, bytes), "0.2.0", _dir));
        Assert.Equal([AppUpdates.LatestReleaseUrl], requests);
        Assert.Null(await AppUpdates.DownloadNewerAsync(Http(json, bytes), "0.3.0", _dir));
        Assert.Empty(Directory.GetFiles(_dir)); // and the installer that brought this version is removed

        // A newer release replaces what was kept: older installers and what an interrupted download left.
        File.WriteAllText(Path.Combine(_dir, "Galley-Setup-0.2.5.exe"), "old");
        File.WriteAllText(Path.Combine(_dir, "Galley-Setup-0.2.6.exe.part"), "half");
        Assert.NotNull(await AppUpdates.DownloadNewerAsync(Http(json, bytes), "0.2.0", _dir));
        Assert.Equal(["Galley-Setup-0.3.0.exe"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}
