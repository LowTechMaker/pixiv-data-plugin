using System.Net;
using System.Text;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors.Tests;

/// <summary>Finding an author from a page address and listing their posts (IAuthorPostSource).</summary>
public sealed class PixivAuthorPostListTests
{
    [Theory]
    [InlineData("https://www.pixiv.net/users/28254002", "28254002")]
    [InlineData("https://www.pixiv.net/en/users/28254002", "28254002")]
    [InlineData("https://www.pixiv.net/zh-tw/users/28254002/illustrations", "28254002")]
    [InlineData("  http://pixiv.net/users/0028254002?x=1  ", "28254002")]
    [InlineData("https://www.pixiv.net/member.php?id=28254002", "28254002")]
    [InlineData("https://www.pixiv.net/member_illust.php?mode=medium&id=28254002", "28254002")]
    public void AuthorPageAddressesYieldTheAuthor(string url, string id)
        => Assert.Equal(new AuthorKey("pixiv", id), PixivAuthorUrlParser.TryParse(url));

    [Theory]
    [InlineData("https://www.pixiv.net/artworks/123456789")]
    [InlineData("https://www.pixiv.net/users/")]
    [InlineData("https://www.pixiv.net/users/abc")]
    [InlineData("https://www.pixiv.net/users/0")]
    [InlineData("https://www.pixiv.net/member.php?id=abc")]
    [InlineData("https://example.com/users/28254002")]
    [InlineData("https://notpixiv.net/users/28254002")]
    [InlineData("not a url")]
    [InlineData("")]
    public void AnythingElseIsNotAnAuthorPage(string url) => Assert.Null(PixivAuthorUrlParser.TryParse(url));

    [Fact]
    public async Task PostListIsNewestFirstAndCoversIllustsAndMangaButNotNovels()
    {
        const string json = """
            {"error":false,"body":{
              "illusts":{"900":null,"1000":null,"95":null},
              "manga":{"1100":null,"not-an-id":null},
              "novels":{"5000":null}}}
            """;
        var handler = new StubHandler(HttpStatusCode.OK, json);
        using var client = new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, handler);

        var ids = await client.FetchAuthorArtworkIdsAsync("42", CancellationToken.None);

        Assert.Equal(["1100", "1000", "900", "95"], ids);
        Assert.Equal("https://www.pixiv.net/ajax/user/42/profile/all?lang=en", handler.RequestUri?.AbsoluteUri);
    }

    [Fact]
    public async Task AnAuthorWithNoPostsGetsAnEmptyListNotNull()
    {
        using var client = new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { },
            new StubHandler(HttpStatusCode.OK, """{"error":false,"body":{"illusts":[],"manga":[],"novels":[]}}"""));

        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(
            await client.FetchAuthorArtworkIdsAsync("42", CancellationToken.None)));
    }

    [Fact]
    public async Task AMissingAuthorIsNullAndASchemaChangeThrows()
    {
        using var gone = new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new StubHandler(HttpStatusCode.NotFound, ""));
        Assert.Null(await gone.FetchAuthorArtworkIdsAsync("42", CancellationToken.None));

        using var errored = new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { },
            new StubHandler(HttpStatusCode.OK, """{"error":true,"message":"x"}"""));
        Assert.Null(await errored.FetchAuthorArtworkIdsAsync("42", CancellationToken.None));

        using var drifted = new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new StubHandler(HttpStatusCode.OK, """{"error":false}"""));
        await Assert.ThrowsAsync<InvalidDataException>(() => drifted.FetchAuthorArtworkIdsAsync("42", CancellationToken.None));
    }

    [Fact]
    public async Task PluginListsPostsAsArtworkIdsAndReportsAFailureAsNull()
    {
        using var context = new FakePluginContext();
        await using var plugin = new PixivAuthorPlugin();
        await plugin.InitializeForTests(context,
            new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { },
                new StubHandler(HttpStatusCode.OK, """{"error":false,"body":{"illusts":{"7":null,"9":null}}}""")));
        var source = context.Capability<IAuthorPostSource>();

        var posts = await source.ListPostsAsync(new AuthorKey("pixiv", "42"), CancellationToken.None);
        Assert.Equal([new ArtworkId("pixiv", "9"), new ArtworkId("pixiv", "7")], posts);
        Assert.Null(await source.ListPostsAsync(new AuthorKey("other", "42"), CancellationToken.None));
        Assert.Equal(new AuthorKey("pixiv", "5"), source.TryParseAuthorUrl("https://www.pixiv.net/users/5"));
        Assert.Equal("pixiv", source.ProviderId);

        using var failingContext = new FakePluginContext();
        await using var failing = new PixivAuthorPlugin();
        await failing.InitializeForTests(failingContext,
            new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new StubHandler(HttpStatusCode.Forbidden, ""),
                [TimeSpan.Zero]));
        Assert.Null(await failing.ListPostsAsync(new AuthorKey("pixiv", "42"), CancellationToken.None));
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
