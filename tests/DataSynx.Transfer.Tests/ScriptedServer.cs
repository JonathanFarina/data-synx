using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataSynx.Transfer.Tests;

/// <summary>A local HTTP server whose responses each test scripts, recording every request.</summary>
internal sealed class ScriptedServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<Func<HttpContext, Task>> _script = new();

    private ScriptedServer(WebApplication app) => _app = app;

    public Uri BaseUrl { get; private set; } = null!;

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>Used when the script is empty.</summary>
    public Func<HttpContext, Task> Fallback { get; set; } = c =>
    {
        c.Response.StatusCode = 599;
        return Task.CompletedTask;
    };

    public static async Task<ScriptedServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var server = new ScriptedServer(app);
        app.Run(async c =>
        {
            using var ms = new MemoryStream();
            await c.Request.Body.CopyToAsync(ms);
            server.Requests.Enqueue(new RecordedRequest(
                c.Request.Method,
                c.Request.Path + c.Request.QueryString,
                c.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                ms.ToArray()));
            var handler = server._script.TryDequeue(out var h) ? h : server.Fallback;
            await handler(c);
        });
        await app.StartAsync();
        server.BaseUrl = new Uri(app.Urls.Single());
        return server;
    }

    public ScriptedServer Then(Func<HttpContext, Task> handler)
    {
        _script.Enqueue(handler);
        return this;
    }

    public ScriptedServer ThenStatus(int status, Action<HttpResponse>? configure = null) => Then(c =>
    {
        c.Response.StatusCode = status;
        configure?.Invoke(c.Response);
        return Task.CompletedTask;
    });

    public ScriptedServer ThenBody(byte[] body, int status = 200, Action<HttpResponse>? configure = null) => Then(async c =>
    {
        c.Response.StatusCode = status;
        c.Response.ContentLength = body.Length;
        configure?.Invoke(c.Response);
        await c.Response.Body.WriteAsync(body);
    });

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

internal sealed record RecordedRequest(string Method, string PathAndQuery, IReadOnlyDictionary<string, string> Headers, byte[] Body);
