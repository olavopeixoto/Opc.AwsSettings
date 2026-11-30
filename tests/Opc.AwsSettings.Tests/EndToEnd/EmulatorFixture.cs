using System.Text;
using Amazon;
using Amazon.AppConfig;
using Amazon.AppConfig.Model;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Opc.AwsSettings.Tests.Unit;

namespace Opc.AwsSettings.Tests.EndToEnd;

/// <summary>
///     Seeds the AWS Emulator (https://github.com/aws/aws-emulator) that the AWS SDK talks to.
///     <list type="bullet">
///         <item>
///             AWS_ENDPOINT_URL already set (scripts/test-e2e.sh): use that emulator through the standard environment
///             variables as they are.
///         </item>
///         <item>
///             Otherwise (dotnet test, an IDE test runner): start a throwaway emulator in Docker for this test run and
///             point the SDK at it in-process. Without Docker the end-to-end tests are skipped.
///         </item>
///     </list>
/// </summary>
public sealed class EmulatorFixture : IAsyncLifetime
{
    /// <summary>The emulator runs every request in this account</summary>
    private const string EmulatorAccount = "000000000000";

    /// <summary>Kept away from the tests, so the SDK can only ever use the emulator's credentials</summary>
    private static readonly string[] RealCredentialVariables =
    [
        "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_PROFILE", "AWS_DEFAULT_PROFILE",
        "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_ROLE_ARN", "AWS_ROLE_SESSION_NAME", "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI",
        "AWS_CONTAINER_CREDENTIALS_FULL_URI", "AWS_CONTAINER_AUTHORIZATION_TOKEN"
    ];

    private string? _skipReason;

    /// <summary>Unique per test run, so resources from earlier runs on the same emulator never collide</summary>
    public string RunId { get; } = $"e2e{Guid.NewGuid():N}"[..11];

    public IAmazonSimpleSystemsManagement Ssm { get; private set; } = null!;
    public IAmazonSecretsManager SecretsManager { get; private set; } = null!;
    public IAmazonAppConfig AppConfig { get; private set; } = null!;

    private string? _deploymentStrategyId;

    public async ValueTask InitializeAsync()
    {
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL")))
        {
            if (!await EmulatorContainer.IsDockerAvailableAsync())
            {
                _skipReason = "Docker is not running; start it, or run scripts/test-e2e.sh, to run the end-to-end tests";
                return;
            }

            await StartEmulatorAsync();
        }

        // Refuse to seed anything unless the SDK really talks to the emulator, never to a real account
        using (var sts = new AmazonSecurityTokenServiceClient())
        {
            var identity = await sts.GetCallerIdentityAsync(new GetCallerIdentityRequest());
            if (identity.Account != EmulatorAccount)
                throw new InvalidOperationException(
                    $"Refusing to run end-to-end tests against AWS account {identity.Account}; expected the emulator's {EmulatorAccount}");
        }

        Ssm = new AmazonSimpleSystemsManagementClient();
        SecretsManager = new AmazonSecretsManagerClient();
        AppConfig = new AmazonAppConfigClient();
    }

