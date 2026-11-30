using Amazon.Extensions.Configuration.SystemsManager;
using Microsoft.Extensions.Configuration;
using Opc.AwsSettings.SecretsManager;
using Opc.AwsSettings.Settings;
using Opc.AwsSettings.SystemsManager.AppConfig.AppConfigData;

namespace Opc.AwsSettings.Tests.Unit;

/// <summary>
///     Which configuration sources AddAwsSettings registers for a given "AwsSettings" section. Nothing here calls AWS:
///     sources only reach AWS when the final configuration is built.
/// </summary>
[Collection(nameof(ProcessEnvironmentCollection))]
public class ConfigurationExtensionsTests
{
    private static List<IConfigurationSource> AddedSources(IConfigurationBuilder builder, Action<IConfigurationBuilder> add)
    {
        var before = builder.Sources.Count;
        add(builder);
        return builder.Sources.Skip(before).ToList();
    }

    [Fact]
    public void Without_an_AwsSettings_section_nothing_is_added()
    {
        var builder = TestJson.Builder("""{ "Other": 1 }""");

        Assert.Empty(AddedSources(builder, b => b.AddAwsSettings("Production")));
    }

    [Fact]
    public void Empty_AwsSettings_section_adds_nothing()
    {
        var builder = TestJson.Builder("""{ "AwsSettings": { "ReloadAfter": "00:05:00" } }""");

        Assert.Empty(AddedSources(builder, b => b.AddAwsSettings("Production")));
    }

    [Fact]
    public void Each_parameter_store_path_and_key_gets_its_own_source()
    {
        var builder = TestJson.Builder("""
            {
              "AwsSettings": {
                "ReloadAfter": "00:05:00",
                "ParameterStore": {
                  "Paths": [ "/myservice", "/shared" ],
                  "Keys": [
                    { "Path": "/aws/reference/secretsmanager/db", "Alias": "Database", "Optional": true }
                  ]
                }
              }
            }
            """);

        var sources = AddedSources(builder, b => b.AddAwsSettings("Production"))
            .Cast<SystemsManagerConfigurationSource>().ToList();

        Assert.Equal(["/aws/reference/secretsmanager/db", "/myservice", "/shared"], sources.Select(s => s.Path));
        Assert.All(sources, s =>
        {
            Assert.Equal(TimeSpan.FromMinutes(5), s.ReloadAfter);
            // Optional is handled by OnLoadException so the error can be logged first
            Assert.False(s.Optional);
            Assert.NotNull(s.OnLoadException);
            Assert.NotNull(s.AwsOptions);
        });
    }

