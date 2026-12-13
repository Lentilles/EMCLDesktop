using System.Text;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using Xunit;

namespace EMCLDesktop.Tests;

public sealed class ConfigurationLibraryTests
{
    [Fact]
    public async Task BatchRevertSkipsConnectedSessionAndReportsUnchangedTemplates()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var session = workspace.SelectedSession;
        session.SelectedConfiguration = "Connected";
        session.ResetTemplateChanges();
        session.Host = "modified";
        session.IsConnected = true;
        workspace.SetSelectedTemplates(["Connected", "Unchanged"]);

        Assert.False(workspace.CanRevertSelectedTemplates);
        var result = await workspace.ApplyToSelectedTemplatesAsync(["Connected", "Unchanged"], "revert");
        Assert.True(session.HasUnsavedTemplateChanges);
        Assert.Equal("modified", session.Host);
        Assert.Equal("Отменены изменения: 1/2 счётчиков.", result);
    }

    [Fact]
    public async Task TemplateChangesTrackSettingsAndNestedOptionsAndClearWhenReverted()
    {
        await using var model = new MainViewModel();
        model.ResetTemplateChanges();
        var host = model.Host;
        model.Host = "changed";
        Assert.True(model.HasUnsavedTemplateChanges);
        model.Host = host;
        Assert.False(model.HasUnsavedTemplateChanges);
        model.ConformanceOptions[0].IsSelected = !model.ConformanceOptions[0].IsSelected;
        Assert.True(model.HasUnsavedTemplateChanges);
        model.ConformanceOptions[0].IsSelected = !model.ConformanceOptions[0].IsSelected;
        Assert.False(model.HasUnsavedTemplateChanges);
        model.HdlcRetryEditor.IsEnabled = true;
        Assert.True(model.HasUnsavedTemplateChanges);
        model.HdlcRetryEditor.IsEnabled = false;
        Assert.False(model.HasUnsavedTemplateChanges);
    }

    [Fact]
    public async Task RenamePreservesContentAndRejectsDuplicateAndInvalidNames()
    {
        var directory = Path.Combine(Path.GetTempPath(), "emcl-rename-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var library = new ConfigurationLibrary(directory);
            await library.SaveAsync("Meter", "{\"value\":1}"u8.ToArray());
            await library.SaveAsync("Other", "{\"value\":2}"u8.ToArray());
            Assert.Throws<ArgumentException>(() => library.Rename("Meter", "other"));
            Assert.Throws<ArgumentException>(() => library.Rename("Meter", "../bad"));
            library.Rename("Meter", "meter");
            library.Rename("meter", "New name");
            Assert.Equal("{\"value\":1}", Encoding.UTF8.GetString(await library.ReadAsync("New name")));
            Assert.DoesNotContain("Meter", library.List());
            Assert.Equal("{\"value\":2}", Encoding.UTF8.GetString(await library.ReadAsync("Other")));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task SavedEntriesRemainAvailableAndInvalidReplacementPreservesOriginal()
    {
        var directory = Path.Combine(Path.GetTempPath(), "emcl-config-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var library = new ConfigurationLibrary(directory);
            await library.SaveAsync("Счётчик", Encoding.UTF8.GetBytes("{\"catalog\":{}}"));
            var reopened = new ConfigurationLibrary(directory);
            Assert.Equal(new[] { "Счётчик" }, reopened.List());
            await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => reopened.SaveAsync("Счётчик", "{"u8.ToArray()));
            Assert.Equal("{\"catalog\":{}}", Encoding.UTF8.GetString(await reopened.ReadAsync("Счётчик")));
            await reopened.SaveAsync("Счётчик", "{}"u8.ToArray());
            Assert.Equal("{}", Encoding.UTF8.GetString(await library.ReadAsync("Счётчик")));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task BundleRoundTripPreservesSelectedTemplatesAndSkipsExistingNames()
    {
        var root = Path.Combine(Path.GetTempPath(), "emcl-bundle-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new ConfigurationLibrary(Path.Combine(root, "source"));
            await source.SaveAsync("Один", "{\"format\":\"EMCLDesktop\",\"value\":1}"u8.ToArray());
            await source.SaveAsync("Два", "{\"format\":\"EMCLDesktop\",\"value\":2}"u8.ToArray());
            await source.SaveAsync("Три", "{\"format\":\"EMCLDesktop\",\"value\":3}"u8.ToArray());
            var bundle = await source.ExportAsync(["Один", "Два"]);
            using var document = System.Text.Json.JsonDocument.Parse(bundle);
            var destination = new ConfigurationLibrary(Path.Combine(root, "destination"));
            await destination.SaveAsync("Один", "{\"format\":\"EMCLDesktop\",\"value\":99}"u8.ToArray());
            var result = await destination.ImportAsync(document.RootElement);
            Assert.Equal((1, 1), result);
            Assert.Equal(new[] { "Два", "Один" }, destination.List().OrderBy(x => x, StringComparer.Ordinal).ToArray());
            Assert.Contains("99", Encoding.UTF8.GetString(await destination.ReadAsync("Один")));
            Assert.Contains("2", Encoding.UTF8.GetString(await destination.ReadAsync("Два")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task InvalidBundleDoesNotImportEarlierEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), "emcl-bundle-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var library = new ConfigurationLibrary(root);
            using var document = System.Text.Json.JsonDocument.Parse("""
                {"schemaVersion":1,"templates":[
                  {"name":"good","configuration":{"format":"EMCLDesktop"}},
                  {"name":"../bad","configuration":{"format":"EMCLDesktop"}}
                ]}
                """);
            await Assert.ThrowsAsync<ArgumentException>(() => library.ImportAsync(document.RootElement));
            Assert.Empty(library.List());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("")]
    public async Task RejectsInvalidNames(string name)
    {
        var library = new ConfigurationLibrary(Path.GetTempPath());
        await Assert.ThrowsAsync<ArgumentException>(() => library.SaveAsync(name, "{}"u8.ToArray()));
    }
}
