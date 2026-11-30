using Amazon.Extensions.Configuration.SystemsManager;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Opc.AwsSettings.Tests.Unit;

/// <summary>
///     Call patterns used by the Whitespace services that depend on this package, run offline: AppConfig goes through
///     the Lambda extension (faked) and anything else points at a closed local port so nothing reaches real AWS.
/// </summary>
[Collection(nameof(ProcessEnvironmentCollection))]
public sealed class ConsumerScenarioTests : IDisposable
{
    private readonly FakeAppConfigLambdaExtension _extension = new();
    private readonly EnvironmentVariableScope _environment = new();

    public ConsumerScenarioTests()
    {
        _environment
            // Never reach real AWS from unit tests, even with credentials on the machine
            .Set("AWS_ENDPOINT_URL", "http://127.0.0.1:1")
            .Set("AWS_ACCESS_KEY_ID", "test")
            .Set("AWS_SECRET_ACCESS_KEY", "test")
            .Set("AWS_SESSION_TOKEN", null)
            .Set("AWS_PROFILE", null)
            .Set("AWS_REGION", "eu-west-2")
            .Set("AWS_EC2_METADATA_DISABLED", "true")
            .Set("AWS_MAX_ATTEMPTS", "1");
    }

    public void Dispose()
    {
        _environment.Dispose();
        _extension.Dispose();
    }

    private static readonly Dictionary<string, string?> MainSettingsProfile = new()
    {
        ["AwsSettings:AppConfig:ApplicationIdentifier"] = "Company Data API",
        ["AwsSettings:AppConfig:UseLambdaCacheLayer"] = "true",
        ["AwsSettings:AppConfig:ConfigurationProfiles:0:Identifier"] = "MainSettings",
        ["AwsSettings:AppConfig:ConfigurationProfiles:0:Optional"] = "true"
    };

    [Fact]
    public void WebApplication_Host_AddAwsSettings_values_are_readable_before_Build()
    {
        // CompanyDataAPI, JobDataAPI, HWRC Portal Api, JobProgressApi: builder.Host.AddAwsSettings(logger), then
        // builder.Configuration / GetSettings<T>() before builder.Build()
        _extension.Serve("Company Data API", "Staging", "MainSettings",
            """{"ElasticSearchSettings":{"Uri":"https://es","Index":"hwrc"},"JWT":{"Issuer":"me"}}""");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Staging" });
        builder.Configuration.AddInMemoryCollection(MainSettingsProfile);

        builder.Host.AddAwsSettings(NullLogger.Instance);

        Assert.Equal("https://es", builder.Configuration.GetSettings<ElasticSearchSettings>()!.Uri);
        Assert.Equal("me", builder.Configuration["JWT:Issuer"]);

        using var app = builder.Build();
        Assert.Equal("hwrc", app.Configuration["ElasticSearchSettings:Index"]);
    }

    [Fact]
    public void WebApplication_slim_builder_works_the_same()
    {
        // JobDataAPI main, AttachmentService: WebApplication.CreateSlimBuilder
        _extension.Serve("Company Data API", "Production", "MainSettings", """{"BatchOptions":{"Size":10}}""");

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(MainSettingsProfile);
        builder.Host.AddAwsSettings(NullLogger.Instance);

        using var app = builder.Build();
        Assert.Equal("10", app.Configuration["BatchOptions:Size"]);
    }

