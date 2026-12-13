using System.Text;
using System.Text.Json;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using Xunit;

namespace EMCLDesktop.Tests;

public class CustomObjectTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "emcl-custom-tests-" + Guid.NewGuid().ToString("N"));
    private string ProfilePath => Path.Combine(directory, "custom.json");
    private MainViewModel CreateViewModel() => new([], new CustomObjectProfile(ProfilePath))
    {
        Host = "localhost", TcpPort = "4059"
    };
    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }

    [Fact]
    public async Task KnownClass_CanBeAddedAndSurvivesConfigurationRoundTrip()
    {
        await using var source = CreateViewModel();
        source.CustomObis = "0.128.5.0.0.255";
        source.CustomClassId = "1";
        source.CustomClassVersion = "0";
        source.AddCustomObjectCommand.Execute(null);
        var added = Assert.Single(source.Objects);
        Assert.True(added.IsCustom);
        Assert.Contains(added.Attributes, attribute => attribute.Index == 2);

        await using var json = new MemoryStream();
        await source.SaveConfigurationAsync(json);
        using (var snapshot = JsonDocument.Parse(json.ToArray()))
            Assert.Empty(snapshot.RootElement.GetProperty("catalog").GetProperty("objects").EnumerateArray());
        json.Position = 0;
        await using var restored = CreateViewModel();
        await restored.LoadConfigurationAsync(json);
        var loaded = Assert.Single(restored.Objects);
        Assert.True(loaded.IsCustom);
        Assert.Equal(added.Obis, loaded.Obis);
    }

    [Fact]
    public async Task UnknownClass_UsesSpecifiedAttributes_AndRejectsDuplicate()
    {
        await using var vm = CreateViewModel();
        vm.CustomObis = "1.2.3.4.5.6";
        vm.CustomClassId = "65535";
        vm.CustomAttributeCount = "3";
        vm.AddCustomObjectCommand.Execute(null);
        Assert.Equal(new sbyte[] { 1, 2, 3 }, Assert.Single(vm.Objects).Attributes.Select(a => a.Index));
        vm.AddCustomObjectCommand.Execute(null);
        Assert.Single(vm.Objects);
        Assert.NotEmpty(vm.CustomObjectError);
    }

    [Fact]
    public async Task ReplacingMeterTree_PreservesProfileAndRestoresObjectAfterCollision()
    {
        await using var vm = CreateViewModel();
        vm.CustomObis = "1.2.3.4.5.6";
        vm.CustomClassId = "1";
        vm.AddCustomObjectCommand.Execute(null);
        const string reported = """
            { "catalog": { "objects": [{ "obis": "1.2.3.4.5.6", "classId": 1, "classVersion": 0,
              "attributes": [], "methods": [] }] } }
            """;
        await using (var tree = new MemoryStream(Encoding.UTF8.GetBytes(reported)))
            Assert.True(await vm.LoadConfigurationAsync(tree), vm.Status);
        Assert.False(Assert.Single(vm.Objects).IsCustom);
        await using (var empty = new MemoryStream(Encoding.UTF8.GetBytes("{\"catalog\":{\"objects\":[]}}")))
            Assert.True(await vm.LoadConfigurationAsync(empty), vm.Status);
        Assert.True(Assert.Single(vm.Objects).IsCustom);
        await using var reopened = CreateViewModel();
        Assert.True(Assert.Single(reopened.Objects).IsCustom);
    }

    [Fact]
    public async Task AddingToProfile_UpdatesOtherOpenSessions()
    {
        var profile = new CustomObjectProfile(ProfilePath);
        await using var first = new MainViewModel([], profile);
        await using var second = new MainViewModel([], profile);
        first.CustomObis = "1.2.3.4.5.6";
        first.AddCustomObjectCommand.Execute(null);
        Assert.Equal(Assert.Single(first.Objects).Obis, Assert.Single(second.Objects).Obis);
    }

    [Theory]
    [InlineData("invalid", "1", "0", "2")]
    [InlineData("1.2.3.4.5.6", "0", "0", "2")]
    [InlineData("1.2.3.4.5.6", "65535", "0", "128")]
    public async Task InvalidInput_DoesNotAddObject(string obis, string classId, string version, string count)
    {
        await using var vm = CreateViewModel();
        vm.CustomObis = obis; vm.CustomClassId = classId; vm.CustomClassVersion = version; vm.CustomAttributeCount = count;
        vm.AddCustomObjectCommand.Execute(null);
        Assert.Empty(vm.Objects);
        Assert.NotEmpty(vm.CustomObjectError);
    }
}
