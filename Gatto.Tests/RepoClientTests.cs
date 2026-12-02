using System.Net;
using Gatto.Core.Repos;

namespace Gatto.Tests;

//the repository client on a fake handler, so no test reaches a real host
public class RepoClientTests
{
    private static readonly Uri Index = new("https://raw.githubusercontent.com/someone/tools/HEAD/index.json");

    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add(request);
            return answer(request, ct);
        }
    }

    //a body whose length nothing announces, so only the count of bytes read can stop it
    private sealed class Unannounced(Stream inner) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => inner.CopyToAsync(stream);
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(inner);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    //a body that never sends a byte until its token is cancelled
    private sealed class Stalled : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    private static (RepoClient, Fake) With(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        var fake = new Fake(answer);
        return (RepoClient.Create(fake), fake);
    }

    private static (RepoClient, Fake) With(HttpResponseMessage res) => With((_, _) => Task.FromResult(res));

    [Fact]
    public async Task A_200_UNDER_THE_CAP_RETURNS_THE_BYTES()
    {
        var (client, _) = With(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        var got = await client.GetAsync(Index, 3, CancellationToken.None);
        Assert.Equal(FetchKind.Bytes, got.Kind);
        Assert.Equal([1, 2, 3], got.Bytes);
    }

    [Fact]
    public async Task AN_ANNOUNCED_LENGTH_OVER_THE_CAP_STOPS_BEFORE_THE_BODY()
    {
        var (client, _) = With(new HttpResponseMessage(HttpStatusCode.OK) { Content = new Unannounced(new Stalled()) { Headers = { ContentLength = 11 } } });
        Assert.Equal(FetchKind.TooLarge, (await client.GetAsync(Index, 10, CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task A_STREAMED_BODY_ONE_BYTE_OVER_THE_CAP_STOPS()
    {
        var (client, _) = With(new HttpResponseMessage(HttpStatusCode.OK) { Content = new Unannounced(new MemoryStream(new byte[11])) });
        Assert.Equal(FetchKind.TooLarge, (await client.GetAsync(Index, 10, CancellationToken.None)).Kind);
        var (exact, _) = With(new HttpResponseMessage(HttpStatusCode.OK) { Content = new Unannounced(new MemoryStream(new byte[10])) });
        Assert.Equal(FetchKind.Bytes, (await exact.GetAsync(Index, 10, CancellationToken.None)).Kind);
    }

    [Theory]
    [InlineData("https://elsewhere.example/a/b?c=d", "elsewhere.example")]
    [InlineData("/moved/index.json", "raw.githubusercontent.com")]
    [InlineData(null, null)]
    public async Task A_REDIRECT_IS_NOT_FOLLOWED_AND_NAMES_ITS_HOST(string? location, string? host)
    {
        var res = new HttpResponseMessage(HttpStatusCode.Found);
        if (location is not null) res.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        var (client, fake) = With(res);
        var got = await client.GetAsync(Index, 10, CancellationToken.None);
        Assert.Equal(new FetchOutcome(FetchKind.Redirect, Status: 302, RedirectHost: host), got);
        Assert.Single(fake.Sent);
    }

    [Fact]
    public async Task ANOTHER_STATUS_IS_RETURNED_AS_IT_IS()
    {
        var (client, _) = With(new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Equal(new FetchOutcome(FetchKind.Status, Status: 404), await client.GetAsync(Index, 10, CancellationToken.None));
    }

    [Fact]
    public async Task PLAIN_HTTP_IS_REFUSED_BEFORE_ANY_SEND()
    {
        var (client, fake) = With(new HttpResponseMessage(HttpStatusCode.OK));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync(new Uri("http://raw.githubusercontent.com/a/b/HEAD/index.json"), 10, CancellationToken.None));
        Assert.Empty(fake.Sent);
    }

    [Fact]
    public async Task THE_REQUEST_HOLDS_THE_ONE_HEADER()
    {
        var (client, fake) = With(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) });
        await client.GetAsync(Index, 10, CancellationToken.None);
        var req = Assert.Single(fake.Sent);
        var header = Assert.Single(req.Headers);
        Assert.Equal("User-Agent", header.Key);
        Assert.Equal("gatto/" + Gatto.Core.GattoVersion.String, Assert.Single(header.Value));
    }

    [Fact]
    public async Task A_DEADLINE_THAT_PASSES_IS_NO_ANSWER()
    {
        var (client, _) = With(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(HttpStatusCode.OK); });
        Assert.Equal(FetchKind.NoAnswer, (await client.GetAsync(Index, 10, CancellationToken.None, TimeSpan.FromMilliseconds(50))).Kind);
    }

    [Fact]
    public async Task A_REFUSED_CONNECTION_IS_NO_ANSWER()
    {
        var (client, _) = With((_, _) => throw new HttpRequestException("refused"));
        Assert.Equal(FetchKind.NoAnswer, (await client.GetAsync(Index, 10, CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task THE_USERS_CANCEL_MID_BODY_THROWS()
    {
        using var user = new CancellationTokenSource();
        var (client, _) = With(new HttpResponseMessage(HttpStatusCode.OK) { Content = new Unannounced(new Stalled()) });
        var get = client.GetAsync(Index, 10, user.Token, TimeSpan.FromMinutes(5));
        user.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => get);
    }
}
