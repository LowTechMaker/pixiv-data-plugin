using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors;

/// <summary>
/// Anonymous client for pixiv's web JSON endpoints. Presents itself as a
/// regular browser (UA + Referer) because both www.pixiv.net/ajax and the
/// i.pximg.net image host reject clients without them. All requests pass
/// through a shared <see cref="RateLimiter"/>.
/// When an anonymous answer says a user, artwork or post list is not there
/// (404, <c>error: true</c>) or refuses it (401/403), the same URL is asked
/// once more through <see cref="SignedInFallback"/> — the user's signed-in
/// pixiv browser profile — because pixiv hides R-18 and login-only works from
/// anonymous visitors. Both answers go through the same interpreter below.
/// </summary>
internal sealed class PixivApiClient : IDisposable
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/137.0.0.0 Safari/537.36";
    private const string Referer = "https://www.pixiv.net/";

    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];

    private readonly HttpClient _http;
    private readonly RateLimiter _rateLimiter;
    private readonly Action<string> _log;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;

    internal enum UserFetchStatus
    {
        Success,
        NotFound,
        SchemaError,
    }

    internal readonly record struct UserFetchResult(
        UserFetchStatus Status,
        string? Name = null,
        string? AvatarUrl = null);

    public PixivApiClient(RateLimiter rateLimiter, Action<string> log)
        : this(rateLimiter, log, new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        })
    {
    }

    internal PixivApiClient(
        RateLimiter rateLimiter,
        Action<string> log,
        HttpMessageHandler handler,
        IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        _rateLimiter = rateLimiter;
        _log = log;
        _retryDelays = retryDelays ?? RetryDelays;
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", Referer);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
    }

    /// <summary>
    /// Asked once per URL when the anonymous answer was not-found or refused.
    /// Null (the default) keeps every answer anonymous. Set once by the runtime
    /// before any request is made.
    /// </summary>
    internal IPixivSignedInFetcher? SignedInFallback { get; set; }

    /// <summary>
    /// Fetches public profile info and classifies the response as success,
    /// confirmed not-found, or schema error. Transport-level failures throw.
    /// </summary>
    public Task<UserFetchResult> FetchUserAsync(
        string userId, CancellationToken ct)
        => FetchJsonAsync(
            UserUrl(userId),
            (status, body, signedIn) => InterpretUser(userId, status, body, signedIn),
            user => user.Status != UserFetchStatus.Success,
            ct);

    private static string UserUrl(string userId) => $"https://www.pixiv.net/ajax/user/{userId}?full=1&lang=en";

    /// <summary>
    /// The display name of the signed-in account, for the sign-in status only:
    /// one anonymous request to the same user endpoint <see cref="FetchUserAsync"/>
    /// uses, through the shared rate limiter, with no transient retry and no
    /// signed-in retry. Null when pixiv does not give a name. The id comes from
    /// the session cookie, so neither it nor the URL nor the answer is ever
    /// logged here; transport failures throw (callers log the type only).
    /// </summary>
    internal async Task<string?> FetchAccountNameAsync(string userId, CancellationToken ct)
    {
        HttpStatusCode status;
        string raw;
        using (await _rateLimiter.AcquireAsync(ct).ConfigureAwait(false))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UserUrl(userId));
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            status = response.StatusCode;
            raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        if ((int)status is < 200 or > 299) return null;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.True)
                || !root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object
                || !body.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                return null;
            var text = name.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private UserFetchResult InterpretUser(string userId, HttpStatusCode status, string rawResponse, bool signedIn)
    {
        if (status == HttpStatusCode.NotFound)
            return new UserFetchResult(UserFetchStatus.NotFound);
        ThrowIfNotSuccess(status);

        // The response shape is unofficial and drifts; probe with JsonDocument
        // instead of binding a model so unrelated changes don't break parsing.
        using var doc = JsonDocument.Parse(rawResponse);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var error) && error.GetBoolean())
        {
            if (IsExplicitNotFound(root))
                return new UserFetchResult(UserFetchStatus.NotFound);

            LogSchemaError(userId, "API returned error=true without a confirmed not-found message", rawResponse, signedIn);
            return new UserFetchResult(UserFetchStatus.SchemaError);
        }
        if (!root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object)
        {
            LogSchemaError(userId, "response is missing an object body", rawResponse, signedIn);
            return new UserFetchResult(UserFetchStatus.SchemaError);
        }

        var name = body.TryGetProperty("name", out var n) ? n.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            LogSchemaError(userId, "response body is missing name", rawResponse, signedIn);
            return new UserFetchResult(UserFetchStatus.SchemaError);
        }

        string? avatarUrl = null;
        if (body.TryGetProperty("imageBig", out var img) && img.ValueKind == JsonValueKind.String)
            avatarUrl = img.GetString();
        else if (body.TryGetProperty("image", out var imgSmall) && imgSmall.ValueKind == JsonValueKind.String)
            avatarUrl = imgSmall.GetString();

        return new UserFetchResult(UserFetchStatus.Success, name, avatarUrl);
    }

    private static bool IsExplicitNotFound(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var messageElement)
            || messageElement.ValueKind != JsonValueKind.String)
            return false;

        var message = messageElement.GetString() ?? "";
        return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
               || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
               || message.Contains("存在しません", StringComparison.Ordinal)
               || message.Contains("不存在", StringComparison.Ordinal);
    }

    private void LogSchemaError(string userId, string reason, string rawResponse, bool signedIn)
    {
        // A signed-in answer is read inside the user's own session; keep its
        // text out of the log so nothing account-specific can end up there.
        if (signedIn)
        {
            _log($"warning: pixiv user {userId} schema error in the signed-in answer ({reason})");
            return;
        }
        const int maxSummaryLength = 500;
        var summary = rawResponse.Length <= maxSummaryLength
            ? rawResponse
            : rawResponse[..maxSummaryLength];
        _log($"warning: pixiv user {userId} schema error ({reason}); response: {summary}");
    }

    internal readonly record struct PixivArtworkData(
        string UserId,
        string UserName,
        string? Title,
        string? Description,
        int XRestrict,
        IReadOnlyList<(string Tag, string? Translation)> Tags);

    /// <summary>
    /// Fetches artwork info. Returns parsed data, or null only when pixiv says
    /// the artwork is not there (404, or <c>error: true</c>: deleted or
    /// private) — to the anonymous request and, when one is available, to the
    /// signed-in retry as well. Anything else that goes wrong — transport, an
    /// error status, a body that cannot be read — throws, so a caller can tell
    /// "gone for good" from "try again later".
    /// </summary>
    /// <param name="pixivLanguage">
    /// A pixiv language code (see <see cref="PixivTagLanguage"/>). It decides
    /// the language of every tag translation in the answer — which pixiv still
    /// files under the key "en" whatever the language asked for, so the parse
    /// below does not change with it.
    /// </param>
    public Task<PixivArtworkData?> FetchArtworkAsync(
        string artworkId, string pixivLanguage, CancellationToken ct)
        => FetchJsonAsync(
            $"https://www.pixiv.net/ajax/illust/{artworkId}?lang={Uri.EscapeDataString(pixivLanguage)}",
            (status, body, signedIn) => InterpretArtwork(artworkId, status, body, signedIn),
            artwork => artwork is null,
            ct);

    private PixivArtworkData? InterpretArtwork(string artworkId, HttpStatusCode status, string rawResponse, bool signedIn)
    {
        if (status == HttpStatusCode.NotFound)
            return null;
        ThrowIfNotSuccess(status);

        using var doc = JsonDocument.Parse(rawResponse);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var error) && error.GetBoolean())
        {
            _log(signedIn
                ? $"pixiv artwork {artworkId}: signed-in retry also returned error=true"
                : $"pixiv artwork {artworkId}: API returned error=true");
            return null;
        }
        if (!root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"pixiv artwork {artworkId}: response has no body object");

        var userId = body.TryGetProperty("userId", out var uid) ? uid.GetString() : null;
        var userName = body.TryGetProperty("userName", out var un) ? un.GetString() : null;
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(userName))
            throw new InvalidDataException($"pixiv artwork {artworkId}: response has no author");

        string? title = body.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() : null;

        string? description = body.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String
            ? desc.GetString() : null;

        int xRestrict = 0;
        if (body.TryGetProperty("xRestrict", out var xr))
            xRestrict = xr.GetInt32();

        var tags = new List<(string Tag, string? Translation)>();
        if (body.TryGetProperty("tags", out var tagsObj)
            && tagsObj.TryGetProperty("tags", out var tagsArr)
            && tagsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var tagEl in tagsArr.EnumerateArray())
            {
                var tagName = tagEl.TryGetProperty("tag", out var tn) ? tn.GetString() : null;
                if (string.IsNullOrEmpty(tagName)) continue;

                string? translation = null;
                if (tagEl.TryGetProperty("translation", out var tr)
                    && tr.ValueKind == JsonValueKind.Object
                    && tr.TryGetProperty("en", out var en)
                    && en.ValueKind == JsonValueKind.String)
                {
                    translation = en.GetString();
                }
                tags.Add((tagName, translation));
            }
        }

        return new PixivArtworkData(userId!, userName!, title, description, xRestrict, tags);
    }

    /// <summary>
    /// The ids of every illustration and manga an author has published, newest
    /// first. Null only when pixiv says the author is not there (404, or
    /// <c>error: true</c>); anything else that goes wrong throws, as elsewhere in
    /// this client. Novels are left out: the cards this app handles are images.
    /// </summary>
    public Task<IReadOnlyList<string>?> FetchAuthorArtworkIdsAsync(string userId, CancellationToken ct)
        => FetchJsonAsync(
            $"https://www.pixiv.net/ajax/user/{userId}/profile/all?lang=en",
            (status, body, signedIn) => InterpretAuthorArtworkIds(userId, status, body, signedIn),
            ids => ids is null,
            ct);

    private IReadOnlyList<string>? InterpretAuthorArtworkIds(string userId, HttpStatusCode status, string rawResponse, bool signedIn)
    {
        if (status == HttpStatusCode.NotFound)
            return null;
        ThrowIfNotSuccess(status);

        using var doc = JsonDocument.Parse(rawResponse);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.True)
        {
            _log(signedIn
                ? $"pixiv user {userId}: signed-in post list also returned error=true"
                : $"pixiv user {userId}: post list returned error=true");
            return null;
        }
        if (!root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"pixiv user {userId}: post list has no body object");

        // "illusts" and "manga" are objects keyed by id; an author with none gets [] instead.
        var ids = new List<string>();
        foreach (var group in new[] { "illusts", "manga" })
        {
            if (!body.TryGetProperty(group, out var works) || works.ValueKind != JsonValueKind.Object) continue;
            foreach (var work in works.EnumerateObject())
                if (work.Name.Length > 0 && work.Name.All(char.IsDigit)) ids.Add(work.Name);
        }

        // Ids only ever grow, so the largest is the newest.
        return ids.Distinct(StringComparer.Ordinal)
            .OrderByDescending(id => id.Length).ThenByDescending(id => id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Stages an avatar beside its final destination (extension is appended
    /// from the URL). The coordinator owns generation-guarded publication.
    /// Returns a disposable staging file, or null when
    /// the download fails in a non-retryable way (e.g. image gone).
    /// </summary>
    public async Task<PixivAvatarDownload?> StageAvatarAsync(
        string avatarUrl, string destinationPathWithoutExtension, CancellationToken ct)
    {
        var extension = Path.GetExtension(new Uri(avatarUrl).AbsolutePath);
        if (string.IsNullOrEmpty(extension) || extension.Length > 5) extension = ".jpg";
        var finalPath = destinationPathWithoutExtension + extension;

        using var response = await SendWithRetryAsync(avatarUrl, "image/*", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _log($"avatar download failed ({(int)response.StatusCode}): {avatarUrl}");
            return null;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        var tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = File.Create(tempPath))
                await response.Content.CopyToAsync(file, ct).ConfigureAwait(false);
            return new PixivAvatarDownload(tempPath, finalPath);
        }
        catch
        {
            if (File.Exists(tempPath))
                try { File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>
    /// Fetches the tag search payload, which carries both the encyclopedia
    /// entry and the translations. Returns null when pixiv says it has no such
    /// tag; transport-level failures throw, as elsewhere in this client.
    /// Tags are public, so there is no signed-in retry here.
    /// </summary>
    public async Task<string?> FetchTagJsonAsync(string tag, string pixivLanguage, CancellationToken ct)
    {
        var url = $"https://www.pixiv.net/ajax/search/tags/{Uri.EscapeDataString(tag)}?lang={pixivLanguage}";
        using var response = await SendWithRetryAsync(url, "application/json", ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The anonymous request, then — only when its answer is negative
    /// (<paramref name="isNegative"/>) or a 401/403 — one signed-in retry of
    /// the same URL. The signed-in answer wins when it is positive; when it is
    /// negative too it confirms the anonymous negative (or replaces a refusal);
    /// when it is unavailable or unreadable the anonymous outcome stands.
    /// </summary>
    private async Task<T> FetchJsonAsync<T>(
        string url,
        Func<HttpStatusCode, string, bool, T> interpret,
        Func<T, bool> isNegative,
        CancellationToken ct)
    {
        HttpStatusCode status;
        string body;
        using (var response = await SendWithRetryAsync(url, "application/json", ct).ConfigureAwait(false))
        {
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        T anonymous;
        ExceptionDispatchInfo? refusal = null;
        try
        {
            anonymous = interpret(status, body, false);
            if (!isNegative(anonymous))
                return anonymous;
        }
        catch (HttpRequestException ex) when (IsRefusal(ex.StatusCode))
        {
            refusal = ExceptionDispatchInfo.Capture(ex);
            anonymous = default!;
        }

        if (SignedInFallback is { } fallback
            && await fallback.TryGetAsync(url, ct).ConfigureAwait(false) is { } signedIn)
        {
            try
            {
                var answer = interpret((HttpStatusCode)signedIn.StatusCode, signedIn.Body, true);
                if (!isNegative(answer) || refusal is not null)
                    return answer;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Never let a broken signed-in answer turn a confirmed negative into a failure.
                _log($"pixiv signed-in retry could not be read ({ex.GetType().Name}); keeping the anonymous answer");
            }
        }

        refusal?.Throw();
        return anonymous;
    }

    private static bool IsRefusal(HttpStatusCode? status)
        => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private static void ThrowIfNotSuccess(HttpStatusCode status)
    {
        if ((int)status is < 200 or > 299)
            throw new HttpRequestException(
                $"Response status code does not indicate success: {(int)status} ({status}).", null, status);
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        string url, string accept, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using (await _rateLimiter.AcquireAsync(ct).ConfigureAwait(false))
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Accept", accept);
                var response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                var transient = response.StatusCode == HttpStatusCode.TooManyRequests
                                || (int)response.StatusCode >= 500;
                if (!transient || attempt >= _retryDelays.Count)
                    return response;

                _log($"pixiv returned {(int)response.StatusCode}, retrying in {_retryDelays[attempt].TotalSeconds}s: {url}");
                response.Dispose();
            }
            await Task.Delay(_retryDelays[attempt], ct).ConfigureAwait(false);
        }
    }

    public void Dispose() => _http.Dispose();
}
