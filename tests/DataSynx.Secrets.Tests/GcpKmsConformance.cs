using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DataSynx.Core.Crypto;
using DataSynx.Secrets.Adapters.Gcp;
using Google.Apis.Auth.OAuth2;

namespace DataSynx.Secrets.Tests;

/// <summary>
/// Google Cloud KMS. There's no emulator (a declared gap, D-36): CI runs the suite against <see cref="FakeCloudKms"/>,
/// an in-process stand-in for the REST API's encrypt and decrypt that checks every CRC and binds the AAD, and the
/// nightly runs it against the real service with DSX_TEST_GCP_KMS_KEY and DSX_TEST_GCP_KMS_OTHER_KEY and the job's
/// Application Default Credentials. The real run gates the tick.
/// </summary>
internal sealed class GcpKmsUnderTest : IProviderUnderTest
{
    private readonly List<IDisposable> _made = [];

    private GcpKmsUnderTest(Func<string, GcpKmsKeyProvider> make, string key, string other, FakeCloudKms? fake)
    {
        Make = make;
        OtherKey = other;
        Fake = fake;
        Provider = Track(make(key));
    }

    public Func<string, GcpKmsKeyProvider> Make { get; }

    public FakeCloudKms? Fake { get; }

    public IServerKeyProvider Provider { get; }

    private string OtherKey { get; }

    public static GcpKmsUnderTest Faked()
    {
        var fake = new FakeCloudKms();
        return new GcpKmsUnderTest(
            k => new GcpKmsKeyProvider(new GcpKmsKeyProviderOptions { KeyName = k, Endpoint = new Uri("https://fake-kms.test/") }, new HttpClient(fake, disposeHandler: false), _ => Task.FromResult("fake-token")),
            "projects/datasynx-test/locations/global/keyRings/ring/cryptoKeys/primary",
            "projects/datasynx-test/locations/global/keyRings/ring/cryptoKeys/other",
            fake);
    }

    public static GcpKmsUnderTest? Real()
    {
        if (Environment.GetEnvironmentVariable("DSX_TEST_GCP_KMS_KEY") is not { Length: > 0 } key)
        {
            return null;
        }

        var other = Environment.GetEnvironmentVariable("DSX_TEST_GCP_KMS_OTHER_KEY") ?? throw new InvalidOperationException("DSX_TEST_GCP_KMS_OTHER_KEY is needed with DSX_TEST_GCP_KMS_KEY.");
        return new GcpKmsUnderTest(k => new GcpKmsKeyProvider(new GcpKmsKeyProviderOptions { KeyName = k }), key, other, null);
    }

    public Task<IServerKeyProvider> OtherKeyAsync() => Task.FromResult<IServerKeyProvider>(Make(OtherKey));

    public T Track<T>(T disposable) where T : IDisposable
    {
        _made.Add(disposable);
        return disposable;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var d in _made)
        {
            d.Dispose();
        }

        Fake?.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>The suite against the stand-in (every run).</summary>
public sealed class GcpKmsFakeConformance : KeyProviderConformance
{
    protected override string Configuration => "always";

    protected override Task<IProviderUnderTest?> CreateAsync() => Task.FromResult<IProviderUnderTest?>(GcpKmsUnderTest.Faked());
}

/// <summary>The suite against the real Cloud KMS (nightly).</summary>
public sealed class GcpKmsConformance : KeyProviderConformance
{
    protected override string Configuration => "DSX_TEST_GCP_KMS_KEY and DSX_TEST_GCP_KMS_OTHER_KEY (real Cloud KMS; nightly)";

    // CI's main job has no Google account, so only the nightly's DSX_REQUIRE_GCP_KMS makes this one required.
    protected override string RequiredBy => "DSX_REQUIRE_GCP_KMS";

    protected override Task<IProviderUnderTest?> CreateAsync() => Task.FromResult<IProviderUnderTest?>(GcpKmsUnderTest.Real());
}

/// <summary>What only the Cloud KMS adapter does: its integrity checks.</summary>
public sealed class GcpKmsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Requests_carry_CRCs_and_a_reply_damaged_on_the_way_is_refused()
    {
        await using var g = GcpKmsUnderTest.Faked();
        var p = g.Provider;
        using var key = SecretBytes.Random(32);
        var wrapped = await p.WrapAsync(key, "auth-pepper", Ct);
        Assert.True(g.Fake!.CheckedRequestCrcs >= 2);

        g.Fake.Damage = FakeCloudKms.Damaged.CiphertextCrc;
        var a = await Assert.ThrowsAsync<ServerSecretException>(async () => await p.WrapAsync(key, "auth-pepper", Ct));
        Assert.Contains("integrity checks", a.Message, StringComparison.Ordinal);

        g.Fake.Damage = FakeCloudKms.Damaged.NotVerified;
        await Assert.ThrowsAsync<ServerSecretException>(async () => await p.WrapAsync(key, "auth-pepper", Ct));

        g.Fake.Damage = FakeCloudKms.Damaged.PlaintextCrc;
        var b = await Assert.ThrowsAsync<ServerSecretException>(async () => (await p.UnwrapAsync(wrapped, "auth-pepper", Ct)).Dispose());
        Assert.Contains("arrived damaged", b.Message, StringComparison.Ordinal);

        g.Fake.Damage = FakeCloudKms.Damaged.None;
        using var back = await p.UnwrapAsync(wrapped, "auth-pepper", Ct);
        Assert.Equal(key.Span.ToArray(), back.Span.ToArray());
    }

