using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace StalkerLight.Tests;

public sealed class WebSourceTests : IDisposable
{
    private const string Pack = "a.zip";
    private readonly string _temp = Directory.CreateTempSubdirectory("light-web-").FullName;
    private readonly HttpListener _server = new();
    private readonly string _link;
    private readonly byte[] _data = new byte[3_000_000];
    private readonly List<string?> _ranges = [];
    private int _drops;
    private bool _ignoreRange;
    private bool _damaged;

    public WebSourceTests()
    {
        new Random(3).NextBytes(_data);
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _link = $"http://localhost:{port}/secret/";
        _server.Prefixes.Add($"http://localhost:{port}/");
        _server.Start();
        _ = Task.Run(ServeAsync);
    }

    public void Dispose()
    {
        _server.Close();
        Directory.Delete(_temp, true);
    }

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try { context = await _server.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            try { await AnswerAsync(context); }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { }
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        var response = context.Response;
        if (context.Request.Url!.AbsolutePath != "/secret/" + Pack)
        {
            response.StatusCode = 404;
            response.Close();
            return;
        }
        var range = context.Request.Headers["Range"];
        lock (_ranges) _ranges.Add(range);
        var from = range == null || _ignoreRange ? 0 : int.Parse(range["bytes=".Length..].TrimEnd('-'));
        if (from > 0)
        {
            response.StatusCode = 206;
            response.Headers["Content-Range"] = $"bytes {from}-{_data.Length - 1}/{_data.Length}";
        }
        var body = _data[from..];
        if (_damaged) body[^1] ^= 0xFF;
        response.ContentLength64 = body.Length;
        if (Interlocked.Decrement(ref _drops) >= 0)
        {
            await response.OutputStream.WriteAsync(body.AsMemory(0, body.Length / 2));
            await response.OutputStream.FlushAsync();
            await Task.Delay(200);
            response.Abort();
            return;
        }
        await response.OutputStream.WriteAsync(body);
        response.Close();
    }

    private PackEntry Entry => new(Pack, _data.Length, Convert.ToHexString(SHA256.HashData(_data)));
    private WebSource Source() => new(_link, TimeSpan.FromMilliseconds(5));

    [Fact]
    public async Task CarriesOnAfterDrops()
    {
        _drops = 2;
        using var source = Source();
        var (path, temporary) = await source.FetchAsync(Entry, _temp, _ => { }, default);
        Assert.True(temporary);
        Assert.Equal(_data, File.ReadAllBytes(path));
        Assert.Null(_ranges[0]);
        Assert.StartsWith("bytes=", _ranges[^1]);
    }

    [Fact]
    public async Task CarriesOnFromAnEarlierRun()
    {
        File.WriteAllBytes(Path.Combine(_temp, Pack + LightInstaller.PartialEnding), _data[..1_000_000]);
        using var source = Source();
        var (path, _) = await source.FetchAsync(Entry, _temp, _ => { }, default);
        Assert.Equal(_data, File.ReadAllBytes(path));
        Assert.Equal("bytes=1000000-", Assert.Single(_ranges));
    }

    [Fact]
    public async Task StartsOverWhenTheServerCantResume()
    {
        _ignoreRange = true;
        File.WriteAllBytes(Path.Combine(_temp, Pack + LightInstaller.PartialEnding), new byte[1_000_000]);
        using var source = Source();
        var (path, _) = await source.FetchAsync(Entry, _temp, _ => { }, default);
        Assert.Equal(_data, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task RefusesDamagedDownloads()
    {
        _damaged = true;
        using var source = Source();
        await Assert.ThrowsAsync<LightException>(() => source.FetchAsync(Entry, _temp, _ => { }, default));
        Assert.Empty(Directory.GetFiles(_temp));
    }

    [Fact]
    public async Task ExplainsAWrongLink()
    {
        using var source = Source();
        var problem = await Assert.ThrowsAsync<LightException>(() => source.ReadManifestAsync(default));
        Assert.Contains("game link", problem.Message);
    }

    [Theory]
    [InlineData("http://example.com/game/")]
    [InlineData("ftp://example.com/game/")]
    [InlineData("https://")]
    public void RefusesUnsafeLinks(string link) => Assert.Throws<LightException>(() => new WebSource(link));
}
