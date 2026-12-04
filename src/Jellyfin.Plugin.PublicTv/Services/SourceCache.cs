using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PublicTv.Services;

/// <summary>A channel as delivered by a source. <see cref="Url"/> may contain credentials and is never sent to clients.</summary>
public sealed class SourceChannel
{
    /// <summary>Gets or sets the stable key inside the source (tvg-id, stream id …).</summary>
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string Logo { get; set; } = string.Empty;

    public string EpgId { get; set; } = string.Empty;

    public string Group { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the upstream is HLS (else MPEG-TS/progressive).</summary>
    public bool IsHls { get; set; }
}

/// <summary>Cached channel lists of all sources, persisted encrypted (they may contain credentials in URLs).</summary>
public class SourceCache
{
    private readonly SecretProtector _protector;
    private readonly ILogger<SourceCache> _logger;
    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, List<SourceChannel>>? _data;

    public SourceCache(SecretProtector protector, IApplicationPaths paths, ILogger<SourceCache> logger)
    {
        _protector = protector;
        _logger = logger;
        _path = Path.Combine(paths.PluginConfigurationsPath, "PublicTv", "sources-cache.bin");
    }

    /// <summary>Gets the channels of a source.</summary>
    /// <param name="sourceId">Source id.</param>
    /// <returns>Channels (empty if unknown).</returns>
    public IReadOnlyList<SourceChannel> Get(string sourceId)
    {
        lock (_lock)
        {
            Load();
            return _data!.TryGetValue(sourceId, out var l) ? l : Array.Empty<SourceChannel>();
        }
    }

    /// <summary>Stores the channels of a source.</summary>
    /// <param name="sourceId">Source id.</param>
    /// <param name="channels">Channels.</param>
    public void Set(string sourceId, List<SourceChannel> channels)
    {
        lock (_lock)
        {
            Load();
            _data![sourceId] = channels;
            Save();
        }
    }

    /// <summary>Removes a source.</summary>
    /// <param name="sourceId">Source id.</param>
    public void Remove(string sourceId)
    {
        lock (_lock)
        {
            Load();
            if (_data!.Remove(sourceId))
            {
                Save();
            }
        }
    }

    /// <summary>Finds a cached channel by source id and key.</summary>
    /// <param name="sourceId">Source id.</param>
    /// <param name="key">Channel key.</param>
    /// <returns>Channel or null.</returns>
    public SourceChannel? Find(string sourceId, string key)
        => Get(sourceId).FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.Ordinal));

    private void Load()
    {
        if (_data is not null)
        {
            return;
        }

        _data = new Dictionary<string, List<SourceChannel>>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(_path))
            {
                var json = _protector.Unprotect(File.ReadAllText(_path));
                if (json.Length > 0)
                {
                    _data = JsonSerializer.Deserialize<Dictionary<string, List<SourceChannel>>>(json) ?? _data;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning("Public TV: source cache could not be read ({Type}), sources will be refreshed", ex.GetType().Name);
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, _protector.Protect(JsonSerializer.Serialize(_data)));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tmp, _path, true);
    }
}
