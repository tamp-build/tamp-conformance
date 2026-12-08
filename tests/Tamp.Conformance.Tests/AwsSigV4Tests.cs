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
