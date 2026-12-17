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
