using System.Net;
using System.Text;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors.Tests;

/// <summary>
/// M3: when pixiv's anonymous answer says not-found / error=true / 401 / 403, the same URL is retried once
/// through the signed-in browser session. Offline only: the HTTP handler and the browser session are fakes.
/// </summary>
public sealed class PixivSignedInFallbackTests : IAsyncDisposable
{
    private static readonly ArtworkFetchOptions Refresh = new(BypassCache: true);

    private readonly FakePluginContext _context = new();
    private readonly List<string> _anonymousUrls = [];
    private readonly Queue<Func<HttpResponseMessage>> _anonymous = new();
    private readonly FakeWebSession _session = new();
    private PixivAuthorPlugin? _plugin;
    private int _sessionsCreated;

    public async ValueTask DisposeAsync()
    {
        if (_plugin is not null) await _plugin.DisposeAsync();
        _context.Dispose();
    }

    private async Task<PixivAuthorPlugin> Plugin(bool webViewAvailable = true)
    {
        var client = new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new Handler(this), [TimeSpan.Zero, TimeSpan.Zero]);
        _plugin = new PixivAuthorPlugin();
        await _plugin.InitializeForTests(_context, client, createSignedInSession: _ =>
        {
            Interlocked.Increment(ref _sessionsCreated);
            return Task.FromResult<IPixivWebSession?>(webViewAvailable ? _session : null);
        });
        return _plugin;
    }

    private static ArtworkId Artwork(string id) => new(PixivFolderNameParser.ProviderId, id);

    private const string ArtworkJson = """
        {"error":false,"body":{"userId":"42","userName":"Artist","title":"Hidden work",
         "xRestrict":1,"tags":{"tags":[{"tag":"R-18","translation":{"en":"R-18"}}]}}}
        """;

    private const string ErrorJson = """{"error":true,"message":"","body":[]}""";

    private void Anonymous(HttpStatusCode status, string body = "")
        => _anonymous.Enqueue(() => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });

    private int Logged(string fragment) => _context.Log.Messages.Count(m => m.Contains(fragment, StringComparison.Ordinal));

    [Fact]
    public async Task AnAnonymousSuccessNeverStartsTheBrowser()
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.OK, ArtworkJson);

        var result = await plugin.FetchAsync(Artwork("1"), Refresh, default);

        Assert.Equal(ArtworkFetchStatus.Found, result.Status);
        Assert.Equal(0, _sessionsCreated);
        Assert.Empty(_session.Urls);
        Assert.Equal(0, _session.SignedInChecks);
    }

    [Fact]
    public async Task AnErrorFlagIsRetriedSignedInAndTheSignedInAnswerIsParsedTheSameWay()
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.OK, ErrorJson);
        _session.Respond(200, ArtworkJson);

        var result = await plugin.FetchAsync(Artwork("2"), Refresh, default);

        Assert.Equal(ArtworkFetchStatus.Found, result.Status);
        Assert.Equal("Hidden work", result.Info!.Title);
        Assert.Equal("Artist", result.Info.AuthorName);
        Assert.Equal(ContentRating.R18, result.Info.Rating);
        Assert.Equal("R-18", Assert.Single(result.Info.Tags).Name);
        // The very same URL, asked once more.
        Assert.Equal(Assert.Single(_anonymousUrls), Assert.Single(_session.Urls));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task NotFoundAndRefusalsAreRetriedSignedIn(HttpStatusCode anonymous)
    {
        var plugin = await Plugin();
        Anonymous(anonymous);
        _session.Respond(200, ArtworkJson);

        var result = await plugin.FetchAsync(Artwork("3"), Refresh, default);

        Assert.Equal(ArtworkFetchStatus.Found, result.Status);
        Assert.Single(_session.Urls);
    }

    [Theory]
    [InlineData(404, "")]
    [InlineData(200, ErrorJson)]
    public async Task WhenTheSignedInRetryAlsoFindsNothingTheArtworkIsGone(int status, string body)
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.NotFound);
        _session.Respond(status, body);

        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("4"), Refresh, default)).Status);
        Assert.Single(_session.Urls);
    }

    [Fact]
    public async Task AnUnreadableSignedInAnswerKeepsTheAnonymousGone()
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.NotFound);
        _session.Respond(403, "<html>nope</html>");

        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("5"), Refresh, default)).Status);
    }

    [Fact]
    public async Task ARefusalTheSignedInRetryCannotGetPastIsStillAFailure()
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.Forbidden);
        _session.Respond(403, "");

        Assert.Equal(ArtworkFetchStatus.Failed, (await plugin.FetchAsync(Artwork("6"), Refresh, default)).Status);
    }

    [Fact]
    public async Task ServerErrorsAreNotRetriedSignedIn()
    {
        var plugin = await Plugin();
        for (var i = 0; i < 3; i++) Anonymous(HttpStatusCode.InternalServerError);

        Assert.Equal(ArtworkFetchStatus.Failed, (await plugin.FetchAsync(Artwork("7"), Refresh, default)).Status);
        Assert.Equal(0, _sessionsCreated);
    }

    [Fact]
    public async Task WithoutWebView2TheAnonymousAnswerStandsAndItIsLoggedOnce()
    {
        var plugin = await Plugin(webViewAvailable: false);
        Anonymous(HttpStatusCode.NotFound);
        Anonymous(HttpStatusCode.OK, ErrorJson);

        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("8"), Refresh, default)).Status);
        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("9"), Refresh, default)).Status);

        Assert.Equal(1, _sessionsCreated);
        Assert.Equal(1, Logged("WebView2 runtime is not available"));
    }

    [Fact]
    public async Task ASignedOutProfileStopsFurtherRetriesUntilSignInRuns()
    {
        var plugin = await Plugin();
        _session.SignedIn = false;
        Anonymous(HttpStatusCode.NotFound);
        Anonymous(HttpStatusCode.NotFound);

        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("10"), Refresh, default)).Status);
        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("11"), Refresh, default)).Status);
        // Checked once; never navigated; the second not-found stayed anonymous.
        Assert.Equal(1, _session.SignedInChecks);
        Assert.Empty(_session.Urls);
        Assert.Equal(1, Logged("not signed in"));

        await _context.Actions.Single(a => a.Key == PixivAuthorPlugin.SignInActionKey).RunAsync(default);
        Assert.Equal(1, _session.SignIns);

        Anonymous(HttpStatusCode.NotFound);
        _session.Respond(200, ArtworkJson);
        Assert.Equal(ArtworkFetchStatus.Found, (await plugin.FetchAsync(Artwork("12"), Refresh, default)).Status);
        Assert.Single(_session.Urls);
    }

    [Fact]
    public async Task SignOutStopsRetriesAgain()
    {
        var plugin = await Plugin();
        await _context.Actions.Single(a => a.Key == PixivAuthorPlugin.SignOutActionKey).RunAsync(default);
        Assert.Equal(1, _session.SignOuts);

        Anonymous(HttpStatusCode.NotFound);
        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("13"), Refresh, default)).Status);
        Assert.Empty(_session.Urls);
        Assert.Equal(0, _session.SignedInChecks);
    }

    [Fact]
    public async Task HostStoppingCancelsARetryInProgress()
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.NotFound);
        _session.Hang();

        var fetch = plugin.FetchAsync(Artwork("14"), Refresh, default);
        await _session.GetEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _context.Stop();

        var result = await fetch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ArtworkFetchStatus.Failed, result.Status);
        Assert.True(_session.HangCancelled);
    }

    [Fact]
    public async Task DisposalTearsDownTheBrowserSession()
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.NotFound);
        _session.Respond(404, "");
        await plugin.FetchAsync(Artwork("15"), Refresh, default);

        await plugin.DisposeAsync();
        _plugin = null;

        Assert.Equal(1, _session.Disposals);
    }

    [Fact]
    public async Task AHiddenAuthorIsReadFromTheSignedInRetry()
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.NotFound);
        _session.Respond(200, """{"error":false,"body":{"name":"Hidden author"}}""");

        var author = await plugin.GetAuthorAsync(new AuthorKey(PixivFolderNameParser.ProviderId, "77"), forceRefresh: true, default);

        Assert.Equal("Hidden author", author?.Name);
        Assert.Contains("/ajax/user/77?", Assert.Single(_session.Urls), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHiddenPostListIsReadFromTheSignedInRetry()
    {
        var plugin = await Plugin();
        Anonymous(HttpStatusCode.OK, ErrorJson);
        _session.Respond(200, """{"error":false,"body":{"illusts":{"100":null,"99":null},"manga":[]}}""");

        var posts = await plugin.ListPostsAsync(new AuthorKey(PixivFolderNameParser.ProviderId, "77"), default);

        Assert.Equal(["100", "99"], posts!.Select(p => p.Id));
    }

    [Fact]
    public async Task SignInAndSignOutActionsAreRegisteredAndSayTheSignInIsSharedWithFanbox()
    {
        await Plugin();

        Assert.Equal(["signIn", "signOut"], _context.Actions.Select(a => a.Key));
        foreach (var action in _context.Actions)
        {
            Assert.Contains("Fanbox", action.Description, StringComparison.Ordinal);
            Assert.Contains("pixiv-account", action.Description, StringComparison.Ordinal);
            Assert.Contains("Separate sign-in", action.Description, StringComparison.Ordinal);
        }
        // Registering the actions alone starts nothing.
        Assert.Equal(0, _sessionsCreated);
    }

    // ── IAccountStatus (SDK 2.1) ─────────────────────────────────────

    /// <summary>The fake session's account id; distinctive so the log check below cannot match by accident.</summary>
    private const string AccountId = "31415926535";

    private const string AccountJson = """{"error":false,"body":{"name":"My pixiv name"}}""";

    private void AssertAccountIdNeverLogged()
    {
        lock (_context.Log.Messages)
            Assert.DoesNotContain(_context.Log.Messages, m => m.Contains(AccountId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AccountStatusIsRegisteredForTheAccountSlotWithoutStartingTheBrowser()
    {
        var plugin = await Plugin();

        var status = _context.Capability<IAccountStatus>();
        Assert.Same(plugin, status);
        Assert.Equal("account", status.Slot);
        Assert.Equal(0, _sessionsCreated);
    }

    [Fact]
    public async Task ASignedInProfileReportsSignedInWithTheAccountName()
    {
        var plugin = await Plugin();
        _session.UserId = AccountId;
        Anonymous(HttpStatusCode.OK, AccountJson);

        var status = await plugin.GetStatusAsync(default);

        Assert.Equal(new AccountStatus(AccountSignInState.SignedIn, "My pixiv name"), status);
        // The name comes from the anonymous user endpoint GetAuthor uses; nothing is navigated, no window is shown.
        Assert.Contains($"/ajax/user/{AccountId}?", Assert.Single(_anonymousUrls), StringComparison.Ordinal);
        Assert.Empty(_session.Urls);
        Assert.Equal(0, _session.SignIns);

        // Asked again (the host does after every action): the name is remembered, pixiv is not asked twice.
        Assert.Equal(new AccountStatus(AccountSignInState.SignedIn, "My pixiv name"), await plugin.GetStatusAsync(default));
        Assert.Single(_anonymousUrls);
        Assert.Equal(2, _session.UserIdChecks);
        AssertAccountIdNeverLogged();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, ErrorJson)]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>")]
    [InlineData(HttpStatusCode.OK, """{"error":false,"body":{"name":"  "}}""")]
    public async Task WhenTheNameCannotBeFoundTheProfileIsStillSignedIn(HttpStatusCode status, string body)
    {
        var plugin = await Plugin();
        _session.UserId = AccountId;
        Anonymous(status, body);

        Assert.Equal(new AccountStatus(AccountSignInState.SignedIn, null), await plugin.GetStatusAsync(default));
        // One plain request: no transient retry, no signed-in retry.
        Assert.Single(_anonymousUrls);
        Assert.Empty(_session.Urls);
        AssertAccountIdNeverLogged();
    }

    [Fact]
    public async Task ANameLookupTransportFailureIsStillSignedInAndLoggedByTypeOnly()
    {
        var plugin = await Plugin();
        _session.UserId = AccountId;
        // Nothing queued: the fake handler throws, as a transport failure would.

        Assert.Equal(new AccountStatus(AccountSignInState.SignedIn, null), await plugin.GetStatusAsync(default));
        Assert.Equal(1, Logged("InvalidOperationException"));
        AssertAccountIdNeverLogged();
    }

    [Fact]
    public async Task ASignedOutProfileReportsSignedOutAndStopsTheFallback()
    {
        var plugin = await Plugin();
        _session.SignedIn = false;

        Assert.Equal(new AccountStatus(AccountSignInState.SignedOut, null), await plugin.GetStatusAsync(default));
        Assert.Empty(_anonymousUrls);

        // The fallback now knows the profile is signed out: a not-found stays anonymous without asking again.
        Anonymous(HttpStatusCode.NotFound);
        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("20"), Refresh, default)).Status);
        Assert.Equal(0, _session.SignedInChecks);
        Assert.Empty(_session.Urls);
    }

    [Fact]
    public async Task WithoutWebView2TheStatusIsUnknown()
    {
        var plugin = await Plugin(webViewAvailable: false);

        Assert.Equal(new AccountStatus(AccountSignInState.Unknown, null), await plugin.GetStatusAsync(default));
        Assert.Empty(_anonymousUrls);
    }

    [Fact]
    public async Task WithoutASignedInSessionFactoryTheStatusIsUnknown()
    {
        var client = new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new Handler(this), [TimeSpan.Zero, TimeSpan.Zero]);
        _plugin = new PixivAuthorPlugin();
        await _plugin.InitializeForTests(_context, client);

        Assert.Equal(AccountSignInState.Unknown, (await _plugin.GetStatusAsync(default)).State);
    }

    [Fact]
    public async Task AFailingSessionCheckIsUnknownAndLoggedByTypeOnly()
    {
        var plugin = await Plugin();
        _session.CheckFailure = new InvalidOperationException($"PHPSESSID={AccountId}_secretpart");

        Assert.Equal(new AccountStatus(AccountSignInState.Unknown, null), await plugin.GetStatusAsync(default));
        Assert.Equal(1, Logged("InvalidOperationException"));
        Assert.Equal(0, Logged("secretpart"));
        AssertAccountIdNeverLogged();
    }

    [Fact]
    public async Task AFailingSessionCreationIsUnknown()
    {
        var client = new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new Handler(this), [TimeSpan.Zero, TimeSpan.Zero]);
        _plugin = new PixivAuthorPlugin();
        await _plugin.InitializeForTests(_context, client,
            createSignedInSession: _ => Task.FromException<IPixivWebSession?>(new InvalidOperationException("profile is locked")));

        Assert.Equal(AccountSignInState.Unknown, (await _plugin.GetStatusAsync(default)).State);
        Assert.Equal(0, Logged("profile is locked"));
    }

    [Fact]
    public async Task ASignedInStatusReEnablesAFallbackThatHadFoundTheProfileSignedOut()
    {
        var plugin = await Plugin();
        _session.SignedIn = false;
        Anonymous(HttpStatusCode.NotFound);
        Assert.Equal(ArtworkFetchStatus.Gone, (await plugin.FetchAsync(Artwork("21"), Refresh, default)).Status);
        Assert.Empty(_session.Urls);

        // Signed in elsewhere on the shared profile (e.g. through Fanbox); this plugin's Sign in never ran.
        _session.SignedIn = true;
        _session.UserId = AccountId;
        Anonymous(HttpStatusCode.OK, AccountJson);
        Assert.Equal(AccountSignInState.SignedIn, (await plugin.GetStatusAsync(default)).State);
        Assert.Equal(0, _session.SignIns);

        Anonymous(HttpStatusCode.NotFound);
        _session.Respond(200, ArtworkJson);
        Assert.Equal(ArtworkFetchStatus.Found, (await plugin.FetchAsync(Artwork("22"), Refresh, default)).Status);
        Assert.Single(_session.Urls);
        AssertAccountIdNeverLogged();
    }

    [Fact]
    public async Task HostStoppingMakesTheStatusUnknownButTheCallersOwnCancellationIsRethrown()
    {
        var plugin = await Plugin();

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => plugin.GetStatusAsync(cancelled.Token));

        _context.Stop();
        Assert.Equal(AccountSignInState.Unknown, (await plugin.GetStatusAsync(default)).State);
    }

    [Fact]
    public async Task AfterDisposalTheStatusIsUnknown()
    {
        var plugin = await Plugin();
        await plugin.DisposeAsync();
        _plugin = null;

        Assert.Equal(AccountSignInState.Unknown, (await plugin.GetStatusAsync(default)).State);
    }

    private sealed class Handler(PixivSignedInFallbackTests owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (owner._anonymousUrls) owner._anonymousUrls.Add(request.RequestUri!.ToString());
            if (owner._anonymous.Count == 0)
                throw new InvalidOperationException("The test issued more anonymous requests than expected.");
            return Task.FromResult(owner._anonymous.Dequeue()());
        }
    }

    private sealed class FakeWebSession : IPixivWebSession
    {
        private readonly Queue<Func<CancellationToken, Task<PixivWebResponse>>> _responses = new();
        private int _signedInChecks;

        public bool SignedIn { get; set; } = true;
        public bool IsShared { get; set; } = true;
        public List<string> Urls { get; } = [];
        public int SignedInChecks => Volatile.Read(ref _signedInChecks);
        public int SignIns { get; private set; }
        public int SignOuts { get; private set; }
        public int Disposals { get; private set; }
        public bool HangCancelled { get; private set; }
        public TaskCompletionSource GetEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Respond(int status, string body)
            => _responses.Enqueue(_ => Task.FromResult(new PixivWebResponse(status, body)));

        public void Hang()
            => _responses.Enqueue(async ct =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { HangCancelled = true; throw; }
                throw new InvalidOperationException("unreachable");
            });

        public Task<PixivWebResponse> GetAsync(string url, CancellationToken ct)
        {
            lock (Urls) Urls.Add(url);
            GetEntered.TrySetResult();
            if (_responses.Count == 0)
                throw new InvalidOperationException("The test issued more signed-in requests than expected.");
            return _responses.Dequeue()(ct);
        }

        public Task<bool> IsSignedInAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _signedInChecks);
            return Task.FromResult(SignedIn);
        }

        /// <summary>The digits a signed-in PHPSESSID would start with.</summary>
        public string UserId { get; set; } = "12345";

        /// <summary>When set, the sign-in status check throws it.</summary>
        public Exception? CheckFailure { get; set; }

        public int UserIdChecks => Volatile.Read(ref _userIdChecks);

        private int _userIdChecks;

        public Task<string?> GetSignedInUserIdAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _userIdChecks);
            ct.ThrowIfCancellationRequested();
            if (CheckFailure is { } failure) return Task.FromException<string?>(failure);
            return Task.FromResult<string?>(SignedIn ? UserId : null);
        }

        public Task<bool> SignInAsync(CancellationToken ct)
        {
            SignIns++;
            SignedIn = true;
            return Task.FromResult(true);
        }

        public Task SignOutAsync(CancellationToken ct)
        {
            SignOuts++;
            SignedIn = false;
            return Task.CompletedTask;
        }

        public Task BeginDispose(DisposalDeadline deadline)
        {
            Disposals++;
            return Task.CompletedTask;
        }
    }
}
