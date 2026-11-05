using Microsoft.Extensions.Options;

namespace DataSynx.Hosting;

/// <summary>Validates <see cref="TelemetryOptions"/> at start-up so bad configuration fails fast.</summary>
public sealed class TelemetryOptionsValidator : IValidateOptions<TelemetryOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, TelemetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (options.OtlpEndpoint is { } endpoint &&
            (!endpoint.IsAbsoluteUri || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)))
        {
            failures.Add($"{TelemetryOptions.SectionName}:{nameof(TelemetryOptions.OtlpEndpoint)} must be an absolute http(s) URI.");
        }

        if (double.IsNaN(options.TraceSamplingRatio) || options.TraceSamplingRatio is < 0 or > 1)
        {
            failures.Add($"{TelemetryOptions.SectionName}:{nameof(TelemetryOptions.TraceSamplingRatio)} must be between 0 and 1.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
