using System.Globalization;
using System.Net.Http;
using Tamp.Conformance.Bedrock;
using Xunit;

namespace Tamp.Conformance.Tests;

public sealed class AwsSigV4Tests
{
    [Fact]
    public void SigningKey_Matches_Aws_Documented_Vector()
    {
        // AWS docs "deriving the signing key for SigV4": secret/date/region/service → known signing key.
        var key = AwsSigV4.SigningKey(
            "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY", "20120215", "us-east-1", "iam");
        var hex = string.Concat(key.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        Assert.Equal("f4780e2d9f65fa895f9c67b32ce1baf0b0d8a43505a000a1a9e090d414db404d", hex);
    }

    [Fact]
    public void SigningKey_Is_Deterministic_And_Sensitive_To_Inputs()
    {
        byte[] K(string d, string r, string s) => AwsSigV4.SigningKey("secret", d, r, s);
        Assert.Equal(K("20260101", "us-east-1", "bedrock"), K("20260101", "us-east-1", "bedrock")); // deterministic
        Assert.NotEqual(K("20260101", "us-east-1", "bedrock"), K("20260102", "us-east-1", "bedrock")); // date
        Assert.NotEqual(K("20260101", "us-east-1", "bedrock"), K("20260101", "us-west-2", "bedrock")); // region
        Assert.Equal(32, K("20260101", "us-east-1", "bedrock").Length); // HMAC-SHA256
    }

    [Theory]
    [InlineData("anthropic.claude-3-5-sonnet-20240620-v1:0", "anthropic.claude-3-5-sonnet-20240620-v1%3A0")]
    [InlineData("a b", "a%20b")]
    [InlineData("keep-._~", "keep-._~")]   // RFC 3986 unreserved untouched
    public void EncodePathSegment_Percent_Encodes_Reserved_Chars(string input, string expected)
        => Assert.Equal(expected, AwsSigV4.EncodePathSegment(input));

    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    private static HttpRequestMessage SignedRequest(AwsSigV4.Credentials creds)
    {
        var body = System.Text.Encoding.UTF8.GetBytes("{}");
        var req = new HttpRequestMessage(HttpMethod.Post, "https://bedrock-runtime.us-east-1.amazonaws.com/model/m/invoke")
        {
            Content = new ByteArrayContent(body),
        };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        AwsSigV4.Sign(req, body, "bedrock", creds, Now);
        return req;
    }

    private static string Header(HttpRequestMessage req, string name)
        => req.Headers.TryGetValues(name, out var v) ? string.Concat(v) : "";

    [Fact]
    public void Secret_Credentials_Sign_Exactly_Like_The_Obsolete_String_Ones()
    {
        var secret = new AwsSigV4.Credentials
        {
            AccessKeyId = "AKIDEXAMPLE", Region = "us-east-1",
            SecretKey = TestSecrets.Key("wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY"), Token = TestSecrets.Key("session-tok"),
        };
#pragma warning disable CS0618 // the soft-landing properties under test
        var legacy = new AwsSigV4.Credentials
        {
            AccessKeyId = "AKIDEXAMPLE", Region = "us-east-1",
            SecretAccessKey = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY", SessionToken = "session-tok",
        };
        Assert.Equal("session-tok", legacy.SessionToken);                // the obsolete getters still read back
#pragma warning restore CS0618

        var a = SignedRequest(secret);
        var b = SignedRequest(legacy);

        Assert.Equal(Header(b, "Authorization"), Header(a, "Authorization"));
        Assert.Equal("session-tok", Header(a, "x-amz-security-token"));   // the token is revealed into its header
        Assert.Contains("x-amz-security-token", Header(a, "Authorization"));
    }

    private const string DefaultHeaders = "content-type;host;x-amz-content-sha256;x-amz-date";

    // Signatures computed by botocore 1.45.9: SigV4Auth (S3SigV4Auth for s3), key AKIDEXAMPLE, us-east-1,
    // 2026-09-29T12:00:00Z, body "{}".
    [Theory]
    [InlineData("bedrock", "", "481bf4c4ae00c4a0fc578eb8e6ead9cf2db02932b48fbbef3ffd28ca0be1fc32")]                                  // empty path signs as "/"
    [InlineData("bedrock", "/a b/\u1234/x", "9e298ae7bf6328305b21e15d78cfad77b772fd2a076466f85414d857d60b2458")]                    // %20 -> %2520
    [InlineData("bedrock", "/a!$&'()*+,;=@/x", "340ecad1cfe07eaea01080f3721af8dd9242d5af98176dd395ac4d257b3cb320")]                 // Uri leaves these; AWS encodes them
    [InlineData("bedrock", "//a//b/", "7d5ceadd85a1df14e972fe83a748e1fa6e9c06f97e369aa307cd956522f25948")]                          // empty segments dropped
    [InlineData("bedrock", "/a/../b/./c", "7930582d62eb128fbd6e7b4fe6013e9529d84590852fb77908d02ad0b30273b1")]
    [InlineData("bedrock", "/?Param-3=Value3&Param=Value2&%E1%88%B4=Value1", "eb9bae0d370dd6db835ae8143e59ef415a58f31ab092d601ec4614c6b6d173e5")]
    [InlineData("bedrock", "/?p=z&p=a&Q", "baf5aa18da407637b068073b484bae95136aaf595e9d31979b996faf1c205dbc")]                      // equal keys sort by value
    [InlineData("s3", "/bucket/a%3Ab//c", "f8677e70ff187ac63343e3567665b27439e94db855c1e21e701679bbc405a270")]                      // S3 alone signs the path as sent
    public void Path_And_Query_Are_Signed_Like_Botocore(string service, string pathAndQuery, string signature)
        => Assert.Equal(Expected(service, DefaultHeaders, signature), Authorization(service, "POST", pathAndQuery, "{}", "application/json"));

    [Theory]
    [InlineData("GET", null, null, "host;x-amz-content-sha256;x-amz-date", "20b732295cbff74d066422c7909ce4c90d01fe0768272a395d30055024988663")]
    [InlineData("POST", "{}", null, "host;x-amz-content-sha256;x-amz-date", "2b7eb8024b4735d5e6d298e04d98b2b24cbc134f7def5753e77e95533f43bd87")]
    [InlineData("POST", "{}", "application/json;  charset=utf-8", DefaultHeaders, "e92d48c40223f7e35467967f77a373db0d48a48250bfe1bf3becbb04dee2625c")]
    public void Method_And_Content_Type_Are_Signed_As_Sent(string method, string? body, string? contentType, string signedHeaders, string signature)
        => Assert.Equal(Expected("bedrock", signedHeaders, signature), Authorization("bedrock", method, "/x", body, contentType));

    [Fact]
    public void Header_Values_Are_Trimmed_And_Inner_Spaces_Collapsed_In_The_Signature()
        => Assert.Equal(
            Expected("bedrock", DefaultHeaders + ";x-amz-security-token", "a3bff088e66a7ebe77355683ce96b59b9e8e0f1512be2d2016ad6911c6b8dc65"),
            Authorization("bedrock", "POST", "/x", "{}", "application/json", token: " tok  en "));

    [Fact]
    public void Amz_Headers_Set_By_The_Caller_Are_Signed()
        => Assert.Equal(
            Expected("bedrock", DefaultHeaders + ";x-amz-target", "c8e6a8f52dace3f79eecec2c61b73b00f57cea8d5604ed4c03c2ebf73e70490d"),
            Authorization("bedrock", "POST", "/x", "{}", "application/json", prepare: r => r.Headers.Add("X-Amz-Target", "A.B")));

    [Fact]
    public void Signing_Again_Replaces_The_First_Signature()
    {
        var once = Authorization("bedrock", "POST", "/x", "{}", "application/json");
        var twice = Authorization("bedrock", "POST", "/x", "{}", "application/json",
            prepare: r => AwsSigV4.Sign(r, "{}"u8.ToArray(), "bedrock", ExampleCreds(null), Now.AddMinutes(-20)));
        Assert.Equal(once, twice);
    }

    private static string Expected(string service, string signedHeaders, string signature)
        => $"AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20260929/us-east-1/{service}/aws4_request, SignedHeaders={signedHeaders}, Signature={signature}";

    private static AwsSigV4.Credentials ExampleCreds(string? token) => new()
    {
        AccessKeyId = "AKIDEXAMPLE", Region = "us-east-1",
        SecretKey = TestSecrets.Key("wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY"),
        Token = token is null ? null : TestSecrets.Key(token),
    };

    private static string Authorization(
        string service, string method, string pathAndQuery, string? body, string? contentType,
        string? token = null, Action<HttpRequestMessage>? prepare = null)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(body ?? "");
        using var req = new HttpRequestMessage(new HttpMethod(method), "https://example.amazonaws.com" + pathAndQuery);
        if (body is not null)
        {
            req.Content = new ByteArrayContent(bytes);
            if (contentType is not null)
                req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
        prepare?.Invoke(req);
        AwsSigV4.Sign(req, bytes, service, ExampleCreds(token), Now);
        return Header(req, "Authorization");
    }

    [Fact]
    public void Credentials_ToString_Redacts_The_Key_And_Token()
    {
        var creds = new AwsSigV4.Credentials
        {
            AccessKeyId = "AKIDEXAMPLE", Region = "us-east-1",
            SecretKey = TestSecrets.Key("super-secret-key"), Token = TestSecrets.Key("super-secret-token"),
        };

        var text = creds.ToString();

        Assert.DoesNotContain("super-secret-key", text);
        Assert.DoesNotContain("super-secret-token", text);
        Assert.Contains("AKIDEXAMPLE", text);
        Assert.Contains("<Secret:", text);
    }

    [Fact]
    public void Signing_Without_A_Secret_Key_Throws()
    {
        var creds = new AwsSigV4.Credentials { AccessKeyId = "AKIDEXAMPLE", Region = "us-east-1" };
        var ex = Assert.Throws<InvalidOperationException>(() => SignedRequest(creds));
        Assert.Contains("SecretKey", ex.Message);
    }
}
