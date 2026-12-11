using System.Net;
using System.Text;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors.Tests;

public sealed class PixivLifetimeTests
{
    [Fact]
    public async Task Dispose_WithAdmittedPreviewPromotion_WaitsForCommitAndFlushesWithoutRefetch()
    {
        using var context = new FakePluginContext();
        var storage = context.StorageDirectory;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(new StringContent("""{"body":{"userId":"42","userName":"Artist","title":"Promoted","tags":{"tags":[]}}}"""));
        await using var plugin = new PixivAuthorPlugin();
        await plugin.InitializeForTests(context, new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, handler, []),
            disposeTimeout: TimeSpan.Zero, beforePreviewPromotion: () => { started.TrySetResult(); return release.Task; });
        var id = new ArtworkId("pixiv", "67890");
        var preview = await plugin.FetchAsync(id, new ArtworkFetchOptions(PersistLocally: false), default);
        Assert.False(preview.Info!.IsSavedLocally);
        var promotion = plugin.FetchAsync(id, new ArtworkFetchOptions(), default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await plugin.DisposeAsync();
        try { Assert.False(plugin.DisposalCompletion.IsCompleted); }
        finally { release.TrySetResult(); }
        Assert.True((await promotion).Info!.IsSavedLocally);
        await plugin.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.RequestCount);
        using (var reloaded = new ArtworkDiskCache(storage, _ => { }))
        {
            Assert.True(reloaded.TryGet(id.Id, out var entry));
            Assert.Equal("Promoted", entry.Title);
        }
    }

    [Fact]
    public async Task Dispose_WithEncoderStillRunning_DefersPersistenceUntilProducerEnds()
    {
        using var context = new FakePluginContext();
        var storage = context.StorageDirectory;
        var image = Path.Combine(storage, "input.png");
        await File.WriteAllBytesAsync(image, [1]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler();
        var sauce = new SauceNaoClient(new RateLimiter(TimeSpan.Zero), _ => { }, handler, async (_, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return new MemoryStream([1]);
        });
        await using var plugin = new PixivAuthorPlugin();
        await plugin.InitializeForTests(context,
            new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new Handler(), []), sauce, TimeSpan.Zero);
        context.Settings.Set(PixivSettings.SauceNaoKey, "private-key");
        var search = plugin.SearchAsync(image, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await plugin.DisposeAsync();
        try
        {
            Assert.True(handler.Disposed);
            Assert.False(plugin.DisposalCompletion.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => plugin.SearchAsync(image, default));
        }
        finally { release.TrySetResult(); }
        await Record.ExceptionAsync(async () => await search);
        await plugin.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        await plugin.DisposeAsync();
        Assert.Equal(1, handler.DisposeCount);
    }

    [Fact]
    public async Task Dispose_TracksSharedProducerAfterItsOnlyWaiterCancels()
    {
        using var context = new FakePluginContext();
        var storage = context.StorageDirectory;
        var body = new PixivRefreshTests.GatedContent("{\"body\":{\"name\":\"Artist\"}}");
        await using var plugin = new PixivAuthorPlugin();
        await plugin.InitializeForTests(context,
            new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new Handler(body), []), disposeTimeout: TimeSpan.Zero);
        using var caller = new CancellationTokenSource();
        var fetch = plugin.GetAuthorAsync(new AuthorKey("pixiv", "12345"), false, caller.Token);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await fetch);
        await plugin.DisposeAsync();
        try { Assert.False(plugin.DisposalCompletion.IsCompleted); }
        finally { body.Release.TrySetResult(); }
        await plugin.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        // This transport deliberately ignores cancellation after headers. Its late successful
        // result must still commit before the deferred final flush, even without any waiters.
        using (var reloaded = new AuthorDiskCache(storage, _ => { }))
        {
            Assert.True(reloaded.TryGet("12345", out var entry));
            Assert.Equal("Artist", entry.Name);
        }
    }

    [Fact]
    public async Task Dispose_TracksTagProducerAfterItsOnlyWaiterCancels()
    {
        using var context = new FakePluginContext();
        var storage = context.StorageDirectory;
        var body = new PixivRefreshTests.GatedContent("""{"error":false,"body":{"tag":"test","pixpedia":{"abstract":"article"}}}""");
        await using var plugin = new PixivAuthorPlugin();
        await plugin.InitializeForTests(context,
            new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new Handler(body), []), disposeTimeout: TimeSpan.Zero);

        using var caller = new CancellationTokenSource();
        var fetch = ((ITagDictionary)plugin).FetchAsync("test", "en", caller.Token);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await fetch);

        await plugin.DisposeAsync();
        try { Assert.False(plugin.DisposalCompletion.IsCompleted); }
        finally { body.Release.TrySetResult(); }
        await plugin.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TagFetch_CancelledWaiterDoesNotCancelOtherWaiterOrSharedCacheCommit()
    {
        using var context = new FakePluginContext();
        var storage = context.StorageDirectory;
        var body = new PixivRefreshTests.GatedContent("""{"error":false,"body":{"tag":"test","pixpedia":{"abstract":"article"}}}""");
        var handler = new Handler(body);
        await using var plugin = new PixivAuthorPlugin();
        await plugin.InitializeForTests(context,
            new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, handler, []));

        using var cancelledCaller = new CancellationTokenSource();
        var first = ((ITagDictionary)plugin).FetchAsync("test", "en", cancelledCaller.Token);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = ((ITagDictionary)plugin).FetchAsync("test", "en", CancellationToken.None);
        cancelledCaller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await first);
        body.Release.TrySetResult();

        var article = await second;
        Assert.NotNull(article);
        Assert.Equal("article", article.Summary);
        Assert.Equal(1, handler.RequestCount);
        await plugin.DisposeAsync();
        await plugin.DisposalCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        using (var reloaded = new TagDiskCache(storage, _ => { }))
        {
            Assert.True(reloaded.TryGet("test", "en", out var cachedArticle));
            Assert.Equal("article", cachedArticle!.Summary);
        }
    }

    [Fact]
    public async Task Dispose_RejectsNewFetches()
    {
        using var context = new FakePluginContext();
        var storage = context.StorageDirectory;
        await using var plugin = new PixivAuthorPlugin();
        await plugin.InitializeForTests(context, new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new Handler(), []));
        await plugin.DisposeAsync();
        try
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => plugin.GetAuthorAsync(new AuthorKey("pixiv", "12345"), false, default));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => plugin.FetchAsync(new ArtworkId("pixiv", "67890"), new ArtworkFetchOptions(), default));
        }
        finally { Directory.Delete(storage, recursive: true); }
    }

    private sealed class Handler(HttpContent? content = null) : HttpMessageHandler
    {
        internal bool Disposed { get; private set; }
        internal int DisposeCount { get; private set; }
        internal int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content ?? new StringContent("{}", Encoding.UTF8, "application/json") });
        }
        protected override void Dispose(bool disposing) { Disposed = true; DisposeCount++; base.Dispose(disposing); }
    }
}
