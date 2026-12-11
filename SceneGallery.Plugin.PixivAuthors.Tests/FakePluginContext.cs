using SceneGallery.PluginSdk;

namespace SceneGallery.Plugin.PixivAuthors.Tests;

/// <summary>An <see cref="IPluginContext"/> with a real storage directory, an in-memory settings store, and a recorded log. Actions are recorded. Browser profiles and user interaction are not used by the tested paths (the signed-in session is injected as a fake) and fail loudly if touched.</summary>
internal sealed class FakePluginContext : IPluginContext, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();

    internal FakePluginContext(string language = "en-US")
    {
        Language = language;
        StorageDirectory = Path.Combine(Path.GetTempPath(), "PixivAuthorsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(StorageDirectory);
    }

    public PluginManifest Manifest { get; } = new(
        "pixiv", "Pixiv Authors", "0.0.0-test", null, null, new Version(2, 1), new Version(1, 0), []);

    public string StorageDirectory { get; }

    public string Language { get; }

    public RecordingLog Log { get; } = new();

    IPluginLog IPluginContext.Log => Log;

    public FakeSettings Settings { get; } = new();

    IPluginSettings IPluginContext.Settings => Settings;

    public IUserInteraction User => throw new NotSupportedException();

    public IBrowserProfiles Browser => throw new NotSupportedException();

    public CancellationToken Stopping => _stopping.Token;

    public List<IPluginCapability> Registered { get; } = [];

    public List<Type> RegisteredAs { get; } = [];

    public void Register<T>(T capability) where T : class, IPluginCapability
    {
        Registered.Add(capability);
        RegisteredAs.Add(typeof(T));
    }

    public List<PluginAction> Actions { get; } = [];

    public void AddAction(PluginAction action) => Actions.Add(action);

    /// <summary>Cancels <see cref="Stopping"/>, as the host does when it begins shutting down.</summary>
    public void Stop() => _stopping.Cancel();

    /// <summary>The single capability registered under <typeparamref name="T"/> (one object may be registered under several).</summary>
    public T Capability<T>() where T : class, IPluginCapability
        => (T)Registered[RegisteredAs.Select((type, index) => (type, index)).Single(entry => entry.type == typeof(T)).index];

    public void Dispose()
    {
        _stopping.Dispose();
        try { Directory.Delete(StorageDirectory, recursive: true); } catch (IOException) { }
    }

    internal sealed class RecordingLog : IPluginLog
    {
        public List<string> Messages { get; } = [];

        public void Info(string message) { lock (Messages) Messages.Add(message); }

        public void Warn(string message) { lock (Messages) Messages.Add(message); }

        public void Error(string message, Exception? exception = null) { lock (Messages) Messages.Add(message); }
    }

    /// <summary>Follows the host's contract: legacy values are imported once, only for defined keys, and only when nothing is stored yet.</summary>
    internal sealed class FakeSettings : IPluginSettings
    {
        private readonly Dictionary<string, SettingDefinition> _definitions = [];
        private readonly Dictionary<string, string?> _values = [];

        public IReadOnlyCollection<SettingDefinition> Definitions => _definitions.Values;

        public int LegacyReads { get; private set; }

        public Exception? LegacyFailure { get; private set; }

        public void Define(IReadOnlyList<SettingDefinition> definitions)
        {
            foreach (var definition in definitions)
                _definitions[definition.Key] = definition;
        }

        public void ImportLegacy(Func<IReadOnlyDictionary<string, string?>?> readLegacy)
        {
            if (_values.Count > 0) return;
            LegacyReads++;
            IReadOnlyDictionary<string, string?>? legacy;
            try { legacy = readLegacy(); }
            catch (Exception ex)
            {
                // The host logs it, keeps the old file and runs on defaults.
                LegacyFailure = ex;
                return;
            }
            if (legacy is null) return;
            foreach (var (key, value) in legacy)
                if (_definitions.ContainsKey(key))
                    _values[key] = value;
        }

        public string? Get(string key)
            => _values.TryGetValue(key, out var value) ? value
                : _definitions.TryGetValue(key, out var definition) ? definition.DefaultValue : null;

        public void Set(string key, string? value)
        {
            _values[key] = value;
            Changed?.Invoke(key);
        }

        public event Action<string>? Changed;
    }
}
