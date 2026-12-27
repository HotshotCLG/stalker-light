using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace StalkerLight;

/// <summary>Downloads packs from a private link. A dropped connection carries on where it stopped.</summary>
public sealed class WebSource : IPackSource, IDisposable
{
    private const int MostFailures = 8;
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);
    private readonly Uri _base;
    private readonly TimeSpan _pause;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(20)
    }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 200L << 20 };

    /// <param name="pause">The wait after a first failed try. It doubles each time, up to 30 seconds.</param>
    public WebSource(string link, TimeSpan? pause = null)
    {
        _base = Parse(link) ?? throw new LightException("That game link isn't valid. Copy the whole link you were sent, starting with https://");
        _pause = pause ?? TimeSpan.FromSeconds(1);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("StalkerLight", "1"));
    }

    public static bool LooksLikeLink(string text) => text.Contains("://", StringComparison.Ordinal);

    private static Uri? Parse(string link)
    {
        link = link.Trim();
        if (link.EndsWith(Manifest.FileName, StringComparison.OrdinalIgnoreCase)) link = link[..^Manifest.FileName.Length];
        if (!link.EndsWith('/')) link += "/";
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)) return null;
        // Plain http would let anyone on the way read the link or swap the files.
        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ? uri : null;
    }

    public async Task<byte[]> ReadManifestAsync(CancellationToken token)
    {
        for (var failures = 1; ; failures++)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                using var response = await _http.GetAsync(new Uri(_base, Manifest.FileName), limit.Token).ConfigureAwait(false);
                Check(response.StatusCode);
                return await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            catch (IOException) { }
            if (failures >= 3) throw new LightException("The game server can't be reached right now. Check your internet connection, or try again later.");
            await WaitAsync(failures, token).ConfigureAwait(false);
        }
    }

    public async Task<(string Path, bool Temporary)> FetchAsync(PackEntry pack, string tempFolder, Action<long> received, CancellationToken token)
    {
        var path = Path.Combine(tempFolder, pack.Name + LightInstaller.PartialEnding);
        for (var tries = 1; ; tries++)
        {
            await DownloadAsync(pack, path, received, token).ConfigureAwait(false);
            if (await Manifest.HashFileAsync(path, token).ConfigureAwait(false) == pack.Hash) return (path, true);
            File.Delete(path);
            if (tries == 2)
                throw new LightException("One part keeps arriving damaged: " + pack.Name + ". The game copy on the server may be incomplete. Tell the person who sent you the link.");
        }
    }

    private async Task DownloadAsync(PackEntry pack, string path, Action<long> received, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1 << 17);
        if (file.Length > pack.Size) file.SetLength(0);
        var buffer = new byte[1 << 17];
        var clock = Stopwatch.StartNew();
        var failures = 0;
        while (file.Length < pack.Size)
        {
            var from = file.Length;
            file.Position = from;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                idle.CancelAfter(Quiet);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, pack.Name));
                    if (from > 0) request.Headers.Range = new RangeHeaderValue(from, null);
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        file.SetLength(0);
                        throw new HttpRequestException("The server has a different file.");
                    }
                    Check(response.StatusCode);
                    if (from > 0 && (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != from))
                    {
                        // The server sent the whole file instead of the rest of it.
                        file.SetLength(0);
                        file.Position = 0;
                    }
                    await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                    while (true)
                    {
                        idle.CancelAfter(Quiet);
                        var got = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                        if (got == 0) break;
                        if (file.Position + got > pack.Size)
                            throw new LightException("The game copy on the server is being updated. Try again in a little while.");
                        await SaveAsync(file, buffer.AsMemory(0, got), token).ConfigureAwait(false);
                        failures = 0;
                        if (clock.ElapsedMilliseconds < 250) continue;
                        clock.Restart();
                        received(file.Position);
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { } // nothing arrived for a while
                catch (HttpRequestException) { }
                catch (IOException) { }
            }
            if (file.Length >= pack.Size) break;
            if (++failures > MostFailures)
                throw new LightException("The connection keeps dropping. What you've downloaded is kept, so press Install or update to carry on.");
            await WaitAsync(failures, token).ConfigureAwait(false);
        }
    }

    // A full drive is not a connection problem, so it must not be retried like one.
    private static async Task SaveAsync(FileStream file, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        try { await file.WriteAsync(data, token).ConfigureAwait(false); }
        catch (IOException ex) { throw new LightException("The download couldn't be saved: " + ex.Message); }
    }

    private Task WaitAsync(int failures, CancellationToken token) =>
        Task.Delay(TimeSpan.FromMilliseconds(Math.Min(30_000, _pause.TotalMilliseconds * Math.Pow(2, failures - 1))), token);

    private static void Check(HttpStatusCode status)
    {
        if (status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            throw new LightException("Nothing was found at that game link. Check that you copied all of it. If it worked before, the game may be getting an update, or the link has changed.");
        if (status is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            throw new HttpRequestException("The server answered " + (int)status + ".");
    }

    public void Dispose() => _http.Dispose();
}
