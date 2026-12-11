using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors;

/// <summary>Owns producer admission, HTTP lifetime and the final cache flush.</summary>
internal sealed class PixivRuntime : IDisposable
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly PluginOperationDrain _operations;
    private readonly SauceNaoClient? _sauceNao;
    private readonly Action<string> _log;
    private readonly PixivSignedInFallback? _signedIn;

    /// <param name="createSignedInSession">
    /// Builds the signed-in browser session for the fallback; null leaves every request anonymous.
    /// </param>
    internal PixivRuntime(IPluginContext context, PixivApiClient client, SauceNaoClient? sauceNao, TimeSpan? disposeTimeout = null,
        Func<Task>? beforePreviewPromotion = null,
        Func<CancellationToken, Task<IPixivWebSession?>>? createSignedInSession = null)
    {
        _sauceNao = sauceNao;
        _log = context.Log.Info;
        if (createSignedInSession is not null)
        {
            _signedIn = new PixivSignedInFallback(createSignedInSession, _log, context.Stopping);
            client.SignedInFallback = _signedIn;
        }
        _operations = new PluginOperationDrain(
            nameof(PixivRuntime), disposeTimeout ?? TimeSpan.FromSeconds(10),
            () => _shutdown.Cancel(),
            deadline =>
            {
                // The browser page closes, then the profile lease is returned to the host.
                var browserClosed = _signedIn?.BeginDispose(deadline) ?? Task.CompletedTask;
                try { Fetches.DisposeExecution(); }
                finally { _sauceNao?.Dispose(); }
                return browserClosed;
            },
            () =>
            {
                try { Fetches.DisposePersistence(); }
                finally
                {
                    try { Tags.Dispose(); }
                    finally { _shutdown.Dispose(); }
                }
            },
            pending => _log($"Pixiv shutdown timed out with {pending} producers; cache disposal is deferred."),
            error => _log($"Pixiv shutdown failed: {error.GetType().Name}"));
        Fetches = new PixivFetchCoordinator(context.StorageDirectory, _log, client, _operations, _shutdown.Token, beforePreviewPromotion,
            () => PixivTagLanguage.From(context.Language));
        Tags = new PixivTagDictionary(context.StorageDirectory, _log, client, _operations, _shutdown.Token);
    }

    // Drain callbacks run only after construction has installed this coordinator.
    internal PixivFetchCoordinator Fetches { get; } = null!;

    internal PixivTagDictionary Tags { get; } = null!;
    internal bool IsDisposing => _operations.IsDisposing;
    internal Task Completion => _operations.Completion;

    internal Task<TagArticle?> FetchTagAsync(string tag, string language, CancellationToken ct)
        => _operations.RunProducerAsync(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            return await Tags.FetchAsync(tag, language, linked.Token).ConfigureAwait(false);
        });

    internal Task<ReverseImageSearchResult?> SearchImageAsync(string imagePath, string apiKey, CancellationToken ct)
        => _operations.RunProducerAsync(async () =>
        {
            if (_sauceNao is null) return null;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            try
            {
                var result = await _sauceNao.SearchPixivAsync(imagePath, apiKey, linked.Token).ConfigureAwait(false);
                return result is null ? null : new ReverseImageSearchResult(
                    "SauceNao", new ArtworkId(PixivFolderNameParser.ProviderId, result.PixivId),
                    result.Title, result.AuthorName, result.AuthorId, result.Similarity,
                    result.ThumbnailUrl, result.SourceUrl);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // HTTP diagnostics may contain the API-key query. Log the category only.
                _log($"SauceNao search failed for {Path.GetFileName(imagePath)}: {ex.GetType().Name}");
                return null;
            }
        });

    // The host waits about 20 s for the whole status; the name is a nicety, so it gets part of that.
    private static readonly TimeSpan AccountNameTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The sign-in status of the <c>account</c> slot, as a drain producer linked to shutdown. Unknown without
    /// a signed-in session factory, without WebView2, or on any error; a signed-in status carries the account
    /// name when the anonymous user endpoint gives it in time. Only caller cancellation is rethrown.
    /// </summary>
    internal Task<AccountStatus> GetAccountStatusAsync(CancellationToken ct)
        => _operations.RunProducerAsync(async () =>
        {
            if (_signedIn is null) return new AccountStatus(AccountSignInState.Unknown);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            try
            {
                var (state, userId) = await _signedIn.CheckAccountAsync(linked.Token).ConfigureAwait(false);
                if (state != AccountSignInState.SignedIn || userId is null)
                    return new AccountStatus(state);
                var name = await Fetches.LookUpAccountNameAsync(userId, AccountNameTimeout, linked.Token).ConfigureAwait(false);
                return new AccountStatus(AccountSignInState.SignedIn, name);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Host Stopping or plugin shutdown: no answer.
                return new AccountStatus(AccountSignInState.Unknown);
            }
            catch (Exception ex)
            {
                _log($"pixiv sign-in status failed: {ex.GetType().Name}");
                return new AccountStatus(AccountSignInState.Unknown);
            }
        });

    /// <summary>The Sign in action. Throws when no signed-in session can exist (no WebView2), so the host tells the user.</summary>
    internal Task<bool> SignInAsync(CancellationToken ct)
        => _operations.RunProducerAsync(async () =>
        {
            var signedIn = _signedIn ?? throw new InvalidOperationException("pixiv sign-in is not available.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            return await signedIn.SignInAsync(linked.Token).ConfigureAwait(false);
        });

    /// <summary>The Sign out action.</summary>
    internal Task<bool> SignOutAsync(CancellationToken ct)
        => _operations.RunProducerAsync(async () =>
        {
            var signedIn = _signedIn ?? throw new InvalidOperationException("pixiv sign-in is not available.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            await signedIn.SignOutAsync(linked.Token).ConfigureAwait(false);
            return true;
        });

    public void Dispose() => _operations.Dispose();
}
