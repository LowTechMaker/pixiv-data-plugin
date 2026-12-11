using System.Reflection;
using NetArchTest.Rules;
using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors.Tests
{
    public sealed class ArchitectureTests
    {
        private static readonly Assembly Plugin = typeof(PixivAuthorPlugin).Assembly;

        [Fact]
        public void EveryProductionTypeIsAccountedForByTheLayerContract()
        {
            var providerNamespace = typeof(PixivAuthorPlugin).Namespace!;
            var types = Plugin.GetTypes()
                .Where(type => !type.IsNested && (type.Namespace == providerNamespace ||
                    type.Namespace?.StartsWith(providerNamespace + ".", StringComparison.Ordinal) == true))
                .Select(type => type.Name).OrderBy(name => name, StringComparer.Ordinal);
            Assert.Equal(new[]
            {
                nameof(ArtworkDiskCache), nameof(AuthorDiskCache), nameof(IPixivSignedInFetcher), nameof(IPixivWebSession),
                nameof(PixivAliasDetector), nameof(PixivApiClient), nameof(PixivAuthorUrlParser),
                nameof(PixivAuthorPlugin), nameof(PixivAvatarDownload), nameof(PixivFetchCoordinator), nameof(PixivFilenameParser),
                nameof(PixivFolderNameParser), nameof(PixivRuntime), nameof(PixivSignedInFallback), nameof(PixivTagDictionary), nameof(PixivTagLanguage),
                nameof(PixivTagParser), nameof(PixivSettings), nameof(PixivWebResponse), nameof(PixivWebViewClient),
                nameof(SauceNaoClient), nameof(SauceNaoImageEncoder),
                nameof(SauceNaoPixivResult), nameof(SauceNaoResponseParser), nameof(TagDiskCache),
            }.OrderBy(name => name, StringComparer.Ordinal), types);
        }

        [Fact]
        public void PublicContractAndCapabilitiesRemainCompatible()
        {
            Assert.Equal("SceneGallery.Plugin.PixivAuthors", Plugin.GetName().Name);
            Assert.Equal(new[] { typeof(PixivAuthorPlugin), typeof(PixivFilenameParser), typeof(PixivFolderNameParser) }.OrderBy(t => t.FullName),
                Plugin.GetExportedTypes().OrderBy(t => t.FullName));
            var entry = typeof(PixivAuthorPlugin);
            Assert.NotNull(entry.GetConstructor(Type.EmptyTypes));
            Type[] capabilities = [typeof(IPlugin), typeof(IAuthorSource), typeof(IArtworkSource), typeof(IAuthorPostSource),
                typeof(ITagDictionary), typeof(IReverseImageSearch), typeof(IAccountStatus), typeof(IAsyncDisposable)];
            Assert.Equal(capabilities.SelectMany(t => t.GetInterfaces().Append(t)).Distinct().OrderBy(t => t.FullName),
                entry.GetInterfaces().OrderBy(t => t.FullName));
            // TryParseFilename, both TryParseFolderName and the tag FetchAsync are explicit implementations: two capabilities share those names.
            Assert.Equal(new[]
            {
                "DisposeAsync", "FetchAsync", "GetArtworkUrl", "GetAuthorAsync", "GetProfileUrl", "GetStatusAsync", "InitializeAsync", "ListPostsAsync",
                "SearchAsync", "TryGetCached", "TryParseAuthorUrl", "TryParseUrl",
                "get_CanRefresh", "get_Destination", "get_IsConfigured", "get_ProviderId", "get_ServiceName", "get_Slot",
            }, entry.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).OrderBy(name => name, StringComparer.Ordinal));
            Assert.Equal(["TryParse", "TryParseUrl"], typeof(PixivFilenameParser).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.Name).Order());
            Assert.Equal(typeof(ArtworkId), typeof(PixivFilenameParser).GetMethod("TryParse", [typeof(string)])!.ReturnType);
            Assert.Equal(typeof(ArtworkId), typeof(PixivFilenameParser).GetMethod("TryParseUrl", [typeof(string)])!.ReturnType);
            var folder = Assert.Single(typeof(PixivFolderNameParser).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
            Assert.Equal("TryParse", folder.Name);
            Assert.Equal(typeof(ParsedAuthor), folder.ReturnType);
            Assert.Equal(typeof(string), Assert.Single(folder.GetParameters()).ParameterType);
            // The provider id is the key of the user's folders and sidecars; it never changes.
            Assert.Equal("pixiv", typeof(PixivFolderNameParser).GetField("ProviderId")!.GetRawConstantValue());
            Assert.Equal(typeof(Task<TagArticle?>), typeof(ITagDictionary).GetMethod("FetchAsync")!.ReturnType);
            Assert.Equal(typeof(TagArticle), typeof(ITagDictionary).GetMethod("TryGetCached")!.ReturnType);
        }

        [Fact]
        public void ShippingAssemblyReferencesOnlyTheCompileOnlySdkAndCore()
        {
            var references = Plugin.GetReferencedAssemblies();
            // SDK 2.x and Core 1.0 are compile-only contracts; the host provides them at run time.
            // The SDK package is 2.1.0 (IAccountStatus), but its assembly version stays 2.0.0.0 for all of 2.x.
            Assert.Equal(new Version(2, 0, 0, 0), Assert.Single(references, reference => reference.Name == "SceneGallery.PluginSdk").Version);
            Assert.Equal(new Version(1, 0, 0, 0), Assert.Single(references, reference => reference.Name == "SceneGallery.PluginCore").Version);
            Assert.DoesNotContain(references, reference =>
                reference.Name!.StartsWith("KoikatsuSceneGallery", StringComparison.Ordinal)
                || reference.Name.StartsWith("SceneGallery.PluginCommon", StringComparison.Ordinal)
                || reference.Name.StartsWith("SceneGallery.Plugin.", StringComparison.Ordinal)
                || reference.Name.StartsWith("NetArchTest", StringComparison.Ordinal)
                || reference.Name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void ParsersRemainPure()
            => AssertNoDependencies([typeof(PixivFilenameParser), typeof(PixivFolderNameParser), typeof(SauceNaoResponseParser), typeof(SauceNaoPixivResult),
                typeof(PixivTagParser), typeof(PixivTagLanguage), typeof(PixivAliasDetector), typeof(PixivAuthorUrlParser)],
                "System.Net.Http", "System.IO.File", "System.IO.Directory", "Windows.",
                typeof(PixivFetchCoordinator).FullName!, typeof(PixivRuntime).FullName!, typeof(PixivApiClient).FullName!,
                typeof(SauceNaoClient).FullName!, typeof(AuthorDiskCache).FullName!, typeof(ArtworkDiskCache).FullName!, typeof(IPluginContext).FullName!);

        [Fact]
        public void TransportCannotOwnProviderPolicyOrPersistence()
            => AssertNoDependencies([typeof(PixivApiClient), typeof(SauceNaoClient)],
                typeof(PixivRuntime).FullName!, typeof(PixivFetchCoordinator).FullName!, typeof(AuthorDiskCache).FullName!,
                typeof(ArtworkDiskCache).FullName!, typeof(PixivSettings).FullName!, typeof(IPluginContext).FullName!,
                // The signed-in retry is reached only through its seam, never the browser itself.
                typeof(PixivSignedInFallback).FullName!, typeof(PixivWebViewClient).FullName!, "SceneGallery.PluginCore.WebView", "Microsoft.Web.WebView2");

        [Fact]
        public void SignedInFallbackReachesTheBrowserOnlyThroughItsSession()
            => AssertNoDependencies([typeof(PixivSignedInFallback)],
                typeof(PixivWebViewClient).FullName!, "SceneGallery.PluginCore.WebView", "Microsoft.Web.WebView2",
                typeof(PixivApiClient).FullName!, typeof(PixivFetchCoordinator).FullName!, typeof(PixivRuntime).FullName!);

        [Fact]
        public void PersistenceCannotDependOnTransportOrRuntime()
            => AssertNoDependencies([typeof(AuthorDiskCache), typeof(ArtworkDiskCache), typeof(TagDiskCache), typeof(PixivSettings)],
                typeof(PixivApiClient).FullName!, typeof(SauceNaoClient).FullName!, typeof(PixivRuntime).FullName!, typeof(PixivFetchCoordinator).FullName!);

        [Fact]
        public void EncoderCannotDependOnNetworkOrProviderPolicy()
            => AssertNoDependencies([typeof(SauceNaoImageEncoder)], "System.Net.Http", typeof(SauceNaoClient).FullName!,
                typeof(PixivRuntime).FullName!, typeof(PixivFetchCoordinator).FullName!, typeof(SauceNaoResponseParser).FullName!);

        [Fact]
        public void FetchCoordinationAndAvatarStagingCannotReachHostBrowserOrReverseSearch()
            => AssertNoDependencies([typeof(PixivFetchCoordinator), typeof(PixivTagDictionary), typeof(PixivAvatarDownload)],
                typeof(IPluginContext).FullName!, "Windows.", typeof(SauceNaoClient).FullName!,
                typeof(SauceNaoImageEncoder).FullName!);

        [Fact]
        public void TagDictionaryAndAvatarStagingCannotOwnRuntimeOrAnotherCache()
            => AssertNoDependencies([typeof(PixivTagDictionary), typeof(PixivAvatarDownload)],
                typeof(PixivRuntime).FullName!, typeof(AuthorDiskCache).FullName!, typeof(ArtworkDiskCache).FullName!,
                typeof(PixivFetchCoordinator).FullName!);

        [Fact]
        public void LowerLayersCannotDependOnEntryPoint()
        {
            var selected = Types.InAssembly(Plugin).That().HaveNameMatching("^(?!PixivAuthorPlugin$).*$");
            Assert.NotEmpty(selected.GetTypes());
            Assert.True(selected.ShouldNot().HaveDependencyOn(typeof(PixivAuthorPlugin).FullName!).GetResult().IsSuccessful);
        }

        [Fact]
        public void CoreIsReferencedNotEmbeddedAndOnlyTheWebViewClientNeedsTheWebViewPart()
        {
            // 1.x compiled the PluginCommon sources into the plugin; Core 1.0 is a shared assembly the host loads.
            Assert.Empty(Types.InAssembly(Plugin).That().ResideInNamespace("SceneGallery.PluginCore").GetTypes());
            Assert.Empty(Types.InAssembly(Plugin).That().ResideInNamespace("SceneGallery.PluginCommon").GetTypes());
            // M3: the signed-in retry needs Core's WebView page, and only its adapter may touch it.
            var result = Types.InAssembly(Plugin).That().ResideInNamespace("SceneGallery.Plugin.PixivAuthors")
                // Excludes the adapter and, should the engine list them, its compiler-generated nested types.
                .And().DoNotHaveNameMatching("^(" + nameof(PixivWebViewClient) + "$|<)")
                .ShouldNot().HaveDependencyOnAny("SceneGallery.PluginCore.WebView", "Microsoft.Web.WebView2").GetResult();
            Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypes?.Select(t => t.FullName) ?? []));
            Assert.False(Types.InAssembly(Plugin).That().HaveName(nameof(PixivWebViewClient))
                .ShouldNot().HaveDependencyOn("SceneGallery.PluginCore.WebView").GetResult().IsSuccessful);
        }

        private static void AssertNoDependencies(Type[] types, params string[] forbidden)
        {
            var pattern = "^(" + string.Join("|", types.Select(t => System.Text.RegularExpressions.Regex.Escape(t.Name))) + ")$";
            var selected = Types.InAssembly(Plugin).That().HaveNameMatching(pattern);
            Assert.Equal(types.Length, selected.GetTypes().Count());
            var result = selected.ShouldNot().HaveDependencyOnAny(forbidden).GetResult();
            Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypes?.Select(t => t.FullName) ?? []));
        }

        [Theory]
        [InlineData(nameof(Fixtures.Construction))]
        [InlineData(nameof(Fixtures.StaticCall))]
        [InlineData(nameof(Fixtures.AsyncCall))]
        public void GuardDetectsOrdinaryStaticAndAsyncDependencies(string name)
        {
            var selected = Types.InAssembly(typeof(ArchitectureTests).Assembly).That().HaveName(name);
            Assert.Single(selected.GetTypes());
            Assert.False(selected.ShouldNot().HaveDependencyOn(typeof(Fixtures.Dependency).FullName!).GetResult().IsSuccessful);
        }

        [Fact]
        public void GuardAcceptsPureFixture()
        {
            var selected = Types.InAssembly(typeof(ArchitectureTests).Assembly).That().HaveName(nameof(Fixtures.Pure));
            Assert.Single(selected.GetTypes());
            Assert.True(selected.ShouldNot().HaveDependencyOn(typeof(Fixtures.Dependency).FullName!).GetResult().IsSuccessful);
        }
    }
}

namespace SceneGallery.Plugin.PixivAuthors.Tests.Fixtures
{
    internal sealed class Dependency { internal static int Read() => Environment.TickCount; }
    internal sealed class Construction { internal object Run() => new Dependency(); }
    internal sealed class StaticCall { internal int Run() => Dependency.Read(); }
    internal sealed class AsyncCall { internal async Task<int> Run() { await Task.Yield(); return Dependency.Read(); } }
    internal sealed class Pure { internal int Run(int value) => value + 1; }
}