    public ValueTask DisposeAsync()
    {
        Ssm?.Dispose();
        SecretsManager?.Dispose();
        AppConfig?.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    ///     Gets the emulator and points every AWS SDK client in this process at it: the variables the SDK reads (the
    ///     process's own copy, which is what .NET reads) and an HttpClient that trusts the emulator's per-run CA.
    ///     <para>
    ///         Both stay in place, and the emulator keeps running, until the process exits, as they do under
    ///         scripts/test-e2e.sh: configuration built with ReloadAfter keeps polling the emulator until then.
    ///     </para>
    /// </summary>
    private static async Task StartEmulatorAsync()
    {
        var container = await EmulatorContainer.GetOrStartAsync();

        var environment = new EnvironmentVariableScope();
        foreach (var name in RealCredentialVariables) environment.Set(name, null);
        environment
            .Set("AWS_ENDPOINT_URL", container.Endpoint)
            .Set("AWS_SHARED_CREDENTIALS_FILE", System.IO.Path.Combine(container.Directory, "emulator_credentials"))
            .Set("AWS_CONFIG_FILE", System.IO.Path.Combine(container.Directory, "config"))
            .Set("AWS_EC2_METADATA_DISABLED", "true")
            .Set("AWS_REGION", "us-east-1")
            .Set("AWS_DEFAULT_REGION", "us-east-1");

        AWSConfigs.HttpClientFactory = new EmulatorHttpClientFactory(container.CertificateAuthority);
    }

    public void RequireEmulator()
    {
        if (_skipReason is not null) Assert.Skip(_skipReason);
    }

    /// <summary>Parameter Store path unique to this run, e.g. /e2e1a2b3c4d/{name}</summary>
    public string Path(string name) => $"/{RunId}/{name.TrimStart('/')}";

    public async Task PutParameterAsync(string name, string value, ParameterType? type = null)
    {
        await Ssm.PutParameterAsync(new PutParameterRequest
        {
            Name = name, Value = value, Type = type ?? ParameterType.String, Overwrite = true
        });
    }

    public async Task<string> CreateSecretAsync(string name, string value)
    {
        var response = await SecretsManager.CreateSecretAsync(new CreateSecretRequest { Name = name, SecretString = value });
        return response.ARN;
    }

    public async Task UpdateSecretAsync(string name, string value)
    {
        await SecretsManager.PutSecretValueAsync(new PutSecretValueRequest { SecretId = name, SecretString = value });
    }

    /// <summary>Creates an application with one environment; returns their ids</summary>
    public async Task<(string ApplicationId, string EnvironmentId)> CreateAppConfigApplicationAsync(string name,
        string environment)
    {
        var application = await AppConfig.CreateApplicationAsync(new CreateApplicationRequest { Name = name });
        var env = await AppConfig.CreateEnvironmentAsync(new CreateEnvironmentRequest
        {
            ApplicationId = application.Id, Name = environment
        });
        return (application.Id, env.Id);
    }

    public async Task<string> CreateProfileAsync(string applicationId, string name, bool featureFlags = false)
    {
        var profile = await AppConfig.CreateConfigurationProfileAsync(new CreateConfigurationProfileRequest
        {
            ApplicationId = applicationId,
            Name = name,
            LocationUri = "hosted",
            Type = featureFlags ? "AWS.AppConfig.FeatureFlags" : "AWS.Freeform"
        });
        return profile.Id;
    }

    /// <summary>Stores a new hosted version of the profile and deploys it to the environment at once</summary>
    public async Task DeployAsync(string applicationId, string environmentId, string profileId, string json)
    {
        var version = await AppConfig.CreateHostedConfigurationVersionAsync(new CreateHostedConfigurationVersionRequest
        {
            ApplicationId = applicationId,
            ConfigurationProfileId = profileId,
            ContentType = "application/json",
            Content = new MemoryStream(Encoding.UTF8.GetBytes(json))
        });

        _deploymentStrategyId ??= (await AppConfig.CreateDeploymentStrategyAsync(new CreateDeploymentStrategyRequest
        {
            Name = $"{RunId}-instant",
            DeploymentDurationInMinutes = 0,
            GrowthFactor = 100,
            FinalBakeTimeInMinutes = 0,
            ReplicateTo = ReplicateTo.NONE
        })).Id;

        await AppConfig.StartDeploymentAsync(new StartDeploymentRequest
        {
            ApplicationId = applicationId,
            EnvironmentId = environmentId,
            ConfigurationProfileId = profileId,
            ConfigurationVersion = version.VersionNumber.ToString(),
            DeploymentStrategyId = _deploymentStrategyId
        });
    }
}

// Not parallel: unit tests in ProcessEnvironmentCollection change AWS_* variables the SDK reads
[CollectionDefinition(nameof(EmulatorCollection), DisableParallelization = true)]
public sealed class EmulatorCollection : ICollectionFixture<EmulatorFixture>;
