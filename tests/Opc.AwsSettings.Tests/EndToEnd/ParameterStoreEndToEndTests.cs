using Amazon.SimpleSystemsManagement;
using Microsoft.Extensions.Configuration;
using Opc.AwsSettings.Tests.Unit;

namespace Opc.AwsSettings.Tests.EndToEnd;

[Trait("Category", "E2E")]
[Collection(nameof(EmulatorCollection))]
public sealed class ParameterStoreEndToEndTests(EmulatorFixture aws)
{
    [Fact]
    public async Task Path_loads_every_parameter_below_it_as_sections()
    {
        aws.RequireEmulator();
        await aws.PutParameterAsync(aws.Path("svc/Database/ConnectionString"), "Server=db;Database=app");
        await aws.PutParameterAsync(aws.Path("svc/Database/MaxPoolSize"), "100");
        await aws.PutParameterAsync(aws.Path("svc/Api/Hosts"), "a.example.com,b.example.com", ParameterType.StringList);
        await aws.PutParameterAsync(aws.Path("svc/Api/Credentials"), """{"User":"app","Scopes":["read","write"]}""",
            ParameterType.SecureString);
        await aws.PutParameterAsync(aws.Path("svc-other/Ignored"), "x");

        var configuration = TestJson.BuildAwsSettings($$"""{ "ParameterStore": { "Paths": [ "{{aws.Path("svc")}}" ] } }""");

        Assert.Equal("Server=db;Database=app", configuration["Database:ConnectionString"]);
        Assert.Equal(100, configuration.GetValue<int>("Database:MaxPoolSize"));
        Assert.Equal(["a.example.com", "b.example.com"], configuration.GetSection("Api:Hosts").Get<string[]>()!);
        Assert.Equal("app", configuration["Api:Credentials:User"]);
        Assert.Equal("write", configuration["Api:Credentials:Scopes:1"]);
        Assert.Null(configuration["Ignored"]);
    }

    [Fact]
    public async Task Secrets_manager_reference_key_with_alias_flattens_a_json_secret()
    {
        // Notifications Processor, HWRC, PurgeJobs/PurgeMetadata: Keys[] + /aws/reference/secretsmanager + Alias
        aws.RequireEmulator();
        var secretName = $"{aws.RunId}/hwrc/aom";
        await aws.CreateSecretAsync(secretName, """
            {"SoapEndpoint":"https://soap","SoapUsername":"u","SoapPassword":"p","ConnectionString":"Server=db"}
            """);

        var configuration = TestJson.BuildAwsSettings($$"""
            { "ParameterStore": { "Keys": [ { "Path": "/aws/reference/secretsmanager/{{secretName}}", "Alias": "AomSettings" } ] } }
            """);

        Assert.Equal("https://soap", configuration["AomSettings:SoapEndpoint"]);
        Assert.Equal("p", configuration["AomSettings:SoapPassword"]);
        Assert.Equal("Server=db", configuration.GetSection("AomSettings").Get<ConnectionOptions>()!.ConnectionString);
    }

    [Fact]
    public async Task Secrets_manager_reference_key_with_alias_maps_a_plain_text_secret()
    {
        aws.RequireEmulator();
        var secretName = $"{aws.RunId}/api-key";
        await aws.CreateSecretAsync(secretName, "abc123");

        var configuration = TestJson.BuildAwsSettings($$"""
            { "ParameterStore": { "Keys": [ { "Path": "/aws/reference/secretsmanager/{{secretName}}", "Alias": "ApiSettings:Key" } ] } }
            """);

        Assert.Equal("abc123", configuration["ApiSettings:Key"]);
    }