    [Fact]
    public void Configuration_sources_added_after_AddAwsSettings_override_aws_values()
    {
        // Notifications Processor and JobProgressApi re-add environment variables after AWS so they win
        _extension.Serve("Company Data API", "Production", "MainSettings", """{"Feature":{"Mode":"aws"}}""");
        _environment.Set("Feature__Mode", "env");

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = "Production", DisableDefaults = true
        });
        builder.Configuration.AddInMemoryCollection(MainSettingsProfile);

        builder.Configuration
            .AddAwsSettings(builder.Environment.EnvironmentName, NullLogger.Instance)
            .AddEnvironmentVariables();

        Assert.Equal("env", builder.Configuration["Feature:Mode"]);
    }

    [Fact]
    public void Aws_values_override_sources_added_before()
    {
        // Lambdas: JSON, then environment variables, then AddAwsSettings last
        _extension.Serve("Company Data API", "Production", "MainSettings", """{"Feature":{"Mode":"aws"}}""");
        _environment.Set("Feature__Mode", "env");

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(MainSettingsProfile)
            .AddEnvironmentVariables()
            .AddAwsSettings("Production", NullLogger.Instance)
            .Build();

        Assert.Equal("aws", configuration["Feature:Mode"]);
    }

    [Fact]
    public void AwsSettings_can_come_from_environment_variables()
    {
        // Lambdas configured by CDK: AwsSettings__AppConfig__..., environment from DOTNET_ENVIRONMENT
        _extension.Serve("Route Optimisation", "UAT", "BeNomadReport",
            """{"BeNomadReportEmail":{"To":["a@x.com","b@x.com"],"Tariff":1.25}}""");
        _environment
            .Set("ASPNETCORE_ENVIRONMENT", null)
            .Set("DOTNET_ENVIRONMENT", "UAT")
            .Set("AwsSettings__AppConfig__ApplicationIdentifier", "Route Optimisation")
            .Set("AwsSettings__AppConfig__ConfigurationProfiles__0__Identifier", "BeNomadReport")
            .Set("AwsSettings__AppConfig__UseLambdaCacheLayer", "true");

        // BeNomadReport calls AddAwsSettings(null), which binds to the logger overload
        var configuration = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddAwsSettings(null)
            .Build();

        Assert.Equal(["a@x.com", "b@x.com"], configuration.GetSection("BeNomadReportEmail:To").Get<string[]>()!);
        Assert.Equal(1.25m, configuration.GetValue<decimal>("BeNomadReportEmail:Tariff"));
    }

    [Fact]
    public void Optional_profile_that_cannot_load_does_not_fail_the_build()
    {
        // Notifications Sender unit tests: ApplicationIdentifier left empty, tenant profile, Optional, no AWS reachable
        _environment
            .Set("AwsSettings__AppConfig__ConfigurationProfiles__0__Identifier", "BAN_MUN_TEST")
            .Set("AwsSettings__AppConfig__ConfigurationProfiles__0__Optional", "true")
            .Set("Granicus__ApiKeys__0__Data__status", "x");

        var configuration = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddAwsSettings(NullLogger.Instance)
            .Build();

        configuration.WaitForSystemsManagerReloadToComplete(TimeSpan.FromSeconds(5));
        Assert.Equal("x", configuration["Granicus:ApiKeys:0:Data:status"]);
    }

    [Fact]
    public void Required_profile_that_cannot_load_fails_the_build()
    {
        _environment
            .Set("AwsSettings__AppConfig__ApplicationIdentifier", "app")
            .Set("AwsSettings__AppConfig__ConfigurationProfiles__0__Identifier", "profile");

        Assert.ThrowsAny<Exception>(() => new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddAwsSettings("Production")
            .Build());
    }

    [Fact]
    public void Optional_parameter_store_key_that_cannot_load_does_not_fail_the_build()
    {
        // Notifications Processor docker-compose: Keys__0__Optional defaults to true
        _environment
            .Set("AwsSettings__ParameterStore__Keys__0__Path", "/aws/reference/secretsmanager/svc/tenant")
            .Set("AwsSettings__ParameterStore__Keys__0__Alias", "ProcessorSettings")
            .Set("AwsSettings__ParameterStore__Keys__0__Optional", "true");

        var configuration = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddAwsSettings("Production")
            .Build();

        Assert.Null(configuration["ProcessorSettings:ConnectionString"]);
    }

    [Fact]
    public void Empty_ReloadAfter_means_no_reload()
    {
        // docker-compose passes AwsSettings__ReloadAfter=${AwsSettings__ReloadAfter}, which can be empty
        var configuration = TestJson.Builder("""
            { "AwsSettings": { "ReloadAfter": "", "ParameterStore": { "Keys": [ { "Path": "/x", "Optional": true } ] } } }
            """);

        Assert.Null(configuration.Build().GetSettings<Settings.AwsSettings>()!.ReloadAfter);

        var source = configuration.AddAwsSettings("Production").Sources.OfType<SystemsManagerConfigurationSource>().Single();
        Assert.Null(source.ReloadAfter);
    }

    [Fact]
    public void Rebuilding_per_invocation_picks_up_the_new_tenant_profile()
    {
        // Notifications Sender rebuilds configuration per SQS message after changing the profile env var
        _extension.Serve("Whitespace Notifications", "Production", "TENANT_A", """{"Webhook":{"Url":"https://a"}}""");
        _extension.Serve("Whitespace Notifications", "Production", "TENANT_B", """{"Webhook":{"Url":"https://b"}}""");
        _environment
            .Set("ASPNETCORE_ENVIRONMENT", null)
            .Set("DOTNET_ENVIRONMENT", "Production")
            .Set("AwsSettings__AppConfig__ApplicationIdentifier", "Whitespace Notifications")
            .Set("AwsSettings__AppConfig__UseLambdaCacheLayer", "true")
            .Set("AwsSettings__AppConfig__ConfigurationProfiles__0__Optional", "true");

        string? UrlFor(string tenant)
        {
            _environment.Set("AwsSettings__AppConfig__ConfigurationProfiles__0__Identifier", tenant);
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().AddAwsSettings(NullLogger.Instance).Build();
            configuration.WaitForSystemsManagerReloadToComplete(TimeSpan.FromSeconds(5));
            Assert.True(configuration.GetSection("Webhook").Exists());
            return configuration["Webhook:Url"];
        }

        Assert.Equal("https://a", UrlFor("TENANT_A"));
        Assert.Equal("https://b", UrlFor("TENANT_B"));
    }

    [Fact]
    public void No_AwsSettings_section_makes_no_aws_calls()
    {
        // PurgeS3Resources, AttachmentService tests
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AwsCustomOptions:BucketName"] = "b" });

        builder.AddAwsSettings();

        Assert.Equal("b", builder.Configuration["AwsCustomOptions:BucketName"]);
        Assert.Empty(_extension.RequestedPaths);
    }

    private sealed record ElasticSearchSettings(string Uri, string Index);
}
