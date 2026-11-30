using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Opc.AwsSettings.Tests.Unit;

namespace Opc.AwsSettings.Tests.EndToEnd;

[Trait("Category", "E2E")]
[Collection(nameof(EmulatorCollection))]
public sealed class AppConfigEndToEndTests(EmulatorFixture aws)
{
    [Fact]
    public async Task Freeform_profile_is_loaded_by_application_environment_and_profile_names()
    {
        // Application names with spaces, as in "Whitespace Notifications" / "Route Optimisation"
        aws.RequireEmulator();
        var application = $"{aws.RunId} Company Data API";
        var (applicationId, environmentId) = await aws.CreateAppConfigApplicationAsync(application, "Staging");
        var profileId = await aws.CreateProfileAsync(applicationId, "MainSettings");
        await aws.DeployAsync(applicationId, environmentId, profileId, """
            {
              "DataManagerAPI": { "BaseUrl": "https://dm", "Timeout": "00:00:30" },
              "BeNomadReportEmail": { "To": [ "a@x.com", "b@x.com" ], "Tariff": 1.25 },
              "Granicus": { "ApiKeys": [ { "Data": { "status": "s" }, "StripPrefix": true } ] }
            }
            """);

        var configuration = TestJson.BuildAwsSettings($$"""
            { "AppConfig": { "ApplicationIdentifier": "{{application}}", "ConfigurationProfiles": [ { "Identifier": "MainSettings" } ] } }
            """, "Staging");

        Assert.Equal("https://dm", configuration["DataManagerAPI:BaseUrl"]);
        Assert.Equal(TimeSpan.FromSeconds(30), configuration.GetValue<TimeSpan>("DataManagerAPI:Timeout"));
        Assert.Equal(["a@x.com", "b@x.com"], configuration.GetSection("BeNomadReportEmail:To").Get<string[]>()!);
        Assert.Equal(1.25m, configuration.GetValue<decimal>("BeNomadReportEmail:Tariff"));
        Assert.Equal("s", configuration["Granicus:ApiKeys:0:Data:status"]);
        Assert.True(configuration.GetValue<bool>("Granicus:ApiKeys:0:StripPrefix"));
    }

    [Fact]
    public async Task Feature_flag_profile_feeds_FeatureManagement()
    {
        aws.RequireEmulator();
        var application = $"{aws.RunId}-flags";
        var (applicationId, environmentId) = await aws.CreateAppConfigApplicationAsync(application, "Production");
        var profileId = await aws.CreateProfileAsync(applicationId, "flags", featureFlags: true);
        await aws.DeployAsync(applicationId, environmentId, profileId, """
            {
              "version": "1",
              "flags": { "enableSettingsEndpoint": { "name": "enableSettingsEndpoint" }, "legacy": { "name": "legacy" } },
              "values": { "enableSettingsEndpoint": { "enabled": true }, "legacy": { "enabled": false } }
            }
            """);

        var configuration = TestJson.BuildAwsSettings($$"""
            { "AppConfig": { "ApplicationIdentifier": "{{application}}", "ConfigurationProfiles": [ { "Identifier": "flags" } ] } }
            """, "Production");

        Assert.True(configuration.GetValue<bool>("FeatureManagement:EnableSettingsEndpoint"));
        Assert.False(configuration.GetValue<bool>("FeatureManagement:Legacy"));
    }

    [Fact]
    public async Task Missing_optional_profile_is_ignored_and_required_one_fails()
    {
        aws.RequireEmulator();
        var application = $"{aws.RunId}-optional";
        var (applicationId, environmentId) = await aws.CreateAppConfigApplicationAsync(application, "Production");
        var profileId = await aws.CreateProfileAsync(applicationId, "present");
        await aws.DeployAsync(applicationId, environmentId, profileId, """{"Key":"value"}""");

        var configuration = TestJson.BuildAwsSettings($$"""
            {
              "AppConfig": {
                "ApplicationIdentifier": "{{application}}",
                "ConfigurationProfiles": [ { "Identifier": "Invalid", "Optional": true }, { "Identifier": "present" } ]
              }
            }
            """, "Production");
        Assert.Equal("value", configuration["Key"]);

        Assert.ThrowsAny<Exception>(() => TestJson.BuildAwsSettings($$"""
            { "AppConfig": { "ApplicationIdentifier": "{{application}}", "ConfigurationProfiles": [ { "Identifier": "Invalid" } ] } }
            """, "Production"));
    }

