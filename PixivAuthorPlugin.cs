using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors;

/// <summary>
/// SDK capability adapter: registers itself as the pixiv <see cref="IAuthorSource"/>, <see cref="IArtworkSource"/>,
/// <see cref="IAuthorPostSource"/>, <see cref="ITagDictionary"/>, (SauceNao) <see cref="IReverseImageSearch"/> and the
/// <see cref="IAccountStatus"/> of the <c>account</c> browser-profile slot (SDK 2.1).
/// Runtime ownership and provider policy live below this boundary. Name, version and description come from
/// plugin.json, which the SDK build targets generate from the csproj.
/// Anonymous web requests first; only when pixiv answers not-found or refuses (R-18 / login-only works) is the same
/// URL retried once through the user's signed-in pixiv browser profile (see <see cref="PixivSignedInFallback"/>).
/// Rate-limited and disk-cached so each author is fetched at most once until a forced refresh.
/// </summary>
public sealed class PixivAuthorPlugin : IPlugin, IAuthorSource, IArtworkSource, IAuthorPostSource, ITagDictionary, IReverseImageSearch,
    IAccountStatus
{
    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxJitter = TimeSpan.FromSeconds(3);

    internal const string SignInActionKey = "signIn";
    internal const string SignOutActionKey = "signOut";

    private readonly object _initializationGate = new();
    private PixivRuntime? _runtime;
    private IPluginSettings? _settings;
    private bool _disposed;

    public string ProviderId => PixivFolderNameParser.ProviderId;

    public ImportDestination Destination => PixivSettings.ReadDestination(_settings);

    /// <summary>A pixiv artwork can be fetched again past the cache; the host offers its bulk re-fetch for it.</summary>
    public bool CanRefresh => true;

    public string ServiceName => "SauceNAO";

    /// <summary>The key is the user's own setting; without one the host hides the search.</summary>
    public bool IsConfigured => PixivSettings.ReadSauceNaoKey(_settings) is not null;

    public Task InitializeAsync(IPluginContext context, CancellationToken ct)
    {
        // One limiter for anonymous requests and their signed-in retries: the retry is
        // still a request to pixiv, and it is made with the user's own account.
        var pixivLimiter = new RateLimiter(MinRequestInterval, MaxJitter);
        return InitializeRuntime(context,
            new PixivApiClient(pixivLimiter, context.Log.Info),
            new SauceNaoClient(new RateLimiter(MinRequestInterval, MaxJitter), context.Log.Info),
            createSignedInSession: token => PixivWebViewClient.CreateAsync(context.Browser, pixivLimiter, context.Log.Info, token));
    }

    internal Task InitializeForTests(IPluginContext context, PixivApiClient client, SauceNaoClient? sauceNao = null,
        TimeSpan? disposeTimeout = null, Func<Task>? beforePreviewPromotion = null,
        Func<CancellationToken, Task<IPixivWebSession?>>? createSignedInSession = null)
        => InitializeRuntime(context, client, sauceNao, disposeTimeout, beforePreviewPromotion, createSignedInSession);

    private Task InitializeRuntime(IPluginContext context, PixivApiClient client, SauceNaoClient? sauceNao,
        TimeSpan? disposeTimeout = null, Func<Task>? beforePreviewPromotion = null,
        Func<CancellationToken, Task<IPixivWebSession?>>? createSignedInSession = null)
    {
        lock (_initializationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runtime is not null)
                throw new InvalidOperationException("Pixiv Authors is already initialized.");

            PixivSettings.Define(context.Settings);
            PixivSettings.ImportLegacy(context.Settings, context.StorageDirectory, context.Log.Warn);
            _settings = context.Settings;
            var runtime = new PixivRuntime(context, client, sauceNao, disposeTimeout, beforePreviewPromotion, createSignedInSession);
            _runtime = runtime;
            context.AddAction(new PluginAction(SignInActionKey, "Sign in to pixiv",
                "Opens the pixiv window; sign in yourself and it closes when pixiv is ready. Works pixiv hides from anonymous " +
                "visitors (R-18, login only) are then retried with this account. By default this sign-in is shared with the " +
                "Fanbox plugin (browser profile pixiv-account), unless \"Separate sign-in\" is on in Settings.",
                "Sign in", token => RunActionAsync(runtime.SignInAsync, token)));
            context.AddAction(new PluginAction(SignOutActionKey, "Sign out of pixiv",
                "Removes the pixiv sign-in. By default it is shared with the Fanbox plugin (browser profile pixiv-account), " +
                "so this signs Fanbox out too unless \"Separate sign-in\" is on in Settings.",
                "Sign out", token => RunActionAsync(runtime.SignOutAsync, token)));
            context.Register<IAuthorSource>(this);
            context.Register<IArtworkSource>(this);
            context.Register<IAuthorPostSource>(this);
            context.Register<ITagDictionary>(this);
            context.Register<IReverseImageSearch>(this);
            context.Register<IAccountStatus>(this);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Settings actions run as drain producers with the host's token linked to shutdown (inside the runtime).
    /// Cancellation and shutdown are expected, not failures; anything else (e.g. no WebView2 runtime) reaches
    /// the host, which shows it to the user.
    /// </summary>
    private static async Task RunActionAsync(Func<CancellationToken, Task<bool>> action, CancellationToken ct)
    {
        try
        {
            await action(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    // ── IAuthorSource ────────────────────────────────────────────────

    ParsedAuthor? IAuthorSource.TryParseFolderName(string folderName)
        => PixivFolderNameParser.TryParse(folderName);

    public string GetProfileUrl(AuthorKey key) => PixivFetchCoordinator.GetProfileUrl(key);

    public Task<AuthorInfo?> GetAuthorAsync(AuthorKey key, bool forceRefresh, CancellationToken ct)
        => _runtime?.Fetches.GetAuthorInfoAsync(key, forceRefresh, ct)
           ?? Task.FromResult<AuthorInfo?>(null);

    // ── IAuthorPostSource ────────────────────────────────────────────

    public AuthorKey? TryParseAuthorUrl(string url) => PixivAuthorUrlParser.TryParse(url);

    public Task<IReadOnlyList<ArtworkId>?> ListPostsAsync(AuthorKey author, CancellationToken ct)
        => _runtime?.Fetches.ListAuthorPostsAsync(author, ct)
           ?? Task.FromResult<IReadOnlyList<ArtworkId>?>(null);

    // ── ITagDictionary ───────────────────────────────────────────────

    Task<TagArticle?> ITagDictionary.FetchAsync(string tag, string language, CancellationToken ct)
        => _runtime?.FetchTagAsync(tag, language, ct) ?? Task.FromResult<TagArticle?>(null);

    public TagArticle? TryGetCached(string tag, string language)
        => _runtime?.Tags.TryGetCached(tag, language);

    // ── IArtworkSource ───────────────────────────────────────────────

    ArtworkId? IArtworkSource.TryParseFilename(string fileName)
        => PixivFilenameParser.TryParse(fileName);

    ArtworkId? IArtworkSource.TryParseFolderName(string folderName)
    {
        var parsed = PixivFolderNameParser.TryParse(folderName);
        return parsed is null ? null : new ArtworkId(ProviderId, parsed.Key.Id);
    }

    public ArtworkId? TryParseUrl(string url)
        => PixivFilenameParser.TryParseUrl(url);

    public string GetArtworkUrl(ArtworkId id) => $"https://www.pixiv.net/artworks/{id.Id}";

    public Task<ArtworkFetchResult> FetchAsync(ArtworkId id, ArtworkFetchOptions options, CancellationToken ct)
        => _runtime?.Fetches.FetchAsync(id, options, ct)
           ?? Task.FromResult(ArtworkFetchResult.Failed);

    // ── IReverseImageSearch ──────────────────────────────────────────

    public Task<ReverseImageSearchResult?> SearchAsync(string imagePath, CancellationToken ct)
        => PixivSettings.ReadSauceNaoKey(_settings) is { } apiKey
            ? _runtime?.SearchImageAsync(imagePath, apiKey, ct) ?? Task.FromResult<ReverseImageSearchResult?>(null)
            : Task.FromResult<ReverseImageSearchResult?>(null);

    // ── IAccountStatus ───────────────────────────────────────────────

    /// <summary>The browser-profile slot declared in the csproj (shared with Fanbox as <c>pixiv-account</c> by default).</summary>
    public string Slot => PixivWebViewClient.ProfileSlot;

    /// <summary>
    /// Whether the <c>account</c> profile is signed in to pixiv, and as whom when the name can be found.
    /// Never opens a window. Unknown before initialization, after disposal, without WebView2, or on any
    /// error; only the host's own cancellation is rethrown.
    /// </summary>
    public async Task<AccountStatus> GetStatusAsync(CancellationToken ct)
    {
        var runtime = _runtime;
        if (runtime is null) return new AccountStatus(AccountSignInState.Unknown);
        try
        {
            return await runtime.GetAccountStatusAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return new AccountStatus(AccountSignInState.Unknown);
        }
    }

    internal Task DisposalCompletion => _runtime?.Completion ?? Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        PixivRuntime? runtime;
        lock (_initializationGate)
        {
            _disposed = true;
            runtime = _runtime;
        }
        // Dispose waits for in-flight work up to the drain's own DisposalDeadline; keep that off the host's thread.
        if (runtime is not null)
            await Task.Run(runtime.Dispose).ConfigureAwait(false);
    }
}
