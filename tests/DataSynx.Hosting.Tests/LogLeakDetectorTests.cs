using DataSynx.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace DataSynx.Hosting.Tests;

/// <summary>Proves the log-scrubbing helper catches every way data can reach a log.</summary>
public sealed class LogLeakDetectorTests
{
    private static (FakeLogger Logger, FakeLogCollector Collector) NewLogger()
    {
        var collector = new FakeLogCollector();
        return (new FakeLogger(collector, "Test"), collector);
    }

    [Fact]
    public void Clean_logs_have_no_leaks()
    {
        var (logger, collector) = NewLogger();
        logger.LogInformation("Synced {Count} files in {Ms} ms", 12, 340);
        Assert.Empty(LogLeakDetector.FindLeaks(collector.GetSnapshot(), [LogLeakDetector.NewCanary("x")]));
    }

    [Fact]
    public void Canary_in_message_template_argument_is_found()
    {
        var (logger, collector) = NewLogger();
        var canary = LogLeakDetector.NewCanary("token");
        logger.LogInformation("Refreshing with {Token}", canary);
        Assert.NotEmpty(LogLeakDetector.FindLeaks(collector.GetSnapshot(), [canary]));
    }

    [Fact]
    public void Canary_in_scope_is_found()
    {
        var (logger, collector) = NewLogger();
        var canary = LogLeakDetector.NewCanary("scope");
        using (logger.BeginScope("file {Name}", canary))
        {
            logger.LogInformation("working");
        }

        Assert.NotEmpty(LogLeakDetector.FindLeaks(collector.GetSnapshot(), [canary]));
    }

    [Fact]
    public void Canary_in_exception_is_found()
    {
        var (logger, collector) = NewLogger();
        var canary = LogLeakDetector.NewCanary("ex");
        logger.LogError(new InvalidOperationException("failed for " + canary), "upload failed");
        Assert.NotEmpty(LogLeakDetector.FindLeaks(collector.GetSnapshot(), [canary]));
    }

    // Planted secret-shaped values are assembled at runtime so no secret-like literal exists in the
    // source (the gitleaks pre-commit hook would rightly block it).
    public static TheoryData<string> SecretShapedMessages()
    {
        var rng = new Random(20261105);
        string Chars(string alphabet, int n) => new(Enumerable.Range(0, n).Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray());
        const string Base32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        const string B64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        const string B64Url = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        return new TheoryData<string>
        {
            "key " + "AK" + "IA" + Chars(Base32, 16) + " leaked",
            "-----" + "BEGIN OPENSSH " + "PRIVATE KEY" + "-----",
            "auth " + "ey" + "J" + Chars(B64Url, 20) + ".ey" + "J" + Chars(B64Url, 20) + "." + Chars(B64Url, 24),
            "Account" + "Key=" + Chars(B64, 40) + "==",
        };
    }

    [Theory]
    [MemberData(nameof(SecretShapedMessages))]
    public void Secret_shaped_values_are_found(string message)
    {
        var (logger, collector) = NewLogger();
        logger.LogWarning(message);
        Assert.NotEmpty(LogLeakDetector.FindLeaks(collector.GetSnapshot(), []));
    }

    [Fact]
    public void Email_addresses_are_found_unless_allowed()
    {
        var (logger, collector) = NewLogger();
        logger.LogInformation("Invite sent to {Email}", "someone@example.com");
        Assert.NotEmpty(LogLeakDetector.FindLeaks(collector.GetSnapshot(), []));
        Assert.Empty(LogLeakDetector.FindLeaks(collector.GetSnapshot(), [], checkEmails: false));
    }
}
