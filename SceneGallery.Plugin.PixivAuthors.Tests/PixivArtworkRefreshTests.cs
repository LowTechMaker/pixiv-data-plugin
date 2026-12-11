using System.Net;
using System.Text;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors.Tests;

/// <summary>
/// The re-fetch behind the host's "fetch artwork data again" run (FetchAsync with
/// BypassCache), the Found/Gone/Failed mapping, and the language every artwork
/// request is made in.
/// </summary>
public sealed class PixivArtworkRefreshTests : IAsyncDisposable
{
    private static readonly ArtworkId Artwork = new(PixivFolderNameParser.ProviderId, "67890");

    private static readonly ArtworkFetchOptions Refresh = new(BypassCache: true);

    private FakePluginContext? _context;
    private readonly List<string> _urls = [];
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();
    private PixivAuthorPlugin? _plugin;

    public async ValueTask DisposeAsync()
    {
        if (_plugin is not null) await _plugin.DisposeAsync();
        _context?.Dispose();
    }

    private async Task<PixivAuthorPlugin> Plugin(string language = "en")
    {
        var client = new PixivApiClient(
            new RateLimiter(TimeSpan.Zero), _ => { }, new Handler(this), [TimeSpan.Zero, TimeSpan.Zero]);
        _plugin = new PixivAuthorPlugin();
        await _plugin.InitializeForTests(_context = new FakePluginContext(language), client);
        return _plugin;
    }

