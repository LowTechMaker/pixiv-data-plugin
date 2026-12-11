using System.Text.RegularExpressions;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors;

/// <summary>
/// Extracts a pixiv author id from the address of an author's page:
/// <c>/users/123</c> (optionally behind a language segment such as <c>/en/</c>
/// or <c>/zh-tw/</c>) or the older <c>member.php?id=123</c>. Pure string work.
/// </summary>
internal static partial class PixivAuthorUrlParser
{
    [GeneratedRegex(@"^/(?:[a-z]{2}(?:-[a-z]{2,4})?/)?users/(?<id>\d{1,12})(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsersPath();

    [GeneratedRegex(@"^/member(?:_illust)?\.php$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MemberPath();

    [GeneratedRegex(@"(?:^|[?&])id=(?<id>\d{1,12})(?:&|$)", RegexOptions.CultureInvariant)]
    private static partial Regex IdQuery();

    internal static AuthorKey? TryParse(string url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !(uri.Host.Equals("pixiv.net", StringComparison.OrdinalIgnoreCase)
                 || uri.Host.EndsWith(".pixiv.net", StringComparison.OrdinalIgnoreCase)))
            return null;

        var users = UsersPath().Match(uri.AbsolutePath);
        if (users.Success) return Key(users.Groups["id"].Value);

        if (MemberPath().IsMatch(uri.AbsolutePath) && IdQuery().Match(uri.Query) is { Success: true } query)
            return Key(query.Groups["id"].Value);

        return null;
    }

    private static AuthorKey? Key(string digits)
    {
        var id = digits.TrimStart('0');
        return id.Length == 0 ? null : new AuthorKey(PixivFolderNameParser.ProviderId, id);
    }
}