    [Fact]
    public async Task Refusals_name_the_status_and_never_the_token()
    {
        await using var g = GcpKmsUnderTest.Faked();
        g.Fake!.Refuse = HttpStatusCode.Forbidden;
        using var key = SecretBytes.Random(32);
        var e = await Assert.ThrowsAsync<ServerSecretException>(async () => await g.Provider.WrapAsync(key, "auth-pepper", Ct));
        Assert.Equal("Cloud KMS refused to encrypt with key 'projects/datasynx-test/locations/global/keyRings/ring/cryptoKeys/primary' (HTTP 403, PERMISSION_DENIED).", e.Message);
        Assert.DoesNotContain("fake-token", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("projects/p/locations/global/keyRings/r/cryptoKeys/k")]
    [InlineData("projects/datasynx-test/locations/global/keyRings/r")]
    [InlineData("projects/datasynx-test/locations/global/keyRings/r/cryptoKeys/k/cryptoKeyVersions/1")]
    public void Key_names_are_checked(string name)
    {
        using var http = new HttpClient();
        Assert.Throws<ArgumentException>(() => new GcpKmsKeyProvider(new GcpKmsKeyProviderOptions { KeyName = name }, http, _ => Task.FromResult("t")));
    }

    [Fact]
    public void Crc32c_matches_the_published_check_value() =>
        Assert.Equal(0xE3069283L, FakeCloudKms.Crc32("123456789"u8.ToArray())); // the fake's own, independent of the adapter's, checks its requests
}

/// <summary>
/// An in-process stand-in for Cloud KMS's REST <c>encrypt</c> and <c>decrypt</c>: AES-256-GCM per key version with the
/// AAD bound, and the CRC32C checks the real service makes on requests and gives on replies.
/// </summary>
internal sealed class FakeCloudKms : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, SecretBytes> _keys = new(StringComparer.Ordinal);

    public enum Damaged
    {
        None,
        CiphertextCrc,
        NotVerified,
        PlaintextCrc,
    }

    public Damaged Damage { get; set; }

    public HttpStatusCode? Refuse { get; set; }

    public int CheckedRequestCrcs { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Authorization?.Parameter != "fake-token")
        {
            return Error(HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        }

        if (Refuse is { } refuse)
        {
            return Error(refuse, "PERMISSION_DENIED");
        }

        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var colon = path.LastIndexOf(':');
        var name = path[4..colon]; // after "/v1/"
        var op = path[(colon + 1)..];
        var body = (await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken))!;
        var aad = Convert.FromBase64String((string?)body["additionalAuthenticatedData"] ?? string.Empty);
        if (!Crc((string?)body["additionalAuthenticatedDataCrc32c"], aad))
        {
            return Error(HttpStatusCode.BadRequest, "INVALID_ARGUMENT");
        }

        var key = _keys.GetOrAdd(name, _ => SecretBytes.Random(32));
        if (op == "encrypt")
        {
            var plaintext = Convert.FromBase64String((string)body["plaintext"]!);
            if (!Crc((string?)body["plaintextCrc32c"], plaintext))
            {
                return Error(HttpStatusCode.BadRequest, "INVALID_ARGUMENT");
            }

            CheckedRequestCrcs += 2;
            var sealedKey = new byte[plaintext.Length + Aes256Gcm.Overhead];
            Aes256Gcm.Seal(key, plaintext, [.. System.Text.Encoding.UTF8.GetBytes(name), 0, .. aad], sealedKey);
            var crc = Crc32(sealedKey) + (Damage == Damaged.CiphertextCrc ? 1 : 0);
            return Json(new JsonObject
            {
                ["name"] = name + "/cryptoKeyVersions/1",
                ["ciphertext"] = Convert.ToBase64String(sealedKey),
                ["ciphertextCrc32c"] = crc.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["verifiedPlaintextCrc32c"] = Damage != Damaged.NotVerified,
                ["verifiedAdditionalAuthenticatedDataCrc32c"] = true,
            });
        }

        var ciphertext = Convert.FromBase64String((string)body["ciphertext"]!);
        if (!Crc((string?)body["ciphertextCrc32c"], ciphertext))
        {
            return Error(HttpStatusCode.BadRequest, "INVALID_ARGUMENT");
        }

        if (!Aes256Gcm.TryOpenSecret(key, ciphertext, [.. System.Text.Encoding.UTF8.GetBytes(name), 0, .. aad], out var opened))
        {
            return Error(HttpStatusCode.BadRequest, "INVALID_ARGUMENT"); // "Decryption failed"
        }

        using (opened)
        {
            return Json(new JsonObject
            {
                ["plaintext"] = Convert.ToBase64String(opened.Span),
                ["plaintextCrc32c"] = (Crc32(opened.Span.ToArray()) + (Damage == Damaged.PlaintextCrc ? 1 : 0)).ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        }
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var k in _keys.Values)
        {
            k.Dispose();
        }

        base.Dispose(disposing);
    }

    private static bool Crc(string? sent, byte[] data) => sent is null || sent == Crc32(data).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static long Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0x82F63B78u ^ (crc >> 1) : crc >> 1;
            }
        }

        return ~crc;
    }

    private static HttpResponseMessage Json(JsonObject body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static HttpResponseMessage Error(HttpStatusCode status, string code) =>
        new(status) { Content = JsonContent.Create(new JsonObject { ["error"] = new JsonObject { ["code"] = (int)status, ["status"] = code } }) };
}