    private void Answer(string title)
        => _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"error":false,"body":{"userId":"42","userName":"Artist","title":"TITLE",
                 "xRestrict":0,"tags":{"tags":[{"tag":"コイカツ!","translation":{"en":"戀活！"}}]}}}
                """.Replace("TITLE", title, StringComparison.Ordinal), Encoding.UTF8, "application/json"),
        });

    [Fact]
    public async Task ARefreshGoesToPixivEvenWithACachedCopyAndReplacesIt()
    {
        var plugin = await Plugin();
        Answer("Old");
        Answer("New");

        Assert.Equal("Old", (await plugin.FetchAsync(Artwork, new ArtworkFetchOptions(), default)).Info?.Title);
        // The ordinary lookup is answered from the cache from here on, which
        // is exactly why a re-fetch needs its own way past it.
        Assert.Equal("Old", (await plugin.FetchAsync(Artwork, new ArtworkFetchOptions(), default)).Info?.Title);
        Assert.Single(_urls);

        Assert.Equal("New", (await plugin.FetchAsync(Artwork, Refresh, default)).Info?.Title);
        Assert.Equal(2, _urls.Count);
        Assert.Equal("New", (await plugin.FetchAsync(Artwork, new ArtworkFetchOptions(), default)).Info?.Title);
        Assert.Equal(2, _urls.Count);
    }

    [Fact]
    public async Task ARefreshThatFindsNothingKeepsWhatWasCached()
    {
        // A deleted or private artwork answers 404. The re-fetch reports it,
        // but must not throw away what the original import did get.
        var plugin = await Plugin();
        Answer("Kept");
        _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NotFound));

        await plugin.FetchAsync(Artwork, new ArtworkFetchOptions(), default);
        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork, Refresh, default)).Status);
        Assert.Equal("Kept", (await plugin.FetchAsync(Artwork, new ArtworkFetchOptions(), default)).Info?.Title);
    }

    [Theory]
    [InlineData("zh-Hant", "lang=zh_tw")]
    [InlineData("ja-JP", "lang=ja")]
    [InlineData("en-US", "lang=en")]
    public async Task ArtworksAreRequestedInTheLanguageTheHostReports(string uiLanguage, string expected)
    {
        // Was hard-coded to English, so every sidecar written at import got
        // English tag translations whatever language the app was in.
        var plugin = await Plugin(uiLanguage);
        Answer("Title");

        await plugin.FetchAsync(Artwork, Refresh, default);

        Assert.Contains(expected, Assert.Single(_urls), StringComparison.Ordinal);
    }

    // The first real run stopped itself within seconds of resuming: every
    // deleted artwork counted as a failure, and a resumed missing-only run
    // retries exactly those first. Deleted and failed must stay apart.
    [Fact]
    public async Task ANotFoundArtworkIsGone()
    {
        var plugin = await Plugin();
        _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"error":true,"message":"","body":[]}""", Encoding.UTF8, "application/json"),
        });

        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork, Refresh, default)).Status);
    }

    [Fact]
    public async Task AnErrorFlagWithSuccessStatusIsGone()
    {
        var plugin = await Plugin();
        _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"error":true,"message":"","body":[]}""", Encoding.UTF8, "application/json"),
        });

        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork, Refresh, default)).Status);
    }

    [Fact]
    public async Task AServerErrorIsAFailureNotAGoneArtwork()
    {
        var plugin = await Plugin();
        for (var i = 0; i < 3; i++)
            _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        Assert.Equal(ArtworkFetchStatus.Failed, (await plugin.FetchAsync(Artwork, Refresh, default)).Status);
    }

    [Fact]
    public async Task AnAnswerWithoutAnAuthorIsAFailureNotAGoneArtwork()
    {
        // A changed response shape says nothing about the artwork; treating it
        // as deleted would stop asking about artworks that are still there.
        var plugin = await Plugin();
        _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"error":false,"body":{"title":"x"}}""", Encoding.UTF8, "application/json"),
        });

        Assert.Equal(ArtworkFetchStatus.Failed, (await plugin.FetchAsync(Artwork, Refresh, default)).Status);
    }

    // IArtworkSource.FetchAsync merged the old FetchArtworkInfoAsync and RefreshArtworkAsync;
    // the ordinary path must report the same three outcomes as the refresh path.
    [Fact]
    public async Task AnOrdinaryFetchReportsFoundGoneAndFailedApart()
    {
        var plugin = await Plugin();
        Answer("Found");
        var found = await plugin.FetchAsync(Artwork, new ArtworkFetchOptions(), default);
        Assert.Equal(ArtworkFetchStatus.Found, found.Status);
        Assert.Equal("Found", found.Info?.Title);

        var gone = new ArtworkId("pixiv", "404404");
        _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        var goneResult = await plugin.FetchAsync(gone, new ArtworkFetchOptions(), default);
        Assert.Equal(ArtworkFetchStatus.Gone, goneResult.Status);
        Assert.Null(goneResult.Info);

        var failing = new ArtworkId("pixiv", "500500");
        for (var i = 0; i < 3; i++)
            _responses.Enqueue(() => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var failed = await plugin.FetchAsync(failing, new ArtworkFetchOptions(), default);
        Assert.Equal(ArtworkFetchStatus.Failed, failed.Status);
        Assert.Null(failed.Info);
    }

    [Fact]
    public async Task AnArtworkOfAnotherProviderIsFailedWithoutAnyRequest()
    {
        var plugin = await Plugin();

        var result = await plugin.FetchAsync(new ArtworkId("bepisdb", "KKSCENE_1"), new ArtworkFetchOptions(), default);

        Assert.Equal(ArtworkFetchStatus.Failed, result.Status);
        Assert.Empty(_urls);
    }

    [Fact]
    public async Task ALookupThatDoesNotPersistIsPromotedLaterWithoutAskingPixivAgain()
    {
        var plugin = await Plugin();
        Answer("Preview");

        var preview = await plugin.FetchAsync(Artwork, new ArtworkFetchOptions(PersistLocally: false), default);
        Assert.False(preview.Info!.IsSavedLocally);
        Assert.False(File.Exists(Path.Combine(_context!.StorageDirectory, "artworks.json")));

        var promoted = await plugin.FetchAsync(Artwork, new ArtworkFetchOptions(), default);
        Assert.True(promoted.Info!.IsSavedLocally);
        Assert.Equal("Preview", promoted.Info.Title);
        Assert.Single(_urls);
    }

    [Fact]
    public async Task APixivArtworkSourceOffersRefreshAndKeepsItsProviderId()
    {
        var plugin = await Plugin();

        Assert.True(plugin.CanRefresh);
        Assert.Equal("pixiv", plugin.ProviderId);
    }

    private sealed class Handler(PixivArtworkRefreshTests owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            owner._urls.Add(request.RequestUri!.ToString());
            if (owner._responses.Count == 0)
                throw new InvalidOperationException("The test issued more HTTP requests than expected.");
            return Task.FromResult(owner._responses.Dequeue()());
        }
    }

}
