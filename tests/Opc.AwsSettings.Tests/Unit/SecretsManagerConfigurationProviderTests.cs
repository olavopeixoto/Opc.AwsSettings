using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Opc.AwsSettings.SecretsManager;

namespace Opc.AwsSettings.Tests.Unit;

public class SecretsManagerConfigurationProviderTests
{
    private readonly IAmazonSecretsManager _client = Substitute.For<IAmazonSecretsManager>();
    private readonly Dictionary<string, string> _secretValues = new();

    public SecretsManagerConfigurationProviderTests()
    {
        _client.GetSecretValueAsync(Arg.Any<GetSecretValueRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var id = call.Arg<GetSecretValueRequest>().SecretId;
                if (!_secretValues.TryGetValue(id, out var value))
                    throw new ResourceNotFoundException($"{id} not found");

                return new GetSecretValueResponse { ARN = id, Name = NameOf(id), SecretString = value };
            });
    }

    private const string ArnPrefix = "arn:aws:secretsmanager:us-east-1:123456789012:secret:";

    private static string Arn(string name) => ArnPrefix + name;

    private static string NameOf(string arn) => arn.Replace(ArnPrefix, string.Empty);

    private void GivenListedSecrets(params string[] arns)
    {
        _client.ListSecretsAsync(Arg.Any<ListSecretsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListSecretsResponse
            {
                SecretList = arns.Select(arn => new SecretListEntry { ARN = arn, Name = NameOf(arn) }).ToList()
            });
    }

    private void GivenSecret(string arn, string value) => _secretValues[arn] = value;

    private Microsoft.Extensions.Configuration.ConfigurationProvider Load(
        SecretsManagerConfigurationProviderOptions? options = null)
    {
        var provider = new SecretsManagerConfigurationProvider(_client, options ?? new SecretsManagerConfigurationProviderOptions());
        provider.Load();
        return provider;
    }

    private static string? Get(Microsoft.Extensions.Configuration.IConfigurationProvider provider, string key) =>
        provider.TryGet(key, out var value) ? value : null;

    [Fact]
    public void Plain_text_secret_maps_to_its_name()
    {
        GivenListedSecrets(Arn("api-key"));
        GivenSecret(Arn("api-key"), "abc123");

        Assert.Equal("abc123", Get(Load(), "api-key"));
    }

    [Fact]
    public void Json_secret_is_flattened_under_its_name()
    {
        GivenListedSecrets(Arn("db"));
        GivenSecret(Arn("db"), """
            {"username":"app","port":5432,"ssl":true,"enabled":false,"hosts":["h1","h2"],"pool":{"max":10,"ratio":0.5}}
            """);

        var provider = Load();

        Assert.Equal("app", Get(provider, "db:username"));
        Assert.Equal("5432", Get(provider, "db:port"));
        Assert.Equal("True", Get(provider, "db:ssl"));
        Assert.Equal("False", Get(provider, "db:enabled"));
        Assert.Equal("h1", Get(provider, "db:hosts:0"));
        Assert.Equal("h2", Get(provider, "db:hosts:1"));
        Assert.Equal("10", Get(provider, "db:pool:max"));
        Assert.Equal("0.5", Get(provider, "db:pool:ratio"));
    }

    [Fact]
    public void Json_array_secret_is_indexed()
    {
        GivenListedSecrets(Arn("list"));
        GivenSecret(Arn("list"), """ ["a","b"]""");

        var provider = Load();

        Assert.Equal("a", Get(provider, "list:0"));
        Assert.Equal("b", Get(provider, "list:1"));
    }

    [Fact]
    public void Invalid_json_is_kept_as_plain_text()
    {
        GivenListedSecrets(Arn("broken"));
        GivenSecret(Arn("broken"), "{not json");

        Assert.Equal("{not json", Get(Load(), "broken"));
    }

    [Fact]
    public void Json_null_value_fails_the_load()
    {
        GivenListedSecrets(Arn("nulls"));
        GivenSecret(Arn("nulls"), """{"a":null}""");

        Assert.Throws<FormatException>(() => Load());
    }

    [Fact]
    public void Keys_are_case_insensitive()
    {
        GivenListedSecrets(Arn("Db"));
        GivenSecret(Arn("Db"), """{"User":"app"}""");

        Assert.Equal("app", Get(Load(), "DB:USER"));
    }

    [Fact]
    public void Binary_secrets_are_skipped()
    {
        GivenListedSecrets(Arn("binary"), Arn("text"));
        _client.GetSecretValueAsync(Arg.Is<GetSecretValueRequest>(r => r.SecretId == Arn("binary")), Arg.Any<CancellationToken>())
            .Returns(new GetSecretValueResponse { ARN = Arn("binary"), Name = "binary", SecretBinary = new MemoryStream([1]) });
        GivenSecret(Arn("text"), "t");

        var provider = Load();

        Assert.Null(Get(provider, "binary"));
        Assert.Equal("t", Get(provider, "text"));
    }

    [Fact]
    public async Task Secret_filter_excludes_secrets_before_their_value_is_read()
    {
        GivenListedSecrets(Arn("keep"), Arn("skip"));
        GivenSecret(Arn("keep"), "1");
        GivenSecret(Arn("skip"), "2");

        var provider = Load(new SecretsManagerConfigurationProviderOptions
        {
            SecretFilter = s => s.Name == "keep"
        });

        Assert.Equal("1", Get(provider, "keep"));
        Assert.Null(Get(provider, "skip"));
        await _client.DidNotReceive().GetSecretValueAsync(Arg.Is<GetSecretValueRequest>(r => r.SecretId == Arn("skip")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Key_generator_receives_the_secret_and_the_flattened_key()
    {
        GivenListedSecrets(Arn("prod/app/Db"));
        GivenSecret(Arn("prod/app/Db"), """{"User":"app"}""");

        var calls = new List<(string Name, string Key)>();
        var provider = Load(new SecretsManagerConfigurationProviderOptions
        {
            KeyGenerator = (secret, key) =>
            {
                calls.Add((secret.Name, key));
                return key.Replace("prod/app/", string.Empty).Replace('/', ':');
            }
        });

        Assert.Equal(("prod/app/Db", "prod/app/Db:User"), Assert.Single(calls));
        Assert.Equal("app", Get(provider, "Db:User"));
    }

    [Fact]
    public async Task List_filters_are_sent_to_ListSecrets()
    {
        GivenListedSecrets();
        var filters = new List<Filter> { new() { Key = FilterNameStringType.Name, Values = ["prod/"] } };

        Load(new SecretsManagerConfigurationProviderOptions { ListSecretsFilters = () => filters });

        await _client.Received(1).ListSecretsAsync(Arg.Is<ListSecretsRequest>(r => r.Filters == filters),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void All_pages_of_ListSecrets_are_read()
    {
        _client.ListSecretsAsync(Arg.Is<ListSecretsRequest>(r => r.NextToken == null), Arg.Any<CancellationToken>())
            .Returns(new ListSecretsResponse
            {
                SecretList = [new SecretListEntry { ARN = Arn("one"), Name = "one" }],
                NextToken = "page2"
            });
        _client.ListSecretsAsync(Arg.Is<ListSecretsRequest>(r => r.NextToken == "page2"), Arg.Any<CancellationToken>())
            .Returns(new ListSecretsResponse
            {
                SecretList = [new SecretListEntry { ARN = Arn("two"), Name = "two" }]
            });
        GivenSecret(Arn("one"), "1");
        GivenSecret(Arn("two"), "2");

        var provider = Load();

        Assert.Equal("1", Get(provider, "one"));
        Assert.Equal("2", Get(provider, "two"));
    }

    [Fact]
    public async Task Accepted_secret_arns_skip_ListSecrets_and_use_the_returned_secret_name()
    {
        GivenSecret(Arn("prod/db"), """{"User":"app"}""");

        var provider = Load(new SecretsManagerConfigurationProviderOptions { AcceptedSecretArns = [Arn("prod/db")] });

        Assert.Equal("app", Get(provider, "prod/db:User"));
        await _client.DidNotReceiveWithAnyArgs().ListSecretsAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Missing_secret_is_skipped_and_the_others_still_load()
    {
        GivenSecret(Arn("present"), "yes");

        var provider = Load(new SecretsManagerConfigurationProviderOptions
        {
            AcceptedSecretArns = [Arn("missing"), Arn("present")]
        });

        Assert.Equal("yes", Get(provider, "present"));
    }

    [Fact]
    public void Other_errors_fail_the_load()
    {
        GivenListedSecrets(Arn("x"));
        _client.GetSecretValueAsync(Arg.Any<GetSecretValueRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonSecretsManagerException("denied"));

        Assert.Throws<AmazonSecretsManagerException>(() => Load());
    }

    [Fact]
    public async Task Polling_reloads_changed_secrets_and_signals_the_change_token()
    {
        GivenListedSecrets(Arn("key"));
        GivenSecret(Arn("key"), "v1");

        using var provider = new SecretsManagerConfigurationProvider(_client,
            new SecretsManagerConfigurationProviderOptions { PollingInterval = TimeSpan.FromMilliseconds(50) });
        provider.Load();

        var reloaded = ChangeTokens.NextChange(provider.GetReloadToken());

        GivenSecret(Arn("key"), "v2");

        await reloaded.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("v2", Get(provider, "key"));
    }

    [Fact]
    public async Task Polling_does_not_signal_when_nothing_changed()
    {
        GivenListedSecrets(Arn("key"));
        GivenSecret(Arn("key"), "v1");

        using var provider = new SecretsManagerConfigurationProvider(_client,
            new SecretsManagerConfigurationProviderOptions { PollingInterval = TimeSpan.FromMilliseconds(20) });
        provider.Load();

        var changed = false;
        provider.GetReloadToken().RegisterChangeCallback(_ => changed = true, null);

        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.False(changed);
        await _client.Received().ListSecretsAsync(Arg.Any<ListSecretsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Polling_errors_are_swallowed_and_polling_continues()
    {
        GivenListedSecrets(Arn("key"));
        GivenSecret(Arn("key"), "v1");

        using var provider = new SecretsManagerConfigurationProvider(_client,
            new SecretsManagerConfigurationProviderOptions { PollingInterval = TimeSpan.FromMilliseconds(20) });
        provider.Load();

        var failures = 0;
        _client.ListSecretsAsync(Arg.Any<ListSecretsRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref failures) <= 2) throw new AmazonSecretsManagerException("throttled");
                return new ListSecretsResponse { SecretList = [new SecretListEntry { ARN = Arn("key"), Name = "key" }] };
            });
        GivenSecret(Arn("key"), "v2");

        var reloaded = ChangeTokens.NextChange(provider.GetReloadToken());

        await reloaded.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("v2", Get(provider, "key"));
    }

    [Fact]
    public async Task Dispose_stops_polling()
    {
        GivenListedSecrets(Arn("key"));
        GivenSecret(Arn("key"), "v1");

        var provider = new SecretsManagerConfigurationProvider(_client,
            new SecretsManagerConfigurationProviderOptions { PollingInterval = TimeSpan.FromMilliseconds(20) });
        provider.Load();
        provider.Dispose();

        _client.ClearReceivedCalls();
        await Task.Delay(200, TestContext.Current.CancellationToken);

        await _client.DidNotReceiveWithAnyArgs().ListSecretsAsync(default!, TestContext.Current.CancellationToken);
    }
}
