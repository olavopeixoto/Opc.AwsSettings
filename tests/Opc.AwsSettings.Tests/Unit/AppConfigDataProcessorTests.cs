using System.Text;
using Amazon.Extensions.NETCore.Setup;
using Opc.AwsSettings.SystemsManager.AppConfig.AppConfigData;

namespace Opc.AwsSettings.Tests.Unit;

public class AppConfigDataProcessorTests
{
    /// <summary>
    ///     Replaces the AppConfigData calls with a queue of responses; null means "no change since last poll"
    /// </summary>
    private sealed class FakeProcessor(params string?[] responses) : AppConfigDataProcessor(NewSource())
    {
        private readonly Queue<string?> _responses = new(responses);

        protected override ValueTask<Stream?> FetchConfigurationAsync(CancellationToken cancellationToken)
        {
            var next = _responses.Dequeue();
            return ValueTask.FromResult<Stream?>(next is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(next)));
        }
    }

    private static AppConfigDataSource NewSource() => new()
    {
        ApplicationIdentifier = "app",
        EnvironmentIdentifier = "Production",
        ConfigurationProfileIdentifier = "profile",
        AwsOptions = new AWSOptions()
    };

    [Fact]
    public async Task Freeform_json_is_flattened_with_title_cased_keys()
    {
        var data = await new FakeProcessor("""
            {
              "connectionStrings": { "default": "Server=db" },
              "Retries": 3,
              "hosts": ["a", "b"],
              "nested object": { "inner key": true }
            }
            """).GetDataAsync();

        Assert.Equal("Server=db", data["ConnectionStrings:Default"]);
        Assert.Equal("3", data["Retries"]);
        Assert.Equal("a", data["Hosts:0"]);
        Assert.Equal("b", data["Hosts:1"]);
        Assert.Equal("True", data["Nested Object:Inner Key"]);
    }

    [Fact]
    public async Task Feature_flags_are_mapped_to_the_FeatureManagement_section()
    {
        // Shape returned by GetLatestConfiguration for an AWS.AppConfig.FeatureFlags profile
        var data = await new FakeProcessor("""
            {
              "newCheckout": { "enabled": true },
              "darkMode": { "enabled": false, "colour": "black" }
            }
            """).GetDataAsync();

        Assert.Equal("True", data["FeatureManagement:NewCheckout"]);
        Assert.Equal("False", data["FeatureManagement:DarkMode"]);

        // The original keys stay available too, including flag attributes
        Assert.Equal("True", data["NewCheckout:Enabled"]);
        Assert.Equal("False", data["DarkMode:Enabled"]);
        Assert.Equal("black", data["DarkMode:Colour"]);
    }

    [Fact]
    public async Task Nested_enabled_keys_are_not_treated_as_feature_flags()
    {
        var data = await new FakeProcessor("""{ "a": { "b": { "enabled": true } } }""").GetDataAsync();

        Assert.DoesNotContain(data.Keys, k => k.StartsWith("FeatureManagement"));
        Assert.Equal("True", data["A:B:Enabled"]);
    }

    [Fact]
    public async Task Unchanged_configuration_returns_the_last_loaded_values()
    {
        var processor = new FakeProcessor("""{ "key": "v1" }""", null);

        var first = await processor.GetDataAsync();
        var second = await processor.GetDataAsync();

        Assert.Equal("v1", first["Key"]);
        Assert.Same(first, second);
    }

    [Fact]
    public async Task Changed_configuration_replaces_the_previous_values()
    {
        var processor = new FakeProcessor("""{ "key": "v1", "old": "x" }""", """{ "key": "v2" }""");

        await processor.GetDataAsync();
        var data = await processor.GetDataAsync();

        Assert.Equal("v2", data["Key"]);
        Assert.False(data.ContainsKey("Old"));
    }

    [Fact]
    public async Task Empty_document_keeps_the_previous_values()
    {
        var processor = new FakeProcessor("""{ "key": "v1" }""", "{}");

        await processor.GetDataAsync();
        var data = await processor.GetDataAsync();

        Assert.Equal("v1", data["Key"]);
    }

    [Fact]
    public async Task First_poll_without_content_returns_empty()
    {
        Assert.Empty(await new FakeProcessor([null]).GetDataAsync());
    }

    [Theory]
    [InlineData(nameof(AppConfigDataSource.ApplicationIdentifier))]
    [InlineData(nameof(AppConfigDataSource.EnvironmentIdentifier))]
    [InlineData(nameof(AppConfigDataSource.ConfigurationProfileIdentifier))]
    [InlineData(nameof(AppConfigDataSource.AwsOptions))]
    public void Missing_required_source_property_throws(string property)
    {
        var source = NewSource();
        typeof(AppConfigDataSource).GetProperty(property)!.SetValue(source, null);

        var ex = Assert.Throws<ArgumentNullException>(() => new AppConfigDataProcessor(source));
        Assert.Contains(property, ex.ParamName);
    }
}
