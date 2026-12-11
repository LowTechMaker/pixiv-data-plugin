using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors.Tests;

/// <summary>
/// Settings are host-owned in 2.0 (host-settings.json, secrets protected by the host). What the plugin still owns is
/// declaring them and bringing the 1.x settings.json over once, including its DPAPI-protected SauceNao key.
/// </summary>
public sealed class PluginSettingsSecretStorageTests
{
    private const string TestSecret = "test-secret-value";

    // The 1.x file's property name; pinned here so the import contract cannot drift with the constant.
    private const string LegacySecretProperty = "sauceNaoApiKey";

    private static async Task<(PixivAuthorPlugin Plugin, FakePluginContext Context)> StartAsync(string? legacyJson)
    {
        var context = new FakePluginContext();
        if (legacyJson is not null)
            File.WriteAllText(Path.Combine(context.StorageDirectory, PixivSettings.LegacyFileName), legacyJson);
        var plugin = new PixivAuthorPlugin();
        await plugin.InitializeForTests(context,
            new PixivApiClient(new RateLimiter(TimeSpan.Zero), _ => { }, new NeverCalledHandler(), []));
        return (plugin, context);
    }

    [Fact]
    public async Task LegacyPlaintext_IsImportedAndTheOldFileIsLeftAlone()
    {
        var legacyJson = $$"""
            {
              "destinationFolderName": "TestPixiv",
              "usesRatingFolders": false,
              "{{LegacySecretProperty}}": "{{TestSecret}}"
            }
            """;
        var (plugin, context) = await StartAsync(legacyJson);
        await using var _ = plugin;
        using var __ = context;

        Assert.Equal("TestPixiv", context.Settings.Get(PixivSettings.DestinationFolderKey));
        Assert.Equal("false", context.Settings.Get(PixivSettings.UsesRatingFoldersKey));
        Assert.Equal(TestSecret, context.Settings.Get(PixivSettings.SauceNaoKey));
        Assert.Equal(new ImportDestination("TestPixiv", false), plugin.Destination);
        // The host re-protects secrets in its own file; rolling back to the 1.x plugin must still find its file as it was.
        Assert.Equal(legacyJson, File.ReadAllText(Path.Combine(context.StorageDirectory, PixivSettings.LegacyFileName)));
    }

    [Fact]
    public void TheSauceNaoKeyIsTheOneXPropertyName()
        => Assert.Equal(LegacySecretProperty, PixivSettings.SauceNaoKey);

