using Microsoft.Web.WebView2.Core;
using SceneGallery.PluginCore.WebView;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors;

/// <summary>
/// The user's signed-in pixiv browser profile (slot <c>account</c>, by default
/// the host's <c>pixiv-account</c> profile shared with the Fanbox plugin).
/// Asks pixiv's ajax URLs by navigating the hidden page to them, so the
/// request carries the profile's own cookies, and hands back the status and
/// the text exactly as pixiv sent it; <see cref="PixivApiClient"/> reads it.
/// Cookie values are only compared, never logged or returned; the one
/// exception is the account's numeric id at the start of <c>PHPSESSID</c>,
/// handed out (in memory only) so the sign-in status can look up the name.
/// </summary>
internal sealed class PixivWebViewClient : IPixivWebSession, IDisposable
{
    /// <summary>The browser-profile slot declared in the csproj.</summary>
    internal const string ProfileSlot = "account";

    internal const string WindowTitle = "pixiv - sign in";

    internal const string LoginUrl = "https://accounts.pixiv.net/login?return_to=https%3A%2F%2Fwww.pixiv.net%2F";

    private const string Origin = "https://www.pixiv.net";

    // pixiv's session cookie. A signed-in value starts with the account's
    // numeric id and an underscore; only that shape counts as signed in.
    private const string SessionCookie = "PHPSESSID";

    private static readonly TimeSpan NavigationTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan UserTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly WebViewPage _page;
    private readonly IBrowserProfileLease _lease;
    private readonly RateLimiter _rateLimiter;
    private readonly Action<string> _log;
    private int _leaseReleased;

    private PixivWebViewClient(IBrowserProfileLease lease, RateLimiter rateLimiter, Action<string> log)
    {
        _lease = lease;
        _rateLimiter = rateLimiter;
        _log = log;
        _page = new WebViewPage(lease.UserDataFolder, "pixiv", WindowTitle, log);
    }

    public bool IsShared => _lease.IsShared;

