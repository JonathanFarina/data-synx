using System.Net;
using DataSynx.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;

namespace DataSynx.Api.Tests;

public sealed class ApiHostTests
{
    private static WebApplicationFactory<Program> Factory(params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            ApiTestHost.Configure(web);
            web.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))));
            web.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace); // worst case: capture everything
                logging.AddFilter(_ => true);
                logging.AddFakeLogging();
            });
        });

    [Fact]
    public async Task Health_endpoint_answers()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Secrets_in_configuration_and_request_headers_never_reach_logs()
    {
        var configCanary = LogLeakDetector.NewCanary("config");
        var bearerCanary = LogLeakDetector.NewCanary("bearer");
        var cookieCanary = LogLeakDetector.NewCanary("cookie");

        await using var factory = Factory(
            ("Secrets:Pepper", configCanary),
            ("Logging:LogLevel:Default", "Trace"), // worst case: appsettings.json says Warning for Microsoft.AspNetCore
            ("Logging:LogLevel:Microsoft.AspNetCore", "Trace"));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/healthz", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerCanary);
        request.Headers.Add("Cookie", "session=" + cookieCanary);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var records = factory.Services.GetFakeLogCollector().GetSnapshot();
        Assert.Contains(records, r => r.Category == "Microsoft.AspNetCore.Hosting.Diagnostics"); // request logging was captured, so "no leaks" means something
        LogLeakDetector.AssertNoLeaks(records, [configCanary, bearerCanary, cookieCanary]);
    }

    /// <summary>
    /// The API must refuse to start on invalid telemetry configuration. WebApplicationFactory surfaces a
    /// start-up failure non-deterministically (the validation exception, a wrapper, or an
    /// ObjectDisposedException after the failed host is torn down, seen on macOS CI), so assert on what
    /// is deterministic: start-up fails, and the host logged the OptionsValidationException.
    /// </summary>
    [Fact]
    public async Task Invalid_telemetry_configuration_stops_the_api_starting()
    {
        var captured = new CapturingLoggerProvider();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            ApiTestHost.Configure(web);
            web.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection([new KeyValuePair<string, string?>("Telemetry:TraceSamplingRatio", "7")]));
            web.ConfigureLogging(logging => logging.AddProvider(captured));
        });

        Assert.NotNull(Record.Exception(() => factory.CreateClient()));
        Assert.Contains(captured.Exceptions, e =>
            e is OptionsValidationException ove && ove.Message.Contains("TraceSamplingRatio", StringComparison.Ordinal));
    }

    /// <summary>Captures logged exceptions in a list owned by the test, so they outlive the host.</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Exception> _exceptions = new();

        public IReadOnlyCollection<Exception> Exceptions => _exceptions;

        public ILogger CreateLogger(string categoryName) => new Logger(_exceptions);

        public void Dispose()
        {
        }

        private sealed class Logger(System.Collections.Concurrent.ConcurrentQueue<Exception> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                for (var e = exception; e is not null; e = e.InnerException)
                {
                    sink.Enqueue(e);
                    if (e is AggregateException agg)
                    {
                        foreach (var inner in agg.InnerExceptions)
                        {
                            sink.Enqueue(inner);
                        }
                    }
                }
            }
        }
    }
}
