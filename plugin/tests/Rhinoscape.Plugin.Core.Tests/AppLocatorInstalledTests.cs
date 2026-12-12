using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin.Core.Tests;

/// <summary>
/// The per-user installer puts the app in %LOCALAPPDATA%\Programs\rhinoscape and the Yak
/// package puts the plugin under %APPDATA%\McNeel\Rhinoceros\packages\8.0\rhinoscape\...,
/// so the plugin must find the app there with no setting or environment variable.
/// </summary>
public class AppLocatorInstalledTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rs-applocator-inst-" + Guid.NewGuid().ToString("N"));

    public AppLocatorInstalledTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Touch(params string[] parts)
    {
        var p = Path.Combine(new[] { _root }.Concat(parts).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "");
        return p;
    }

    private string YakPluginDir(string tfm)
    {
        var d = Path.Combine(_root, "Roaming", "McNeel", "Rhinoceros", "packages", "8.0", "rhinoscape", "0.0.1", tfm);
        Directory.CreateDirectory(d);
        return d;
    }

    [Theory]
    [InlineData("net7.0")]
    [InlineData("net48")]
    public void Yak_installed_plugin_finds_per_user_installed_app(string tfm)
    {
        var local = Path.Combine(_root, "Local");
        var exe = Touch("Local", "Programs", "rhinoscape", AppLocator.ExeName);

        var r = AppLocator.Resolve(null, YakPluginDir(tfm), local);

        Assert.True(r.Found);
        Assert.Equal("installed", r.Source);
        Assert.Equal(Path.GetFullPath(exe), r.Path);
    }

    [Fact]
    public void Setting_and_sibling_still_win_over_installed_app()
    {
        var local = Path.Combine(_root, "Local");
        Touch("Local", "Programs", "rhinoscape", AppLocator.ExeName);
        var plugin = YakPluginDir("net7.0");
        var configured = Touch("custom", AppLocator.ExeName);
        var sibling = Touch("Roaming", "McNeel", "Rhinoceros", "packages", "8.0", "rhinoscape", "0.0.1", "net7.0", "app", AppLocator.ExeName);

        Assert.Equal("setting", AppLocator.Resolve(configured, plugin, local).Source);
        Assert.Equal("sibling", AppLocator.Resolve(null, plugin, local).Source);
        File.Delete(sibling);
        Assert.Equal("installed", AppLocator.Resolve(null, plugin, local).Source);
    }

    [Fact]
    public void Dev_build_in_repo_wins_over_installed_app()
    {
        var local = Path.Combine(_root, "Local");
        Touch("Local", "Programs", "rhinoscape", AppLocator.ExeName);
        Touch("repo", "rhinoscape.slnx");
        Touch("repo", "app", "src", "Rhinoscape.App", "bin", "Release", "net10.0", AppLocator.ExeName);
        var plugin = Path.Combine(_root, "repo", "plugin", "src", "Rhinoscape.Plugin", "bin", "Release", "net7.0");
        Directory.CreateDirectory(plugin);

        Assert.Equal("dev", AppLocator.Resolve(null, plugin, local).Source);
    }

    [Fact]
    public void Missing_install_is_reported_in_tried_list()
    {
        var local = Path.Combine(_root, "Local");
        var r = AppLocator.Resolve(null, YakPluginDir("net7.0"), local);

        Assert.False(r.Found);
        Assert.Contains(Path.Combine(local, "Programs", "rhinoscape", AppLocator.ExeName), r.Tried);
    }

    [Fact]
    public void Null_local_app_data_skips_installed_location()
    {
        var r = AppLocator.Resolve(null, YakPluginDir("net7.0"), null);
        Assert.DoesNotContain(r.Tried, t => t.Contains(Path.Combine("Programs", "rhinoscape")));
    }
}