    [Fact]
    public async Task LegacyProtectedSecret_IsDecryptedOnImportWithoutLeavingPlaintextBehind()
    {
        var protectedValue = DpapiSecretProtector.Protect(TestSecret)!;
        var legacyJson = $$"""{"{{LegacySecretProperty}}":"{{protectedValue}}"}""";
        var (plugin, context) = await StartAsync(legacyJson);
        await using var _ = plugin;
        using var __ = context;

        Assert.Equal(TestSecret, context.Settings.Get(PixivSettings.SauceNaoKey));
        Assert.DoesNotContain(TestSecret, File.ReadAllText(Path.Combine(context.StorageDirectory, PixivSettings.LegacyFileName)));
        Assert.DoesNotContain(context.Log.Messages, message => message.Contains(TestSecret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TamperedCiphertext_ImportsAsUnsetAndLogsSafeWarning()
    {
        var encryptedValue = DpapiSecretProtector.Protect(TestSecret)!;
        var bytes = Convert.FromBase64String(encryptedValue[DpapiSecretProtector.Prefix.Length..]);
        bytes[^1] ^= 0xff;
        var tamperedValue = DpapiSecretProtector.Prefix + Convert.ToBase64String(bytes);
        var (plugin, context) = await StartAsync($$"""{"{{LegacySecretProperty}}":"{{tamperedValue}}"}""");
        await using var _ = plugin;
        using var __ = context;

        Assert.Null(context.Settings.Get(PixivSettings.SauceNaoKey));
        Assert.False(((IReverseImageSearch)plugin).IsConfigured);
        var warning = Assert.Single(context.Log.Messages, message => message.StartsWith("WARNING:", StringComparison.Ordinal));
        Assert.Equal(
            $"WARNING: Secret setting '{LegacySecretProperty}' could not be decrypted (DPAPI decryption failed). It may belong to a different computer or Windows user; configure it again.",
            warning);
        Assert.DoesNotContain(TestSecret, warning);
        Assert.DoesNotContain(tamperedValue, warning);
    }

    [Fact]
    public async Task WithoutALegacyFile_DefaultsApplyAndNothingIsWrittenByThePlugin()
    {
        var (plugin, context) = await StartAsync(null);
        await using var _ = plugin;
        using var __ = context;

        Assert.Equal(1, context.Settings.LegacyReads);
        Assert.Equal(new ImportDestination("Pixiv", true), plugin.Destination);
        Assert.Null(context.Settings.Get(PixivSettings.SauceNaoKey));
        // 1.x created a default settings.json on first load; the host owns the file now.
        Assert.False(File.Exists(Path.Combine(context.StorageDirectory, PixivSettings.LegacyFileName)));
    }

    [Fact]
    public async Task UnreadableLegacyFile_FallsBackToDefaultsAndLeavesTheFile()
    {
        const string broken = "{ not json";
        var (plugin, context) = await StartAsync(broken);
        await using var _ = plugin;
        using var __ = context;

        Assert.IsAssignableFrom<System.Text.Json.JsonException>(context.Settings.LegacyFailure);
        Assert.Equal(new ImportDestination("Pixiv", true), plugin.Destination);
        Assert.Equal(broken, File.ReadAllText(Path.Combine(context.StorageDirectory, PixivSettings.LegacyFileName)));
    }

    [Fact]
    public async Task EmptyLegacyDestination_StaysEmptySoImportsSkipTheProviderFolder()
    {
        var (plugin, context) = await StartAsync("""{"destinationFolderName":"","usesRatingFolders":true}""");
        await using var _ = plugin;
        using var __ = context;

        Assert.Equal(new ImportDestination("", true), plugin.Destination);
    }

    [Fact]
    public async Task SettingsAreDeclaredWithTheirOneXKeysKindsAndDefaults()
    {
        var (plugin, context) = await StartAsync(null);
        await using var _ = plugin;
        using var __ = context;

        var byKey = context.Settings.Definitions.ToDictionary(definition => definition.Key);
        Assert.Equal(3, byKey.Count);
        Assert.Equal((SettingKind.Text, "Pixiv"), (byKey["destinationFolderName"].Kind, byKey["destinationFolderName"].DefaultValue));
        Assert.Equal((SettingKind.Boolean, "true"), (byKey["usesRatingFolders"].Kind, byKey["usesRatingFolders"].DefaultValue));
        var secret = byKey[LegacySecretProperty];
        Assert.Equal(SettingKind.Secret, secret.Kind);
        Assert.Null(secret.DefaultValue);
    }

    [Fact]
    public async Task DestinationFollowsLaterSettingChanges()
    {
        var (plugin, context) = await StartAsync(null);
        await using var _ = plugin;
        using var __ = context;

        context.Settings.Set(PixivSettings.DestinationFolderKey, "  Renamed  ");
        context.Settings.Set(PixivSettings.UsesRatingFoldersKey, "false");

        Assert.Equal(new ImportDestination("Renamed", false), plugin.Destination);
    }

    [Fact]
    public async Task ReverseSearchIsConfiguredOnlyWithAKeyAndFollowsLaterChanges()
    {
        var (plugin, context) = await StartAsync(null);
        await using var _ = plugin;
        using var __ = context;
        var search = context.Capability<IReverseImageSearch>();

        Assert.Equal("SauceNAO", search.ServiceName);
        Assert.False(search.IsConfigured);
        Assert.Null(await search.SearchAsync(Path.Combine(context.StorageDirectory, "none.png"), default));

        context.Settings.Set(PixivSettings.SauceNaoKey, "  some-key  ");
        Assert.True(search.IsConfigured);

        context.Settings.Set(PixivSettings.SauceNaoKey, "   ");
        Assert.False(search.IsConfigured);
    }

    [Fact]
    public async Task EveryCapabilityIsRegisteredOnceUnderTheSamePixivProvider()
    {
        var (plugin, context) = await StartAsync(null);
        await using var _ = plugin;
        using var __ = context;

        Assert.Equal(
            new[] { typeof(IAccountStatus), typeof(IArtworkSource), typeof(IAuthorPostSource), typeof(IAuthorSource), typeof(IReverseImageSearch), typeof(ITagDictionary) }
                .OrderBy(type => type.FullName),
            context.RegisteredAs.OrderBy(type => type.FullName));
        Assert.All(context.Registered.OfType<IProviderCapability>(), capability => Assert.Equal("pixiv", capability.ProviderId));
    }

    private sealed class NeverCalledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("Settings tests must not reach the network.");
    }
}
