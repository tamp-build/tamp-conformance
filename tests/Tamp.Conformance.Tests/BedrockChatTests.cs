using System.Net;
using System.Net.Http;
using Tamp.Conformance;
using Tamp.Conformance.Bedrock;
using Xunit;

namespace Tamp.Conformance.Tests;

public sealed class BedrockChatTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Url;
        public string? WireUrl;   // AbsoluteUri: the escaped form HttpClient sends
        public HttpMethod? Method;
        public string? Authorization;
        public string? AmzDate;
        public string? Body;
        private readonly string _json;
        private readonly HttpStatusCode _status;
        public CapturingHandler(string json, HttpStatusCode status = HttpStatusCode.OK) { _json = json; _status = status; }
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri?.ToString();
            WireUrl = request.RequestUri?.AbsoluteUri;
            Method = request.Method;
            Authorization = request.Headers.TryGetValues("Authorization", out var a) ? string.Join("", a) : null;
            AmzDate = request.Headers.TryGetValues("x-amz-date", out var d) ? string.Join("", d) : null;
            Body = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            return new HttpResponseMessage(_status) { Content = new StringContent(_json) };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));
    }

    private static AwsSigV4.Credentials Creds() => new()
    {
        AccessKeyId = "AKIDEXAMPLE",
        SecretKey = TestSecrets.Key("wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY"),
        Region = "us-east-1",
    };

    [Fact]
    public void Complete_Posts_Signed_InvokeModel_And_Parses_Text()
    {
        var handler = new CapturingHandler("""{"content":[{"type":"text","text":"hello from claude"}]}""");
        using var http = new HttpClient(handler);
        var config = new ModelConfig { ModelId = "anthropic.claude-3-5-sonnet-20240620-v1:0", MaxTokens = 512 };
        var chat = new BedrockChat(Creds(), config, http, clock: () => new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero));

        var text = chat.Complete("you are a rule extractor", "extract rules");

        Assert.Equal("hello from claude", text);
        Assert.Equal(HttpMethod.Post, handler.Method);
        // model id is a path segment; the ":0" version suffix must be percent-encoded
        Assert.Equal("https://bedrock-runtime.us-east-1.amazonaws.com/model/anthropic.claude-3-5-sonnet-20240620-v1%3A0/invoke", handler.Url);
        Assert.Contains("\"anthropic_version\":\"bedrock-2023-05-31\"", handler.Body);
        Assert.Contains("\"max_tokens\":512", handler.Body);
        Assert.Contains("extract rules", handler.Body);
        Assert.DoesNotContain("temperature", handler.Body);                 // null by default → dropped (opus-style models reject it)
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/", handler.Authorization);
        Assert.Contains("/us-east-1/bedrock/aws4_request", handler.Authorization);
        Assert.Contains("SignedHeaders=content-type;host;x-amz-content-sha256;x-amz-date", handler.Authorization);
        Assert.Equal("20260929T120000Z", handler.AmzDate);
        Assert.Equal("bedrock/anthropic.claude-3-5-sonnet-20240620-v1:0", chat.ModelId);
    }

    // Each signature is what botocore 1.45.9 (SigV4Auth) computes for the same request: key AKIDEXAMPLE, us-east-1,
    // service bedrock, 2026-09-29T12:00:00Z, the headers BedrockChat signs and the body asserted below. The URL is
    // what botocore's bedrock-runtime client sends for the id. Not checked against a live Bedrock endpoint.
    [Theory]
    [InlineData("anthropic.claude-v2", null, "anthropic.claude-v2",
        "bd7c490ca4e6c9ecfd5c8e4de93a4cda1e9057b274640b37f0b4365f79a59102")]
    [InlineData("anthropic.claude-3-5-sonnet-20240620-v1:0", null, "anthropic.claude-3-5-sonnet-20240620-v1%3A0",
        "f99fd7662332527210108d5060fdf8b6ae006310699069243ec9042d63901384")]
    [InlineData("us.anthropic.claude-3-5-sonnet-20240620-v1:0", null, "us.anthropic.claude-3-5-sonnet-20240620-v1%3A0",
        "85ce0053e41a8257a2f32c0573f269af99bf66697e43c714c1d221437695ab0b")]
    [InlineData("arn:aws:bedrock:us-east-1:123456789012:inference-profile/us.anthropic.claude-3-5-sonnet-20240620-v1:0", null,
        "arn%3Aaws%3Abedrock%3Aus-east-1%3A123456789012%3Ainference-profile%2Fus.anthropic.claude-3-5-sonnet-20240620-v1%3A0",
        "1351d31cd0dd87934990ecd25ed98b6ccc2a971305362cef45b1733e5588895c")]
    [InlineData("anthropic.claude-v2", "FQoGZXIvYXdzEXAMPLE+token/with==chars", "anthropic.claude-v2",
        "aa1432861c22582d95bb94bf70151186a4af960233dcd4c22541411ddcde0b7b")]
    [InlineData("anthropic.claude-3-5-sonnet-20240620-v1:0", "FQoGZXIvYXdzEXAMPLE+token/with==chars", "anthropic.claude-3-5-sonnet-20240620-v1%3A0",
        "845ccab5a49c332f02fddd7d2f21c73c32a063ae4f6cdee87a1aa7a4f9ddae3a")]
    public void Signature_Equals_Botocores_For_The_Same_Request(string modelId, string? token, string pathSegment, string signature)
    {
        var handler = new CapturingHandler("""{"content":[]}""");
        using var http = new HttpClient(handler);
        var creds = token is null ? Creds() : Creds() with { Token = TestSecrets.Key(token) };

        new BedrockChat(creds, new ModelConfig { ModelId = modelId, MaxTokens = 512 }, http, () => SignedAt).Complete("sys", "user");

        Assert.Equal($"https://bedrock-runtime.us-east-1.amazonaws.com/model/{pathSegment}/invoke", handler.WireUrl);
        // the vectors hold for these exact bytes; if the request body changes on purpose, recompute them with botocore
        Assert.Equal("""{"anthropic_version":"bedrock-2023-05-31","max_tokens":512,"system":"sys","messages":[{"role":"user","content":"user"}]}""", handler.Body);
        var signedHeaders = "content-type;host;x-amz-content-sha256;x-amz-date" + (token is null ? "" : ";x-amz-security-token");
        Assert.Equal(
            $"AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20260929/us-east-1/bedrock/aws4_request, SignedHeaders={signedHeaders}, Signature={signature}",
            handler.Authorization);
    }

    [Fact]
    public void Endpoint_With_A_Port_Is_Signed_With_The_Port_In_Host()
    {
        var handler = new CapturingHandler("""{"content":[]}""");
        using var http = new HttpClient(handler);
        var config = new ModelConfig { ModelId = "anthropic.claude-v2", MaxTokens = 512, Endpoint = "https://localhost:8443" };

        new BedrockChat(Creds(), config, http, () => SignedAt).Complete("sys", "user");

        // botocore 1.45.9, host:localhost:8443
        Assert.EndsWith("Signature=9b72ce46d15297accd60b6ed213b85bf025b8783c8758d93b911aed9a45380e6", handler.Authorization);
    }

    private static readonly DateTimeOffset SignedAt = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Endpoint_Override_Is_Honored_For_Govcloud()
    {
        var handler = new CapturingHandler("""{"content":[]}""");
        using var http = new HttpClient(handler);
        var config = new ModelConfig { ModelId = "anthropic.claude-3-haiku-20240307-v1:0", MaxTokens = 100, Endpoint = "https://bedrock-runtime.us-gov-west-1.amazonaws.com" };
        new BedrockChat(Creds() with { Region = "us-gov-west-1" }, config, http).Complete("s", "u");
        Assert.StartsWith("https://bedrock-runtime.us-gov-west-1.amazonaws.com/model/", handler.Url);
    }

    [Fact]
    public void Session_Token_Adds_Security_Token_To_Signed_Headers()
    {
        var handler = new CapturingHandler("""{"content":[]}""");
        using var http = new HttpClient(handler);
        var config = new ModelConfig { ModelId = "m", MaxTokens = 10 };
        new BedrockChat(Creds() with { Token = TestSecrets.Key("FQoGZ...session") }, config, http).Complete("s", "u");
        Assert.Contains("x-amz-security-token", handler.Authorization);      // temporary creds signed correctly
    }
}