    /// <summary>
    /// Borrows the profile and builds the client, or returns null when the
    /// WebView2 runtime is not installed. The lease is returned if building fails.
    /// </summary>
    internal static async Task<IPixivWebSession?> CreateAsync(
        IBrowserProfiles browser, RateLimiter rateLimiter, Action<string> log, CancellationToken ct)
    {
        if (!WebViewPage.IsAvailable())
            return null;

        var lease = await browser.AcquireAsync(ProfileSlot, ct).ConfigureAwait(false);
        try
        {
            return new PixivWebViewClient(lease, rateLimiter, log);
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<PixivWebResponse> GetAsync(string url, CancellationToken ct)
    {
        using (await _rateLimiter.AcquireAsync(ct).ConfigureAwait(false))
            return await RunAsync(webView => FetchViaNavigationAsync(webView, url, ct)).ConfigureAwait(false);
    }

    public Task<bool> IsSignedInAsync(CancellationToken ct)
        => RunAsync(HasSessionAsync).WaitAsync(ct);

    public Task<string?> GetSignedInUserIdAsync(CancellationToken ct)
        => RunAsync(ReadSignedInUserIdAsync).WaitAsync(ct);

    public async Task<bool> SignInAsync(CancellationToken ct)
    {
        await _page.EnsureInitializedAsync().ConfigureAwait(false);
        _page.BeginOperation();
        try
        {
            if (await _page.RunOnWebViewThread(HasSessionAsync).ConfigureAwait(false))
            {
                _log("pixiv: already signed in.");
                return true;
            }
            await _page.ShowChallengeWindowAsync(LoginUrl).ConfigureAwait(false);
            try
            {
                var signedIn = await PollAsync(_ => _page.RunOnWebViewThread(HasSessionAsync), ct).ConfigureAwait(false);
                _log(signedIn ? "pixiv sign-in detected." : "pixiv sign-in window timed out.");
                return signedIn;
            }
            finally
            {
                await _page.HideChallengeWindowAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _page.EndOperation();
        }
    }

    public Task SignOutAsync(CancellationToken ct)
        => RunAsync(async webView =>
        {
            if (_lease.IsShared)
            {
                // Another plugin uses this profile too; drop the sign-in (cookies)
                // and leave the rest of its browsing data alone.
                webView.CookieManager.DeleteAllCookies();
            }
            else
            {
                await webView.Profile.ClearBrowsingDataAsync();
            }
            return true;
        }).WaitAsync(ct);

    public void Dispose()
    {
        var deadline = new DisposalDeadline(WebViewPage.DisposeDrainTimeout);
        deadline.Wait(BeginDispose(deadline));
    }

    /// <summary>Returns actual teardown completion (page closed, then profile lease released), even when the caller has exhausted its wait budget.</summary>
    public Task BeginDispose(DisposalDeadline deadline)
        => ReleaseLeaseAfterAsync(_page.BeginDispose(deadline));

    private async Task ReleaseLeaseAfterAsync(Task pageClosed)
    {
        try
        {
            await pageClosed.ConfigureAwait(false);
        }
        finally
        {
            // The host may move or delete the profile only while nobody holds it; the browser process
            // must be gone first, so the lease outlives the page.
            if (Interlocked.Exchange(ref _leaseReleased, 1) == 0)
                await _lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<T> RunAsync<T>(Func<CoreWebView2, Task<T>> action)
    {
        await _page.EnsureInitializedAsync().ConfigureAwait(false);
        _page.BeginOperation();
        try
        {
            return await _page.RunOnWebViewThread(action).ConfigureAwait(false);
        }
        finally
        {
            _page.EndOperation();
        }
    }

    /// <summary>Asks <paramref name="check"/> every couple of seconds until it says yes or the user's time is up.</summary>
    private static async Task<bool> PollAsync(Func<CancellationToken, Task<bool>> check, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(UserTimeout);
        try
        {
            while (true)
            {
                await Task.Delay(PollInterval, timeout.Token).ConfigureAwait(false);
                if (await check(timeout.Token).ConfigureAwait(false))
                    return true;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<bool> HasSessionAsync(CoreWebView2 webView)
        => await ReadSignedInUserIdAsync(webView) is not null;

    /// <summary>
    /// The account's numeric id — the digits before '_' in a signed-in
    /// <c>PHPSESSID</c> — or null when there is no signed-in session. This is
    /// the only part of any cookie that leaves this class; the rest of the value
    /// is never copied, returned or logged.
    /// </summary>
    private static async Task<string?> ReadSignedInUserIdAsync(CoreWebView2 webView)
    {
        var cookies = await webView.CookieManager.GetCookiesAsync(Origin + "/");
        foreach (var cookie in cookies)
        {
            if (cookie.Name.Equals(SessionCookie, StringComparison.Ordinal)
                && SignedInUserIdLength(cookie.Value) is var length and > 0)
                return cookie.Value[..length];
        }
        return null;
    }

    /// <summary>Length of the leading account id when <paramref name="value"/> has the signed-in shape <c>&lt;digits&gt;_&lt;rest&gt;</c>; otherwise 0.</summary>
    private static int SignedInUserIdLength(string value)
    {
        var separator = value.IndexOf('_');
        return separator > 0 && separator < value.Length - 1 && value.AsSpan(0, separator).IndexOfAnyExceptInRange('0', '9') < 0
            ? separator
            : 0;
    }

    /// <summary>
    /// Navigates the hidden page to <paramref name="url"/> and reads the
    /// document text back. A navigation pixiv answered (any HTTP status) is a
    /// response; one that never reached pixiv throws, like a transport error.
    /// </summary>
    private async Task<PixivWebResponse> FetchViaNavigationAsync(CoreWebView2 webView, string url, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>();
        using var cancelReg = ct.Register(() => tcs.TrySetCanceled(ct));

        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            => tcs.TrySetResult(args);

        webView.NavigationCompleted += OnNavigationCompleted;
        try
        {
            var headers = string.Join("\r\n", [
                "Accept: application/json, text/plain, */*",
                $"Referer: {Origin}/",
            ]);
            var request = _page.CreateWebResourceGetRequest(url, headers);
            webView.NavigateWithWebResourceRequest(request);
            CoreWebView2NavigationCompletedEventArgs args;
            try
            {
                args = await tcs.Task.WaitAsync(NavigationTimeout, ct);
            }
            catch (TimeoutException)
            {
                throw new HttpRequestException($"pixiv signed-in request timed out after {NavigationTimeout.TotalSeconds:0} seconds.");
            }

            var status = args.HttpStatusCode;
            if (status == 0)
                throw new HttpRequestException($"pixiv signed-in request failed: {args.WebErrorStatus}");

            return new PixivWebResponse(status, await ReadDocumentTextAsync(webView));
        }
        finally
        {
            webView.NavigationCompleted -= OnNavigationCompleted;
        }
    }

    private static async Task<string> ReadDocumentTextAsync(CoreWebView2 webView)
    {
        const string script = "(() => String(document && document.body ? document.body.innerText : \"\"))();";
        return WebViewPage.UnwrapScriptResult(await webView.ExecuteScriptAsync(script));
    }
}
