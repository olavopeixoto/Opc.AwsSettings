using System.Text;
using Amazon.Extensions.Configuration.SystemsManager;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Opc.AwsSettings.Tests.Unit;

/// <summary>
///     AppConfig through the AWS AppConfig Lambda extension (UseLambdaCacheLayer = true), with the extension faked locally
/// </summary>
[Collection(nameof(ProcessEnvironmentCollection))]
public sealed class LambdaCacheLayerTests : IDisposable
{
    private readonly FakeAppConfigLambdaExtension _extension = new();

    public void Dispose()
    {
        _extension.Dispose();
    }

    private static IConfigurationRoot Build(string environment, params (string Identifier, bool Optional)[] profiles)
    {
        var settings = new Dictionary<string, string?>
        {
            ["AwsSettings:AppConfig:ApplicationIdentifier"] = "my-app",
            ["AwsSettings:AppConfig:UseLambdaCacheLayer"] = "true"
        };
        for (var i = 0; i < profiles.Length; i++)
        {
            settings[$"AwsSettings:AppConfig:ConfigurationProfiles:{i}:Identifier"] = profiles[i].Identifier;
            settings[$"AwsSettings:AppConfig:ConfigurationProfiles:{i}:Optional"] = profiles[i].Optional.ToString();
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .AddAwsSettings(environment)
            .Build();
    }

    [Fact]
    public void Freeform_profile_is_loaded_from_the_extension()
    {
        _extension.Responses["/applications/my-app/environments/Production/configurations/settings"] =
            ("application/json", """{"Database":{"connectionString":"Server=db"}}""");

        var configuration = Build("Production", ("settings", false));

        Assert.Equal("Server=db", configuration["Database:ConnectionString"]);
    }

    [Fact]
    public void Keys_can_be_read_in_any_case()
    {
        _extension.Responses["/applications/my-app/environments/Production/configurations/settings"] =
            ("application/json", """{"Granicus":{"ApiKeys":[{"Data":{"status":"s"}}]}}""");

        var configuration = Build("Production", ("settings", false));

        Assert.Equal("s", configuration["granicus:apikeys:0:data:status"]);
        Assert.Equal("s", configuration["Granicus:ApiKeys:0:Data:status"]);
    }

    [Fact]
    public void Dictionary_keys_are_title_cased()
    {
        // Current behavior, kept on purpose: AppConfig keys are title-cased segment by segment, so dictionaries bound
        // from AppConfig (e.g. Notifications Sender's Granicus ApiKeys[].Data) get "CaseRef" for "caseRef"
        _extension.Responses["/applications/my-app/environments/Production/configurations/settings"] =
            ("application/json", """{"Granicus":{"Data":{"status":"s","caseRef":"c"}}}""");

        var configuration = Build("Production", ("settings", false));

        var data = configuration.GetSection("Granicus:Data").Get<Dictionary<string, string>>()!;
        Assert.Equal(["CaseRef", "Status"], data.Keys.Order());
    }

    [Fact]
    public void Feature_flag_profile_is_mapped_to_FeatureManagement()
    {
        _extension.Responses["/applications/my-app/environments/Staging/configurations/flags"] =
            ("application/json", """{"newCheckout":{"enabled":true},"legacy":{"enabled":false}}""");

        var configuration = Build("Staging", ("flags", false));

        Assert.True(configuration.GetValue<bool>("FeatureManagement:NewCheckout"));
        Assert.False(configuration.GetValue<bool>("FeatureManagement:Legacy"));
    }

    [Fact]
    public void Identifiers_are_url_encoded()
    {
        _extension.Responses["/applications/my-app/environments/Dev+Env/configurations/a%2fb"] =
            ("application/json", """{"key":"value"}""");

        var configuration = Build("Dev Env", ("a/b", false));

        Assert.Equal("value", configuration["Key"]);
    }

    [Fact]
    public void Multiple_profiles_are_merged_with_later_profiles_winning()
    {
        _extension.Responses["/applications/my-app/environments/Production/configurations/base"] =
            ("application/json", """{"a":"base","b":"base"}""");
        _extension.Responses["/applications/my-app/environments/Production/configurations/override"] =
            ("application/json", """{"b":"override"}""");

        var configuration = Build("Production", ("base", false), ("override", false));

        Assert.Equal("base", configuration["A"]);
        Assert.Equal("override", configuration["B"]);
    }

    [Fact]
    public void Missing_required_profile_fails_the_build()
    {
        Assert.ThrowsAny<Exception>(() => Build("Production", ("missing", false)));
    }

    [Fact]
    public void Missing_optional_profile_is_ignored()
    {
        _extension.Responses["/applications/my-app/environments/Production/configurations/present"] =
            ("application/json", """{"key":"value"}""");

        var configuration = Build("Production", ("missing", true), ("present", false));

        Assert.Equal("value", configuration["Key"]);
    }

    [Fact]
    public void Non_json_profiles_are_rejected()
    {
        _extension.Responses["/applications/my-app/environments/Production/configurations/yaml"] =
            ("application/x-yaml", "key: value");

        Assert.ThrowsAny<Exception>(() => Build("Production", ("yaml", false)));
    }

    private const string LambdaAppConfigJson = """
        {
          "AwsSettings": {
            "AppConfig": {
              "ApplicationIdentifier": "my-app",
              "UseLambdaCacheLayer": true,
              "ConfigurationProfiles": [ { "Identifier": "settings" } ]
            }
          }
        }
        """;

    [Fact]
    public void Host_application_builder_uses_its_environment_name()
    {
        _extension.Responses["/applications/my-app/environments/QA/configurations/settings"] =
            ("application/json", """{"key":"from-qa"}""");

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = "QA",
            DisableDefaults = true
        });
        builder.Configuration.AddInMemoryCollection(TestJson.Flatten(LambdaAppConfigJson));

