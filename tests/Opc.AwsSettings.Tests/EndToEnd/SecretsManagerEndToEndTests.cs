using Microsoft.Extensions.Configuration;
using Opc.AwsSettings.Tests.Unit;

namespace Opc.AwsSettings.Tests.EndToEnd;

[Trait("Category", "E2E")]
[Collection(nameof(EmulatorCollection))]
public sealed class SecretsManagerEndToEndTests(EmulatorFixture aws)
{
    [Fact]
    public async Task Prefix_loads_secrets_under_the_prefix_and_the_environment()
    {
        aws.RequireEmulator();
        var prefix = $"{aws.RunId}-app";
        var environment = $"{aws.RunId}-Env1";
        await aws.CreateSecretAsync($"{prefix}/Database", """{"User":"app","Port":5432}""");
        await aws.CreateSecretAsync($"{prefix}/Api/Key", "abc");
        await aws.CreateSecretAsync($"{environment}/Feature/Enabled", "true");
        await aws.CreateSecretAsync($"{aws.RunId}-other/Database", """{"User":"someone-else"}""");

        var configuration = TestJson.BuildAwsSettings($$"""{ "SecretsManager": { "Prefix": "/{{prefix}}/" } }""", environment);

        Assert.Equal("app", configuration["Database:User"]);
        Assert.Equal(5432, configuration.GetValue<int>("Database:Port"));
        Assert.Equal("abc", configuration["Api:Key"]);
        Assert.True(configuration.GetValue<bool>("Feature:Enabled"));
    }

    [Fact]
    public async Task LoadAll_loads_every_secret_and_strips_known_prefixes()
    {
        aws.RequireEmulator();
        var prefix = $"{aws.RunId}-all";
        await aws.CreateSecretAsync($"{prefix}/Mine", "m");
        await aws.CreateSecretAsync($"{aws.RunId}-unrelated/Theirs", "t");

        var configuration = TestJson.BuildAwsSettings($$"""{ "SecretsManager": { "Prefix": "{{prefix}}", "LoadAll": true } }""",
            $"{aws.RunId}-Env2");

        Assert.Equal("m", configuration["Mine"]);
        Assert.Equal("t", configuration[$"{aws.RunId}-unrelated:Theirs"]);
    }

    [Fact]
    public async Task Accepted_secret_arns_load_only_those_secrets_keyed_by_name()
    {
        aws.RequireEmulator();
        var arn = await aws.CreateSecretAsync($"{aws.RunId}-arn/db", """{"User":"app"}""");
        await aws.CreateSecretAsync($"{aws.RunId}-arn/other", "x");

        var configuration = TestJson.BuildAwsSettings($$"""{ "SecretsManager": { "AcceptedSecretArns": [ "{{arn}}" ] } }""", "Production");

        Assert.Equal("app", configuration[$"{aws.RunId}-arn/db:User"]);
        Assert.Null(configuration[$"{aws.RunId}-arn/other"]);
    }

    [Fact]
    public async Task Accepted_secret_names_work_like_arns()
    {
        aws.RequireEmulator();
        var name = $"{aws.RunId}-byname/key";
        await aws.CreateSecretAsync(name, "v");

        var configuration = TestJson.BuildAwsSettings($$"""{ "SecretsManager": { "AcceptedSecretArns": [ "{{name}}" ] } }""", "Production");

        Assert.Equal("v", configuration[name]);
    }

    [Fact]
    public async Task ReloadAfter_picks_up_changed_secrets()
    {
        aws.RequireEmulator();
        var prefix = $"{aws.RunId}-reload";
        await aws.CreateSecretAsync($"{prefix}/Value", "v1");

        var configuration = TestJson.BuildAwsSettings($$"""{ "ReloadAfter": "00:00:01", "SecretsManager": { "Prefix": "{{prefix}}" } }""",
            $"{aws.RunId}-Env3");
        Assert.Equal("v1", configuration["Value"]);

        var reloaded = ChangeTokens.NextChange(configuration.GetReloadToken());
        await aws.UpdateSecretAsync($"{prefix}/Value", "v2");

        await reloaded.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal("v2", configuration["Value"]);
    }
}