    [Fact]
    public async Task AppConfig_can_supply_the_rest_of_AwsSettings()
    {
        // AppConfig loads first, then AwsSettings is read again so AppConfig can point at Parameter Store and secrets
        aws.RequireEmulator();
        var application = $"{aws.RunId}-chained";
        var secretName = $"{aws.RunId}/chained/db";
        await aws.CreateSecretAsync(secretName, """{"ConnectionString":"Server=chained"}""");
        var (applicationId, environmentId) = await aws.CreateAppConfigApplicationAsync(application, "Production");
        var profileId = await aws.CreateProfileAsync(applicationId, "settings");
        await aws.DeployAsync(applicationId, environmentId, profileId, $$"""
            {
              "AwsSettings": {
                "ParameterStore": {
                  "Keys": [ { "Path": "/aws/reference/secretsmanager/{{secretName}}", "Alias": "SqlServerDbConnectionOptions" } ]
                }
              }
            }
            """);

        var configuration = TestJson.BuildAwsSettings($$"""
            { "AppConfig": { "ApplicationIdentifier": "{{application}}", "ConfigurationProfiles": [ { "Identifier": "settings" } ] } }
            """, "Production");

        Assert.Equal("Server=chained", configuration["SqlServerDbConnectionOptions:ConnectionString"]);
    }

    [Fact]
    public async Task ReloadAfter_picks_up_a_new_deployment()
    {
        aws.RequireEmulator();
        var application = $"{aws.RunId}-reload";
        var (applicationId, environmentId) = await aws.CreateAppConfigApplicationAsync(application, "Production");
        var profileId = await aws.CreateProfileAsync(applicationId, "settings");
        await aws.DeployAsync(applicationId, environmentId, profileId, """{"Webhook":{"Url":"https://v1"}}""");

        var configuration = TestJson.BuildAwsSettings($$"""
            {
              "ReloadAfter": "00:00:01",
              "AppConfig": { "ApplicationIdentifier": "{{application}}", "ConfigurationProfiles": [ { "Identifier": "settings" } ] }
            }
            """, "Production");
        Assert.Equal("https://v1", configuration["Webhook:Url"]);

        var reloaded = ChangeTokens.NextChange(configuration.GetReloadToken());
        await aws.DeployAsync(applicationId, environmentId, profileId, """{"Webhook":{"Url":"https://v2"}}""");

        await reloaded.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal("https://v2", configuration["Webhook:Url"]);
    }

    [Fact]
    public async Task Web_application_gets_app_config_and_aliased_secret_with_options_monitor()
    {
        // Shape of HWRC Portal Api / Notifications Processor: AppConfig MainSettings + aliased JSON secret
        aws.RequireEmulator();
        var application = $"{aws.RunId}-web";
        var secretName = $"{aws.RunId}/web/processor";
        await aws.CreateSecretAsync(secretName, """{"ConnectionString":"Server=web"}""");
        var (applicationId, environmentId) = await aws.CreateAppConfigApplicationAsync(application, "Development");
        var profileId = await aws.CreateProfileAsync(applicationId, "MainSettings");
        await aws.DeployAsync(applicationId, environmentId, profileId,
            """{"ElasticSearchSettings":{"Uri":"https://es","Index":"hwrc"}}""");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Configuration.AddInMemoryCollection(TestJson.Flatten($$"""
            {
              "AwsSettings": {
                "AppConfig": { "ApplicationIdentifier": "{{application}}", "ConfigurationProfiles": [ { "Identifier": "MainSettings" } ] },
                "ParameterStore": { "Keys": [ { "Path": "/aws/reference/secretsmanager/{{secretName}}", "Alias": "ProcessorSettings" } ] }
              }
            }
            """));
        builder.Host.AddAwsSettings();

        // Read before Build, as HWRC Portal Api does with GetSettings<ElasticSearchSettings>()
        Assert.Equal("hwrc", builder.Configuration.GetSettings<ElasticSearchSettings>()!.Index);

        builder.Services.Configure<ProcessorSettings>(builder.Configuration.GetSection(nameof(ProcessorSettings)));
        await using var app = builder.Build();

        Assert.Equal("Server=web", app.Services.GetRequiredService<IOptionsMonitor<ProcessorSettings>>().CurrentValue.ConnectionString);
        Assert.Equal("https://es", app.Configuration["ElasticSearchSettings:Uri"]);
    }

    private sealed record ElasticSearchSettings(string Uri, string Index);

    private sealed class ProcessorSettings
    {
        public string? ConnectionString { get; set; }
    }
}