    [Fact]
    public async Task Several_secret_reference_keys_load_side_by_side()
    {
        // HWRC Portal Api: AomSettings + TrackingCredentials
        aws.RequireEmulator();
        await aws.CreateSecretAsync($"{aws.RunId}/hwrc2/aom", """{"SoapEndpoint":"https://soap"}""");
        await aws.CreateSecretAsync($"{aws.RunId}/hwrc2/tracking", """{"Url":"https://track","Email":"e@x.com"}""");

        var configuration = TestJson.BuildAwsSettings($$"""
            {
              "ParameterStore": {
                "Keys": [
                  { "Path": "/aws/reference/secretsmanager/{{aws.RunId}}/hwrc2/aom", "Alias": "AomSettings" },
                  { "Path": "/aws/reference/secretsmanager/{{aws.RunId}}/hwrc2/tracking", "Alias": "TrackingCredentials" }
                ]
              }
            }
            """);

        Assert.Equal("https://soap", configuration["AomSettings:SoapEndpoint"]);
        Assert.Equal("e@x.com", configuration["TrackingCredentials:Email"]);
    }

    [Fact]
    public async Task Key_with_alias_on_a_path_maps_its_children_under_the_alias()
    {
        aws.RequireEmulator();
        await aws.PutParameterAsync(aws.Path("aliased/Key"), "value");

        var configuration = TestJson.BuildAwsSettings($$"""
            { "ParameterStore": { "Keys": [ { "Path": "{{aws.Path("aliased")}}", "Alias": "Renamed" } ] } }
            """);

        Assert.Equal("value", configuration["Renamed"]);
    }

    // Known gap: outside /aws/reference/secretsmanager/ the provider calls GetParametersByPath, which returns only
    // the parameters below the path, never the parameter named by the path itself
    [Fact(Skip = "Not supported yet: a Key that names one plain parameter loads nothing (README example)")]
    public async Task Key_with_alias_on_a_single_parameter_maps_it_to_the_alias()
    {
        // README: { "Path": "/myservice/config/api-key", "Alias": "ApiSettings:Key" }
        aws.RequireEmulator();
        await aws.PutParameterAsync(aws.Path("config/api-key"), "k-123");

        var configuration = TestJson.BuildAwsSettings($$"""
            { "ParameterStore": { "Keys": [ { "Path": "{{aws.Path("config/api-key")}}", "Alias": "ApiSettings:Key" } ] } }
            """);

        Assert.Equal("k-123", configuration["ApiSettings:Key"]);
    }

    [Fact]
    public void Missing_required_secret_reference_fails_the_build()
    {
        aws.RequireEmulator();

        Assert.ThrowsAny<Exception>(() => TestJson.BuildAwsSettings($$"""
            { "ParameterStore": { "Keys": [ { "Path": "/aws/reference/secretsmanager/{{aws.RunId}}/missing", "Alias": "X" } ] } }
            """));
    }

    [Fact]
    public async Task Missing_optional_secret_reference_is_ignored()
    {
        aws.RequireEmulator();
        await aws.PutParameterAsync(aws.Path("present/Key"), "value");

        var configuration = TestJson.BuildAwsSettings($$"""
            {
              "ParameterStore": {
                "Paths": [ "{{aws.Path("present")}}" ],
                "Keys": [ { "Path": "/aws/reference/secretsmanager/{{aws.RunId}}/missing", "Alias": "X", "Optional": true } ]
              }
            }
            """);

        Assert.Null(configuration["X"]);
        Assert.Equal("value", configuration["Key"]);
    }

    [Fact]
    public async Task ReloadAfter_picks_up_changed_parameters()
    {
        aws.RequireEmulator();
        await aws.PutParameterAsync(aws.Path("reload/Setting"), "v1");

        var configuration = TestJson.BuildAwsSettings($$"""
            { "ReloadAfter": "00:00:01", "ParameterStore": { "Paths": [ "{{aws.Path("reload")}}" ] } }
            """);
        Assert.Equal("v1", configuration["Setting"]);

        var reloaded = ChangeTokens.NextChange(configuration.GetReloadToken());
        await aws.PutParameterAsync(aws.Path("reload/Setting"), "v2");

        await reloaded.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal("v2", configuration["Setting"]);
    }

    private sealed record ConnectionOptions(string ConnectionString);
}