        builder.AddAwsSettings();

        Assert.Equal("from-qa", builder.Configuration["Key"]);
        using var host = builder.Build();
        Assert.Equal("from-qa", host.Services.GetRequiredService<IConfiguration>()["Key"]);
    }

    [Fact]
    public void Configuration_manager_keeps_working_after_AddAwsSettings()
    {
        // WebApplication.CreateBuilder / Host.CreateApplicationBuilder expose a ConfigurationManager, whose
        // IConfigurationBuilder.Build() returns the live configuration itself
        _extension.Responses["/applications/my-app/environments/QA/configurations/settings"] =
            ("application/json", """{"key":"from-qa"}""");

        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Local"] = "1" });
        configuration.AddInMemoryCollection(TestJson.Flatten(LambdaAppConfigJson));

        configuration.AddAwsSettings("QA");
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["After"] = "2" });

        Assert.Equal("1", configuration["Local"]);
        Assert.Equal("from-qa", configuration["Key"]);
        Assert.Equal("2", configuration["After"]);
    }

    [Fact]
    public void Generic_host_builder_uses_its_environment_name()
    {
        _extension.Responses["/applications/my-app/environments/UAT/configurations/settings"] =
            ("application/json", """{"key":"from-uat"}""");

        using var host = new HostBuilder()
            .UseEnvironment("UAT")
            .ConfigureAppConfiguration(c =>
                c.AddInMemoryCollection(TestJson.Flatten(LambdaAppConfigJson)))
            .AddAwsSettings()
            .Build();

        Assert.Equal("from-uat", host.Services.GetRequiredService<IConfiguration>()["Key"]);
    }

    [Fact]
    public void Settings_loaded_from_app_config_can_add_more_sources()
    {
        // AppConfig is loaded first so it can carry the rest of the AwsSettings section
        _extension.Responses["/applications/my-app/environments/Production/configurations/settings"] =
            ("application/json", """{"AwsSettings":{"ParameterStore":{"Paths":["/from-app-config"]}}}""");

        var builder = TestJson.Builder(LambdaAppConfigJson);
        builder.AddAwsSettings("Production");

        var parameterStore = Assert.Single(builder.Sources.OfType<SystemsManagerConfigurationSource>());
        Assert.Equal("/from-app-config", parameterStore.Path);
    }

    [Fact]
    public void Default_port_is_2772_when_the_variable_is_not_set()
    {
        using var _ = new EnvironmentVariableScope().Set("AWS_APPCONFIG_EXTENSION_HTTP_PORT", null);

        // Nothing listens on 2772 in the test environment, so the optional profile load fails and is ignored
        var configuration = Build("Production", ("settings", true));

        Assert.Empty(_extension.RequestedPaths);
        Assert.Null(configuration["Key"]);
    }
}
