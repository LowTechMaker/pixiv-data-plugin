using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors;

/// <summary>What pixiv answered to a signed-in request: the HTTP status and the body text, unread.</summary>
internal readonly record struct PixivWebResponse(int StatusCode, string Body);

/// <summary>
/// The seam <see cref="PixivApiClient"/> retries through when an anonymous
/// answer was negative. Null means "no signed-in answer": unavailable, not
/// signed in, or it failed — the anonymous outcome then stands.
/// </summary>
internal interface IPixivSignedInFetcher
{
    Task<PixivWebResponse?> TryGetAsync(string url, CancellationToken ct);
}

/// <summary>A signed-in pixiv browser session (production: <see cref="PixivWebViewClient"/>).</summary>
internal interface IPixivWebSession
{
    /// <summary>Whether the profile is shared with another plugin (e.g. Fanbox on <c>pixiv-account</c>).</summary>
    bool IsShared { get; }

    /// <summary>GETs <paramref name="url"/> with the profile's cookies. Throws when pixiv could not be reached.</summary>
    Task<PixivWebResponse> GetAsync(string url, CancellationToken ct);

    /// <summary>Whether the profile holds a signed-in pixiv session. Never exposes the cookie itself.</summary>
    Task<bool> IsSignedInAsync(CancellationToken ct);

    /// <summary>
    /// The signed-in account's numeric pixiv id (the digits before '_' in
    /// <c>PHPSESSID</c>), or null when the profile is not signed in. Nothing
    /// else of the cookie is exposed. Callers keep the id in memory only and
    /// never log it or put it in an exception.
    /// </summary>
    Task<string?> GetSignedInUserIdAsync(CancellationToken ct);

    /// <summary>Shows the pixiv login window until a session appears or the user's time runs out.</summary>
    Task<bool> SignInAsync(CancellationToken ct);

    Task SignOutAsync(CancellationToken ct);

    /// <summary>Starts teardown (page, then lease); the task is actual completion.</summary>
    Task BeginDispose(DisposalDeadline deadline);
}

/// <summary>
/// Owns the signed-in session for <see cref="PixivApiClient.SignedInFallback"/>
/// and the Sign in / Sign out actions: created lazily on first need, at most
/// once at a time, and torn down by the runtime's drain.
/// Once a fallback finds the profile signed out, it stops asking (no window,
/// no navigation) until the Sign in action succeeds or a sign-in status check
/// (<see cref="CheckAccountAsync"/>) finds a signed-in session.
/// </summary>
internal sealed class PixivSignedInFallback : IPixivSignedInFetcher
{
    private readonly Func<CancellationToken, Task<IPixivWebSession?>> _createSession;
    private readonly Action<string> _log;
    private readonly CancellationToken _stopping;
    private readonly SemaphoreSlim _creation = new(1, 1);
    private readonly object _gate = new();
    private IPixivWebSession? _session;
    private bool _disposalStarted;
    private bool _knownSignedOut;
    private bool _unavailableLogged;

    /// <param name="createSession">Builds the session; null when WebView2 is not installed.</param>
    /// <param name="stopping">The host's <see cref="IPluginContext.Stopping"/>: cancels any fallback in progress.</param>
    internal PixivSignedInFallback(
        Func<CancellationToken, Task<IPixivWebSession?>> createSession,
        Action<string> log,
        CancellationToken stopping)
    {
        _createSession = createSession;
        _log = log;
        _stopping = stopping;
    }

    /// <summary>True after a fallback, a status check or Sign out found no session, until Sign in or a status check finds one.</summary>
    internal bool KnownSignedOut { get { lock (_gate) return _knownSignedOut; } }