    [Fact]
    public void A_path_also_listed_as_a_key_is_only_added_once()
    {
        var builder = TestJson.Builder("""
            {
              "AwsSettings": {
                "ParameterStore": {
                  "Paths": [ "/myservice" ],
                  "Keys": [ { "Path": "/myservice", "Optional": true } ]
                }
              }
            }
            """);

        var source = Assert.Single(AddedSources(builder, b => b.AddAwsSettings("Production")));
        Assert.Equal("/myservice", ((SystemsManagerConfigurationSource)source).Path);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Optional_key_load_errors_are_ignored_and_required_ones_are_not(bool optional, bool ignored)
    {
        var builder = TestJson.Builder($$"""
            { "AwsSettings": { "ParameterStore": { "Keys": [ { "Path": "/x", "Optional": {{optional.ToString().ToLowerInvariant()}} } ] } } }
            """);

        var source = (SystemsManagerConfigurationSource)Assert.Single(AddedSources(builder, b => b.AddAwsSettings("Production")));
        var context = new SystemsManagerExceptionContext { Exception = new Exception("boom"), Provider = null! };

        // Provider is only used for logging, which is off without a logger
        source.OnLoadException!(context);

        Assert.Equal(ignored, context.Ignore);
    }

    [Fact]
    public void Each_app_config_profile_gets_a_source_for_the_given_environment()
    {
        var builder = TestJson.Builder("""
            {
              "AwsSettings": {
                "ReloadAfter": "00:01:00",
                "AppConfig": {
                  "ApplicationIdentifier": "my-app",
                  "ConfigurationProfiles": [
                    { "Identifier": "settings" },
                    { "Identifier": "flags", "Optional": true }
                  ]
                }
              }
            }
            """);

        // AddAwsSettings would load the AppConfig sources to read settings they add, so add them directly
        var awsSettings = builder.Build().GetSettings<Settings.AwsSettings>()!;
        var sources = new ConfigurationBuilder()
            .AddAppConfig(awsSettings.AppConfig, awsSettings.ReloadAfter, "Staging")
            .Sources.Cast<AppConfigDataSource>().ToList();

        Assert.Equal(["settings", "flags"], sources.Select(s => s.ConfigurationProfileIdentifier));
        Assert.All(sources, s =>
        {
            Assert.Equal("my-app", s.ApplicationIdentifier);
            Assert.Equal("Staging", s.EnvironmentIdentifier);
            Assert.Equal(TimeSpan.FromMinutes(1), s.ReloadAfter);
            Assert.NotNull(s.AwsOptions);
        });
    }

    [Fact]
    public void App_config_profile_without_identifier_is_rejected()
    {
        var settings = new AppConfigSettings
        {
            ApplicationIdentifier = "my-app",
            ConfigurationProfiles = [new AppConfigProfileSettings { Identifier = "" }]
        };

        Assert.Throws<ArgumentNullException>(() =>
            new ConfigurationBuilder().AddAppConfig(settings, null, "Production"));
    }

    [Fact]
    public void Secrets_manager_without_prefix_or_arns_adds_nothing()
    {
        var builder = TestJson.Builder("""{ "AwsSettings": { "SecretsManager": { "LoadAll": true } } }""");

        Assert.Empty(AddedSources(builder, b => b.AddAwsSettings("Production")));
    }

    [Theory]
    [InlineData("""{ "Prefix": "myapp" }""")]
    [InlineData("""{ "AcceptedSecretArns": [ "arn:aws:secretsmanager:us-east-1:123456789012:secret:db" ] }""")]
    public void Secrets_manager_with_prefix_or_arns_adds_one_source(string secretsManager)
    {
        var builder = TestJson.Builder($$"""{ "AwsSettings": { "SecretsManager": {{secretsManager}} } }""");

        var source = Assert.Single(AddedSources(builder, b => b.AddAwsSettings("Production")));
        Assert.IsType<SecretsManagerConfigurationSource>(source);
    }

    [Fact]
    public void Sources_are_added_in_app_config_parameter_store_secrets_manager_order()
    {
        var builder = TestJson.Builder("""
            {
              "AwsSettings": {
                "AppConfig": { "ApplicationIdentifier": "app", "ConfigurationProfiles": [] },
                "ParameterStore": { "Paths": [ "/svc" ] },
                "SecretsManager": { "Prefix": "svc" }
              }
            }
            """);

        var sources = AddedSources(builder, b => b.AddAwsSettings("Production"));

        Assert.Collection(sources,
            s => Assert.IsType<SystemsManagerConfigurationSource>(s),
            s => Assert.IsType<SecretsManagerConfigurationSource>(s));
    }

    [Fact]
    public void Aws_section_region_and_profile_flow_into_the_sources()
    {
        var builder = TestJson.Builder("""
            {
              "AWS": { "Region": "eu-west-2", "Profile": "my-profile" },
              "AwsSettings": { "ParameterStore": { "Paths": [ "/svc" ] } }
            }
            """);

        var source = (SystemsManagerConfigurationSource)Assert.Single(AddedSources(builder, b => b.AddAwsSettings("Production")));

        Assert.Equal("eu-west-2", source.AwsOptions.Region.SystemName);
        Assert.Equal("my-profile", source.AwsOptions.Profile);
    }

    [Theory]
    [InlineData(null, null, null, "Production")]
    [InlineData(null, "Staging", null, "Staging")]
    [InlineData(null, null, "Development", "Development")]
    [InlineData(null, "Staging", "Development", "Staging")]
    [InlineData("Explicit", "Staging", "Development", "Explicit")]
    public void Environment_comes_from_the_argument_then_ASPNETCORE_then_DOTNET_then_Production(
        string? explicitName, string? aspnetcore, string? dotnet, string expected)
    {
        using var environment = new EnvironmentVariableScope()
            .Set("ASPNETCORE_ENVIRONMENT", aspnetcore)
            .Set("DOTNET_ENVIRONMENT", dotnet);

        // Secrets Manager adds "{environment}/" as a second name prefix; read it back from the ListSecrets filter
        var builder = TestJson.Builder("""{ "AwsSettings": { "SecretsManager": { "Prefix": "/svc/" } } }""");
        var source = Assert.Single(AddedSources(builder, b => b.AddAwsSettings(explicitName)));

        var options = Assert.IsType<SecretsManagerConfigurationSource>(source).Options;
        var filter = Assert.Single(options.ListSecretsFilters());
        Assert.Equal(["svc/", $"{expected}/"], filter.Values);
    }

    [Fact]
    public void Secrets_manager_prefix_mode_strips_prefixes_and_maps_slashes_to_sections()
    {
        var builder = TestJson.Builder("""{ "AwsSettings": { "ReloadAfter": "00:02:00", "SecretsManager": { "Prefix": "myapp" } } }""");
        var options = Assert.IsType<SecretsManagerConfigurationSource>(
            Assert.Single(AddedSources(builder, b => b.AddAwsSettings("Production")))).Options;

        var entry = new Amazon.SecretsManager.Model.SecretListEntry();

        Assert.Equal("Database:Password", options.KeyGenerator(entry, "myapp/Database/Password"));
        Assert.Equal("Database:User", options.KeyGenerator(entry, "Production/Database:User"));
        Assert.Equal("other:Key", options.KeyGenerator(entry, "other/Key"));
        Assert.True(options.SecretFilter(new Amazon.SecretsManager.Model.SecretListEntry { Name = "myapp/x" }));
        Assert.True(options.SecretFilter(new Amazon.SecretsManager.Model.SecretListEntry { Name = "Production/x" }));
        Assert.False(options.SecretFilter(new Amazon.SecretsManager.Model.SecretListEntry { Name = "myapplication/x" }));
        Assert.Equal(TimeSpan.FromMinutes(2), options.PollingInterval);
    }

    [Fact]
    public void Secrets_manager_load_all_lists_every_secret_but_still_strips_prefixes()
    {
        var builder = TestJson.Builder("""{ "AwsSettings": { "SecretsManager": { "Prefix": "myapp", "LoadAll": true } } }""");
        var options = Assert.IsType<SecretsManagerConfigurationSource>(
            Assert.Single(AddedSources(builder, b => b.AddAwsSettings("Production")))).Options;

        Assert.Empty(options.ListSecretsFilters());
        Assert.True(options.SecretFilter(new Amazon.SecretsManager.Model.SecretListEntry { Name = "anything" }));
        Assert.Equal("Key", options.KeyGenerator(new Amazon.SecretsManager.Model.SecretListEntry(), "myapp/Key"));
    }

    [Fact]
    public void Secrets_manager_accepted_arns_keep_secret_names_as_keys_and_do_not_poll()
    {
        var builder = TestJson.Builder("""
            {
              "AwsSettings": {
                "ReloadAfter": "00:02:00",
                "SecretsManager": { "Prefix": "ignored", "AcceptedSecretArns": [ "arn:1", "arn:2" ] }
              }
            }
            """);
        var options = Assert.IsType<SecretsManagerConfigurationSource>(
            Assert.Single(AddedSources(builder, b => b.AddAwsSettings("Production")))).Options;

        Assert.Equal(["arn:1", "arn:2"], options.AcceptedSecretArns);
        Assert.Equal("ignored/Key", options.KeyGenerator(new Amazon.SecretsManager.Model.SecretListEntry(), "ignored/Key"));
        Assert.Null(options.PollingInterval);
    }

    [Fact]
    public void Configured_secrets_manager_options_receive_the_aws_options()
    {
        var builder = TestJson.Builder("""{ "AWS": { "Region": "ap-southeast-2" } }""");
        SecretsManagerConfigurationProviderOptions? captured = null;

        builder.AddSecretsManager(options => captured = options);

        Assert.Equal("ap-southeast-2", captured!.AwsOptions!.Region.SystemName);
    }

    [Fact]
    public void GetSettings_binds_the_section_named_after_the_type()
    {
        var configuration = TestJson.Builder("""
            {
              "AwsSettings": {
                "ReloadAfter": "00:10:00",
                "ParameterStore": { "Paths": [ "/a" ], "Keys": [ { "Path": "/b", "Alias": "B", "Optional": true } ] },
                "SecretsManager": { "LoadAll": true, "Prefix": "p", "AcceptedSecretArns": [ "arn" ], "Optional": true },
                "AppConfig": {
                  "ApplicationIdentifier": "app",
                  "UseLambdaCacheLayer": true,
                  "ConfigurationProfiles": [ { "Identifier": "c", "Optional": true } ]
                }
              }
            }
            """).Build();

        var settings = configuration.GetSettings<Settings.AwsSettings>()!;

        Assert.Equal(TimeSpan.FromMinutes(10), settings.ReloadAfter);
        Assert.Equal(["/a"], settings.ParameterStore.Paths);
        Assert.Equal(new ParameterStoreKeySettings { Path = "/b", Alias = "B", Optional = true },
            Assert.Single(settings.ParameterStore.Keys));
        Assert.True(settings.SecretsManager.LoadAll);
        Assert.Equal("p", settings.SecretsManager.Prefix);
        Assert.Equal(["arn"], settings.SecretsManager.AcceptedSecretArns!);
        Assert.Equal("app", settings.AppConfig.ApplicationIdentifier);
        Assert.True(settings.AppConfig.UseLambdaCacheLayer);
        Assert.Equal(new AppConfigProfileSettings { Identifier = "c", Optional = true },
            Assert.Single(settings.AppConfig.ConfigurationProfiles));
    }

    [Fact]
    public void GetSettings_returns_null_when_the_section_is_missing()
    {
        Assert.Null(new ConfigurationBuilder().Build().GetSettings<Settings.AwsSettings>());
    }
}
