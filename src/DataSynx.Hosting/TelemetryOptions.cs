namespace DataSynx.Hosting;

/// <summary>Telemetry settings, bound from the <c>Telemetry</c> configuration section.</summary>
public sealed class TelemetryOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Telemetry";

    /// <summary>
    /// OTLP collector endpoint (e.g. <c>http://otel-collector:4317</c>). When unset, the standard
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> environment variable is honoured; when neither is set,
    /// telemetry is not exported.
    /// </summary>
    public Uri? OtlpEndpoint { get; set; }

    /// <summary>Fraction of traces to sample, from 0 to 1. Defaults to 1 (all).</summary>
    public double TraceSamplingRatio { get; set; } = 1.0;
}
