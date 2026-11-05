using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;

namespace DataSynx.Hosting.Tests;

public sealed class DataSynxDefaultsTests
{
    private static HostApplicationBuilder Builder(params (string Key, string Value)[] settings)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Test" });
        builder.Configuration.AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)));
        return builder;
    }

    [Fact]
    public async Task Valid_configuration_starts_and_stops()
    {
        var builder = Builder(("Telemetry:OtlpEndpoint", "http://collector:4317"), ("Telemetry:TraceSamplingRatio", "0.25"));
        builder.AddDataSynxDefaults("datasynx-test");
        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        var options = host.Services.GetRequiredService<IOptions<TelemetryOptions>>().Value;
        Assert.Equal(new Uri("http://collector:4317"), options.OtlpEndpoint);
        Assert.Equal(0.25, options.TraceSamplingRatio);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("Telemetry:OtlpEndpoint", "ftp://collector:4317", "OtlpEndpoint")]
    [InlineData("Telemetry:OtlpEndpoint", "/relative", "OtlpEndpoint")]
    [InlineData("Telemetry:TraceSamplingRatio", "1.5", "TraceSamplingRatio")]
    [InlineData("Telemetry:TraceSamplingRatio", "-0.1", "TraceSamplingRatio")]
    public async Task Invalid_configuration_fails_fast_at_startup(string key, string value, string expectedField)
    {
        var builder = Builder((key, value));
        builder.AddDataSynxDefaults("datasynx-test");
        using var host = builder.Build();
        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains(expectedField, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DataSynx_activity_sources_are_traced()
    {
        var exported = new List<Activity>();
        var builder = Builder();
        builder.AddDataSynxDefaults("datasynx-test", tracing => tracing.AddInMemoryExporter(exported));
        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        using (var source = DataSynxHostingExtensions.CreateActivitySource("Tests"))
        using (var activity = source.StartActivity("unit-of-work"))
        {
            Assert.NotNull(activity);
        }

        host.Services.GetRequiredService<TracerProvider>().ForceFlush();
        await host.StopAsync(TestContext.Current.CancellationToken);
        Assert.Contains(exported, a => a.DisplayName == "unit-of-work" && a.Source.Name == "DataSynx.Tests");
    }

    [Fact]
    public void Service_name_is_required()
    {
        var builder = Builder();
        Assert.Throws<ArgumentException>(() => builder.AddDataSynxDefaults(" "));
    }
}
