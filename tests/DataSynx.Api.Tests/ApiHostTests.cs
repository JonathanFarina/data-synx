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
            web.UseEnvironment("Test");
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

        await using var factory = Factory(("Secrets:Pepper", configCanary));
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/healthz", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerCanary);
        request.Headers.Add("Cookie", "session=" + cookieCanary);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var records = factory.Services.GetFakeLogCollector().GetSnapshot();
        Assert.NotEmpty(records); // prove capture works, so "no leaks" means something
        LogLeakDetector.AssertNoLeaks(records, [configCanary, bearerCanary, cookieCanary]);
    }

    [Fact]
    public async Task Invalid_telemetry_configuration_stops_the_api_starting()
    {
        await using var factory = Factory(("Telemetry:TraceSamplingRatio", "7"));
        var ex = Record.Exception(() => factory.CreateClient());
        Assert.NotNull(ex);

        // Start-up failures may arrive wrapped (InnerException) or aggregated (AggregateException),
        // depending on timing, so walk the whole exception tree.
        var chain = new List<Exception>();
        var pending = new Stack<Exception>([ex]);
        while (pending.TryPop(out var e))
        {
            chain.Add(e);
            if (e is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }
            else if (e.InnerException is not null)
            {
                pending.Push(e.InnerException);
            }
        }

        Assert.Contains(chain, e => e is OptionsValidationException);
    }
}