    public async Task<PixivWebResponse?> TryGetAsync(string url, CancellationToken ct)
    {
        if (KnownSignedOut) return null;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
        try
        {
            var session = await GetSessionAsync(linked.Token).ConfigureAwait(false);
            if (session is null) return null;

            if (!await session.IsSignedInAsync(linked.Token).ConfigureAwait(false))
            {
                MarkSignedOut();
                return null;
            }
            return await session.GetAsync(url, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Category only: a WebView error must not carry anything from the session into the log.
            _log($"pixiv signed-in retry failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// The sign-in status (<see cref="IAccountStatus"/>). Asks the profile even after an earlier check found it
    /// signed out — the user may have signed in since, e.g. through Fanbox on the shared profile — and records
    /// the answer: signed in re-enables the fallback, signed out stops it, as Sign in / Sign out do.
    /// Unknown when the WebView2 runtime is missing, the plugin is shutting down, or the check fails (logged by
    /// exception type only). Never shows a window. The user id is for the caller's in-memory name lookup only:
    /// it must not be logged or stored. Cancellation (caller or host <c>Stopping</c>) is rethrown.
    /// </summary>
    internal async Task<(AccountSignInState State, string? UserId)> CheckAccountAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            var session = await GetSessionAsync(linked.Token).ConfigureAwait(false);
            if (session is null) return (AccountSignInState.Unknown, null);

            var userId = await session.GetSignedInUserIdAsync(linked.Token).ConfigureAwait(false);
            if (userId is null)
            {
                MarkSignedOut();
                return (AccountSignInState.SignedOut, null);
            }

            bool wasSignedOut;
            lock (_gate)
            {
                wasSignedOut = _knownSignedOut;
                _knownSignedOut = false;
            }
            if (wasSignedOut)
                _log("pixiv: a signed-in session was found; restricted works will be retried with this account again.");
            return (AccountSignInState.SignedIn, userId);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (AccountSignInState.Unknown, null);
        }
        catch (Exception ex)
        {
            // Category only: nothing from the session may reach the log.
            _log($"pixiv sign-in status check failed: {ex.GetType().Name}");
            return (AccountSignInState.Unknown, null);
        }
    }

    /// <summary>Runs the interactive sign-in. Throws when the WebView2 runtime is missing, so the host tells the user.</summary>
    internal async Task<bool> SignInAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
        var session = await GetSessionAsync(linked.Token).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Signing in to pixiv needs the Microsoft Edge WebView2 runtime, which is not installed.");
        var signedIn = await session.SignInAsync(linked.Token).ConfigureAwait(false);
        lock (_gate) _knownSignedOut = !signedIn;
        _log(signedIn ? "pixiv: signed in; restricted works will be retried with this account." : "pixiv: no sign-in was detected before the window timed out.");
        return signedIn;
    }

    internal async Task SignOutAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
        var session = await GetSessionAsync(linked.Token).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("Signing out of pixiv needs the Microsoft Edge WebView2 runtime, which is not installed.");
        await session.SignOutAsync(linked.Token).ConfigureAwait(false);
        lock (_gate) _knownSignedOut = true;
        _log(session.IsShared
            ? "pixiv: signed out (the profile is shared, so other pixiv plugins are signed out too)."
            : "pixiv: signed out.");
    }

    /// <summary>Stops new sessions from being created and tears down the current one.</summary>
    internal Task BeginDispose(DisposalDeadline deadline)
    {
        IPixivWebSession? session;
        lock (_gate)
        {
            _disposalStarted = true;
            session = _session;
            _session = null;
        }
        return session?.BeginDispose(deadline) ?? Task.CompletedTask;
    }

    private void MarkSignedOut()
    {
        bool first;
        lock (_gate)
        {
            first = !_knownSignedOut;
            _knownSignedOut = true;
        }
        if (first)
            _log("pixiv: not signed in, so restricted works stay anonymous. Use \"Sign in to pixiv\" in the plugin settings to retry them with an account.");
    }

    private async Task<IPixivWebSession?> GetSessionAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_disposalStarted) throw new ObjectDisposedException(nameof(PixivSignedInFallback));
            if (_session is not null) return _session;
            // The WebView2 runtime does not get installed while the app runs; ask once per session.
            if (_unavailableLogged) return null;
        }

        await _creation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_disposalStarted) throw new ObjectDisposedException(nameof(PixivSignedInFallback));
                if (_session is not null) return _session;
                if (_unavailableLogged) return null;
            }

            var created = await _createSession(ct).ConfigureAwait(false);
            if (created is null)
            {
                bool log;
                lock (_gate)
                {
                    log = !_unavailableLogged;
                    _unavailableLogged = true;
                }
                if (log) _log("pixiv: the WebView2 runtime is not available; restricted works stay anonymous.");
                return null;
            }

            lock (_gate)
            {
                if (!_disposalStarted)
                {
                    _session = created;
                    return created;
                }
            }
            // Disposal started while the session was being built: tear it down right away.
            _ = created.BeginDispose(new DisposalDeadline(TimeSpan.FromSeconds(10)));
            throw new ObjectDisposedException(nameof(PixivSignedInFallback));
        }
        finally
        {
            _creation.Release();
        }
    }
}
