using Xunit;

using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Tests;

public class ApplicationSettingsTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void RestorePreferences_AreIndependentAndPersist(bool tabs, bool connections)
    {
        string path = Path.Combine(Path.GetTempPath(), $"emcl-settings-test-{Guid.NewGuid():N}.json");
        try
        {
            var settings = new ApplicationSettings(path) { RestoreTabs = tabs, RestoreConnections = connections };
            var restored = new ApplicationSettings(path);
            Assert.Equal(tabs, restored.RestoreTabs);
            Assert.Equal(connections, restored.RestoreConnections);
            restored.RestoreTabs = !tabs;
            Assert.Equal(connections, restored.RestoreConnections);
            restored.RestoreConnections = !connections;
            Assert.Equal(!tabs, restored.RestoreTabs);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("ASCII")]
    [InlineData("UTF-8")]
    [InlineData("Windows-1251")]
    public void TextEncoding_PersistsAndSelectsMatchingFormat(string encoding)
    {
        string directory = Path.Combine(Path.GetTempPath(), "emcl-settings-test-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        try
        {
            var settings = new ApplicationSettings(path);
            Assert.Equal("ASCII", settings.TextEncoding);
            settings.TextEncoding = encoding;
            var restored = new ApplicationSettings(path);
            Assert.Equal(encoding, restored.TextEncoding);
            Assert.Equal(encoding, DlmsValuePreviewViewModel.DefaultTextFormat(restored).Label);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TextEncoding_UnknownSavedValueFallsBackToAscii()
    {
        string path = Path.Combine(Path.GetTempPath(), "emcl-settings-test-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"TextEncoding\":\"unknown\"}");
            Assert.Equal("ASCII", new ApplicationSettings(path).TextEncoding);
        }
        finally { File.Delete(path); }
    }
}
