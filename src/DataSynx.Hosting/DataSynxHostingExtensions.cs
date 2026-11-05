using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace DataSynx.Hosting;

/// <summary>Standard host set-up shared by every DataSynx process.</summary>
public static class DataSynxHostingExtensions
{
    /// <summary>Activity source and meter name prefix used by DataSynx code.</summary>
    public const string TelemetryPrefix = "DataSynx";

    /// <summary>
    /// Adds validated configuration (fails at start-up on invalid settings) and OpenTelemetry
    /// tracing, metrics and logging. Export is OTLP only, so any OTLP backend works (D-29).
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="serviceName">Logical service name, e.g. <c>datasynx-api</c>.</param>
    /// <param name="configureTracing">Optional extra tracing set-up (e.g. ASP.NET Core instrumentation).</param>
    /// <param name="configureMetrics">Optional extra metrics set-up.</param>
    /// <returns>The same builder.</returns>
    public static IHostApplicationBuilder AddDataSynxDefaults(
        this IHostApplicationBuilder builder,
        string serviceName,
        Action<TracerProviderBuilder>? configureTracing = null,
        Action<MeterProviderBuilder>? configureMetrics = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        builder.Services.AddOptions<TelemetryOptions>()
            .BindConfiguration(TelemetryOptions.SectionName)
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<TelemetryOptions>, TelemetryOptionsValidator>();

        // Exporter wiring has to be decided while building, so read the section directly here.
        // Invalid values still fail at start-up through the validator above.
        var options = builder.Configuration.GetSection(TelemetryOptions.SectionName).Get<TelemetryOptions>() ?? new TelemetryOptions();
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0";
        var ratio = double.IsNaN(options.TraceSamplingRatio) ? 1.0 : Math.Clamp(options.TraceSamplingRatio, 0, 1);

        builder.Logging.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.IncludeScopes = true;
        });

        var otel = builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName, serviceVersion: version))
            .WithTracing(t =>
            {
                t.AddSource($"{TelemetryPrefix}.*")
                    .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(ratio)))
                    .AddHttpClientInstrumentation();
                configureTracing?.Invoke(t);
            })
            .WithMetrics(m =>
            {
                m.AddMeter($"{TelemetryPrefix}.*")
                    .AddRuntimeInstrumentation()
                    .AddHttpClientInstrumentation();
                configureMetrics?.Invoke(m);
            });

        if (options.OtlpEndpoint is { IsAbsoluteUri: true } endpoint)
        {
            otel.UseOtlpExporter(OpenTelemetry.Exporter.OtlpExportProtocol.Grpc, endpoint);
        }
        else if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            otel.UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>Creates the activity source for a DataSynx component (e.g. <c>DataSynx.Sync</c>).</summary>
    /// <param name="component">Component name after the <c>DataSynx.</c> prefix.</param>
    /// <returns>A new activity source; keep it in a static field.</returns>
    public static ActivitySource CreateActivitySource(string component) =>
        new($"{TelemetryPrefix}.{component}");
}
