using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors;

/// <summary>
/// The plugin's declared settings. Since SDK 2.0 the host owns the values (and encrypts the secret);
/// what stays here is the declaration, the keys, and the one-time import of the 1.x <c>settings.json</c>.
/// </summary>
internal static class PixivSettings
{
    // The keys are the 1.x JSON property names, so the legacy file imports without renaming anything.
    internal const string DestinationFolderKey = "destinationFolderName";
    internal const string UsesRatingFoldersKey = "usesRatingFolders";
    internal const string SauceNaoKey = "sauceNaoApiKey";
    internal const string DefaultDestinationFolder = "Pixiv";
    internal const string LegacyFileName = "settings.json";

    internal static void Define(IPluginSettings settings)
        => settings.Define(
        [
            new SettingDefinition(DestinationFolderKey, "Destination folder",
                "Folder inserted below the organized import subfolder. Leave empty to skip the provider folder.",
                SettingKind.Text, DefaultDestinationFolder),
            new SettingDefinition(UsesRatingFoldersKey, "Use rating folders",
                "Split Pixiv imports into G / R-18 / R-18G folders.",
                SettingKind.Boolean, "true"),
            new SettingDefinition(SauceNaoKey, "SauceNao API key",
                "Used by Pixiv reverse image search on the import page.",
                SettingKind.Secret),
        ]);

    /// <summary>Reads the 1.x file as it is; the host decides whether to import it and never rewrites it.</summary>
    internal static void ImportLegacy(IPluginSettings settings, string storageDirectory, Action<string> log)
        => settings.ImportLegacy(() => LegacyPluginSettingsReader.Read(
            Path.Combine(storageDirectory, LegacyFileName), [SauceNaoKey], log));

    internal static ImportDestination ReadDestination(IPluginSettings? settings)
        => new((settings?.Get(DestinationFolderKey) ?? DefaultDestinationFolder).Trim(),
            !bool.TryParse(settings?.Get(UsesRatingFoldersKey), out var uses) || uses);

    internal static string? ReadSauceNaoKey(IPluginSettings? settings)
        => settings?.Get(SauceNaoKey) is { } key && !string.IsNullOrWhiteSpace(key) ? key.Trim() : null;
}
