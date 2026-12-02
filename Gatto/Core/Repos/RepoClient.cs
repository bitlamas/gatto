namespace Gatto.Core.Repos;

public enum FetchKind { Bytes, Status, Redirect, TooLarge, NoAnswer }

//what one GET came back with: bytes, another status, a redirect and its host, too large, or no answer
public sealed record FetchOutcome(FetchKind Kind, byte[]? Bytes = null, int Status = 0, string? RedirectHost = null)
{
    public static FetchOutcome Of(byte[] bytes) => new(FetchKind.Bytes, Bytes: bytes);
}

//the one client a repository is read through: https, no redirect, no cache, a counted body and the deadline held in the call's own token
public sealed class RepoClient(HttpClient http)
{
    public const long IndexCap = 1024 * 1024;
    public const long FileCap = 2 * 1024 * 1024;
    private static readonly TimeSpan Connect = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IndexDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FileDeadline = TimeSpan.FromSeconds(60);

    //a handler from a test stands in for the network, the real one refuses to follow a redirect
    public static RepoClient Create(HttpMessageHandler? handler = null) =>
        new(new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = Connect }) { Timeout = Timeout.InfiniteTimeSpan });

    //an index gets the shorter deadline, a file the longer one, unless the caller names its own
    public async Task<FetchOutcome> GetAsync(Uri uri, long cap, CancellationToken userCt, TimeSpan? deadline = null)
    {
        if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("a repository is read over https only");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(userCt);
        cts.CancelAfter(deadline ?? (cap <= IndexCap ? IndexDeadline : FileDeadline));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("User-Agent", "gatto/" + GattoVersion.String);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var status = (int)res.StatusCode;
            if (status is >= 300 and < 400) return new(FetchKind.Redirect, Status: status, RedirectHost: HostOf(uri, res.Headers.Location));
            if (status != 200) return new(FetchKind.Status, Status: status);
            if (res.Content.Headers.ContentLength > cap) return new(FetchKind.TooLarge);
            await using var body = await res.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int n;
            while ((n = await body.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + n > cap) return new(FetchKind.TooLarge);
                buffer.Write(chunk, 0, n);
            }
            return FetchOutcome.Of(buffer.ToArray());
        }
        catch (OperationCanceledException) when (userCt.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(FetchKind.NoAnswer); }
        catch (HttpRequestException) { return new(FetchKind.NoAnswer); }
        catch (IOException) { return new(FetchKind.NoAnswer); }
    }

    //the host alone, never its path or query, and a relative location is the host gatto asked
    private static string? HostOf(Uri asked, Uri? location) =>
        location is null ? null : (location.IsAbsoluteUri ? location : new Uri(asked, location)).Host;
}
