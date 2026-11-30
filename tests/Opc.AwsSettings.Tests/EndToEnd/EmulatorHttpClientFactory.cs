using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Amazon.Runtime;

namespace Opc.AwsSettings.Tests.EndToEnd;

/// <summary>
///     Gives every AWS SDK client in the test process (set as <see cref="Amazon.AWSConfigs.HttpClientFactory" />) an
///     HttpClient that also trusts the emulator's per-run CA. That works on every OS without touching the system trust
///     store, which .NET on macOS and Windows would otherwise need. Verification stays on: only certificates that chain
///     to this CA and match the host name are accepted in addition to the system roots.
/// </summary>
internal sealed class EmulatorHttpClientFactory(X509Certificate2 certificateAuthority) : HttpClientFactory
{
    public override HttpClient CreateHttpClient(IClientConfig clientConfig)
    {
        return new HttpClient(CreateHandler(certificateAuthority));
    }

    public static SocketsHttpHandler CreateHandler(X509Certificate2 certificateAuthority)
    {
        return new SocketsHttpHandler
        {
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    errors == SslPolicyErrors.None ||
                    (errors == SslPolicyErrors.RemoteCertificateChainErrors && certificate is not null &&
                     ChainsTo(certificateAuthority, certificate))
            }
        };
    }

    private static bool ChainsTo(X509Certificate2 certificateAuthority, X509Certificate certificate)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(certificateAuthority);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        using var leaf = new X509Certificate2(certificate);
        return chain.Build(leaf);
    }
}
