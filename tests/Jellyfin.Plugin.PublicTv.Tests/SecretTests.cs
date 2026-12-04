using Jellyfin.Plugin.PublicTv.Services;
using MediaBrowser.Common.Configuration;
using Xunit;

namespace Jellyfin.Plugin.PublicTv.Tests;

public sealed class SecretTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ptv-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ProtectRoundTrip_NoPlainText()
    {
        var p = new SecretProtector(new FakePaths(_dir));
        var c = p.Protect("s3cret-password");
        Assert.DoesNotContain("s3cret", c, StringComparison.Ordinal);
        Assert.Equal("s3cret-password", p.Unprotect(c));
        var tok = p.ProtectToken("https://example.com/live/u/p/1.ts");
        Assert.DoesNotContain("/", tok, StringComparison.Ordinal);
        Assert.Equal("https://example.com/live/u/p/1.ts", p.UnprotectToken(tok));
        Assert.Equal(string.Empty, p.Unprotect("ptv1:garbage"));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(Path.Combine(_dir, "PublicTv", "secret.key"));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    internal sealed class FakePaths(string dir) : IApplicationPaths
    {
        public string ProgramDataPath => dir;
        public string WebPath => dir;
        public string ProgramSystemPath => dir;
        public string DataPath => dir;
        public string ImageCachePath => dir;
        public string PluginsPath => dir;
        public string PluginConfigurationsPath => dir;
        public string LogDirectoryPath => dir;
        public string ConfigurationDirectoryPath => dir;
        public string SystemConfigurationFilePath => dir;
        public string CachePath => dir;
        public string TempDirectory => dir;
        public string VirtualDataPath => dir;
        public string TrickplayPath => dir;
        public string BackupPath => dir;
        public void MakeSanityCheckOrThrow() { }
        public void CreateAndCheckMarker(string path, string markerName, bool recursive = false) { }
    }
}
