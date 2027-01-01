using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

public sealed class UpdaterTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("rafferty-update-").FullName;
    private readonly byte[] _release = RandomNumberGenerator.GetBytes(300_000);
    private string Target => Path.Combine(_folder, "Rafferty.exe");
    private AppPaths Paths => new(_folder);

    public UpdaterTests() => File.WriteAllText(Target, "old");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Json(string tag, byte[] file, string? digest = null, string url = "https://github.com/Dav-Sargsyan/rafferty/releases/download/v9/Rafferty.exe", bool prerelease = false) =>
        $$"""{"tag_name":"{{tag}}","draft":false,"prerelease":{{(prerelease ? "true" : "false")}},"assets":[{"name":"Rafferty.exe","size":{{file.Length}},"digest":"{{digest ?? "sha256:" + Convert.ToHexStringLower(SHA256.HashData(file))}}","browser_download_url":"{{url}}"}]}""";

    private sealed class Server(string json, byte[] file) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.Host == "api.github.com" ? new StringContent(json) : new ByteArrayContent(file)
            });
    }

    private Updater Create(string json) => new(Paths, Target, new Version(2, 0, 3, 0), new AppLog(Path.Combine(_folder, "logs")), () => new HttpClient(new Server(json, _release)));

    [Fact]
    public async Task ANewVersionIsDownloadedCheckedAndInstalledAtTheNextStart()
    {
        var updater = Create(Json("v2.1.0", _release));
        await updater.CheckAsync();
        Assert.Equal(new UpdateInfo(UpdateState.Ready, "2.1.0", 100), updater.Info);
        Assert.Equal("old", File.ReadAllText(Target));

        var file = Updater.TakePending(Paths, Target, new Version(2, 0, 3, 0));
        Assert.NotNull(file);
        Assert.True(Updater.Apply(file, Target));
        Assert.Equal(_release, File.ReadAllBytes(Target));
        Assert.False(File.GetAttributes(Target).HasFlag(FileAttributes.Hidden));
        // One attempt per download: a failed installation must not loop.
        Assert.Null(Updater.TakePending(Paths, Target, new Version(2, 0, 3, 0)));
    }

    /// <summary>GitHub with its API closed for this address: only the ordinary pages answer.</summary>
    private sealed class Pages(string tag, byte[] file, string? sums, bool api = false) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var address = request.RequestUri!.AbsoluteUri;
            Asked.Add(address);
            HttpResponseMessage Answer(HttpStatusCode code, HttpContent? content = null) => new(code) { Content = content, RequestMessage = request };
            if (request.RequestUri.Host == "api.github.com") return Task.FromResult(api ? Answer(HttpStatusCode.OK, new StringContent(Json(tag, file))) : Answer(HttpStatusCode.Forbidden));
            if (address.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                request.RequestUri = new Uri($"https://github.com/Dav-Sargsyan/rafferty/releases/tag/{tag}");
                return Task.FromResult(Answer(HttpStatusCode.OK));
            }
            if (address.EndsWith(".sha256", StringComparison.Ordinal)) return Task.FromResult(sums is null ? Answer(HttpStatusCode.NotFound) : Answer(HttpStatusCode.OK, new StringContent(sums)));
            return Task.FromResult(Answer(HttpStatusCode.OK, new ByteArrayContent(file)));
        }
    }

    private async Task<UpdateInfo> CheckAsync(Pages pages)
    {
        var updater = new Updater(Paths, Target, new Version(2, 0, 3, 0), new AppLog(Path.Combine(_folder, "logs")), () => new HttpClient(pages));
        await updater.CheckAsync();
        return updater.Info;
    }

    private string Sums => $"{Convert.ToHexStringLower(SHA256.HashData(_release))}  Rafferty.exe\n";

    [Fact]
    public async Task UpdatesArriveWithoutTheLimitedApi()
    {
        var pages = new Pages("v2.1.0", _release, Sums);
        Assert.Equal(new UpdateInfo(UpdateState.Ready, "2.1.0", 100), await CheckAsync(pages));
        Assert.DoesNotContain(pages.Asked, a => a.Contains("api.github.com", StringComparison.Ordinal));
        Assert.Contains("https://github.com/Dav-Sargsyan/rafferty/releases/download/v2.1.0/Rafferty.exe", pages.Asked);
        Assert.NotNull(Updater.TakePending(Paths, Target, new Version(2, 0, 3)));
    }

    [Fact]
    public async Task TheLatestVersionIsRecognisedWithOneQuestion()
    {
        var pages = new Pages("v2.0.3", _release, null);
        Assert.Equal(UpdateState.Idle, (await CheckAsync(pages)).State);
        Assert.Single(pages.Asked);
    }

    [Fact]
    public async Task ReleasesWithoutAHashFileAreStillFoundThroughTheApi()
    {
        Assert.Equal(UpdateState.Ready, (await CheckAsync(new Pages("v2.1.0", _release, null, api: true))).State);
        Assert.Equal(UpdateState.Failed, (await CheckAsync(new Pages("v2.1.0", _release, null))).State);
    }

    [Fact]
    public async Task AWrongPublishedHashStopsTheUpdate()
    {
        Assert.Equal(UpdateState.Failed, (await CheckAsync(new Pages("v2.1.0", _release, new string('0', 64) + "  Rafferty.exe"))).State);
        Assert.False(File.Exists(Updater.UpdateFile(Target)));
    }

    [Fact]
    public void OnlyThisProgramsReleasePagesCount()
    {
        Assert.Equal("v2.1.0", Updater.TagOf(new Uri("https://github.com/Dav-Sargsyan/rafferty/releases/tag/v2.1.0"))?.Tag);
        Assert.Null(Updater.TagOf(new Uri("https://github.com/someone/rafferty/releases/tag/v2.1.0")));
        Assert.Null(Updater.TagOf(new Uri("https://github.com/Dav-Sargsyan/rafferty/releases")));
        Assert.Null(Updater.HashOf("<html>not a hash</html>"));
    }

    [Fact]
    public async Task ADamagedDownloadIsThrownAway()
    {
        var updater = Create(Json("v2.1.0", _release, "sha256:" + new string('0', 64)));
        await updater.CheckAsync();
        Assert.Equal(UpdateState.Failed, updater.Info.State);
        Assert.False(File.Exists(Updater.UpdateFile(Target)));
        Assert.Null(Updater.TakePending(Paths, Target, new Version(2, 0, 3)));
    }

    [Fact]
    public async Task AFileChangedAfterTheDownloadIsNotStarted()
    {
        await Create(Json("v2.1.0", _release)).CheckAsync();
        var file = Updater.UpdateFile(Target);
        File.SetAttributes(file, FileAttributes.Normal);
        File.AppendAllText(file, "x");
        Assert.Null(Updater.TakePending(Paths, Target, new Version(2, 0, 3)));
        Assert.False(File.Exists(file));
    }

    [Theory]
    [InlineData("v2.0.3")]
    [InlineData("v2.0.2")]
    public async Task TheSameOrAnOlderVersionIsIgnored(string tag)
    {
        var updater = Create(Json(tag, _release));
        await updater.CheckAsync();
        Assert.Equal(UpdateState.Idle, updater.Info.State);
        Assert.False(File.Exists(Updater.UpdateFile(Target)));
    }

    [Fact]
    public void OnlyThisProgramsSignedOffReleasesAreAccepted()
    {
        Assert.NotNull(Updater.Parse(Json("v2.1.0", _release)));
        Assert.Null(Updater.Parse(Json("v2.1.0", _release, url: "https://example.com/Rafferty.exe")));
        Assert.Null(Updater.Parse(Json("v2.1.0", _release, digest: "md5:1")));
        Assert.Null(Updater.Parse(Json("v2.1.0", _release, prerelease: true)));
        Assert.Null(Updater.Parse(Json("latest", _release)));
    }

    [Fact]
    public void AnInstallerOnlyReplacesItsOwnProgram() => Assert.False(Updater.Apply(Path.Combine(_folder, "other.exe"), Target));
}
