using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Web;

namespace Opc.AwsSettings.Tests.Unit;

/// <summary>
///     Stands in for the AWS AppConfig Lambda extension's local HTTP endpoint
///     (http://localhost:{AWS_APPCONFIG_EXTENSION_HTTP_PORT}/applications/{app}/environments/{env}/configurations/{profile})
///     on a free port, with AWS_APPCONFIG_EXTENSION_HTTP_PORT pointing at it until disposed
/// </summary>
internal sealed class FakeAppConfigLambdaExtension : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly EnvironmentVariableScope _environment = new();

    public FakeAppConfigLambdaExtension()
    {
        Port = TestNetwork.FreeLoopbackPort();
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
        _environment.Set("AWS_APPCONFIG_EXTENSION_HTTP_PORT", Port.ToString());
    }

    public int Port { get; }

    /// <summary>Keyed by the raw request path, e.g. /applications/app/environments/env/configurations/profile</summary>
    public ConcurrentDictionary<string, (string ContentType, string Body)> Responses { get; } = new();

    public ConcurrentQueue<string> RequestedPaths { get; } = new();

    /// <summary>Serves <paramref name="json" /> for the profile, at the path the library requests (URL encoded the same way)</summary>
    public void Serve(string application, string environment, string profile, string json) =>
        Responses[$"/applications/{HttpUtility.UrlEncode(application)}/environments/{HttpUtility.UrlEncode(environment)}/configurations/{HttpUtility.UrlEncode(profile)}"] =
            ("application/json", json);

    public void Dispose()
    {
        _environment.Dispose();
        _stop.Cancel();
        _listener.Close();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }

            var path = context.Request.RawUrl ?? string.Empty;
            RequestedPaths.Enqueue(path);

            if (Responses.TryGetValue(path, out var response))
            {
                var bytes = Encoding.UTF8.GetBytes(response.Body);
                context.Response.ContentType = response.ContentType;
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
            else
            {
                context.Response.StatusCode = 404;
                context.Response.ContentType = "text/plain";
            }

            context.Response.Close();
        }
    }
}
