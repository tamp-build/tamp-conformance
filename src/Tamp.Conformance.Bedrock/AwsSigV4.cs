using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Tamp.Conformance.Bedrock;

/// <summary>
/// AWS Signature Version 4 request signing — the minimum needed to call an AWS JSON endpoint over
/// <see cref="HttpClient"/> without the AWS SDK, so the Bedrock adapter stays a thin, dependency-free shim
/// like its Anthropic / OpenAI-compatible siblings. Implements the documented algorithm (canonical request →
/// string-to-sign → HMAC signing-key chain → <c>Authorization</c> header) for a request with an in-memory body.
/// The secret key and session token are <see cref="Secret"/>s (core ADR 0005): the key is revealed only to derive the
/// per-request signing key, the token only into the <c>x-amz-security-token</c> header. Neither is logged or emitted.
/// </summary>
public static class AwsSigV4
{
    private const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>
    /// Credentials + region for signing. <see cref="SecretKey"/> is required; <see cref="Token"/> is set only for
    /// temporary (STS/role) credentials. (The names follow the AWS SDK's <c>ImmutableCredentials</c>.) The record's
    /// <c>ToString</c> prints the secrets redacted.
    /// </summary>
    public sealed record Credentials
    {
        public required string AccessKeyId { get; init; }

        /// <summary>The secret access key. Revealed only to derive the SigV4 signing key.</summary>
        public Secret? SecretKey { get; init; }

        /// <summary>The session token for temporary credentials, or null. Revealed only into the <c>x-amz-security-token</c> header and its signed form.</summary>
        public Secret? Token { get; init; }

        public required string Region { get; init; }

        /// <summary>The secret access key as a plain string. Superseded by <see cref="SecretKey"/>.</summary>
        [Obsolete("Set SecretKey (a Tamp.Secret, core ADR 0005) instead, so the key stays redacted. This string property will be removed in a future minor version.")]
        public string SecretAccessKey
        {
#pragma warning disable TAMP004 // back-compat read of the obsolete string form
            get => SecretKey?.Reveal() ?? string.Empty;
#pragma warning restore TAMP004
            init => SecretKey = new Secret("AWS_SECRET_ACCESS_KEY", value);
        }

        /// <summary>The session token as a plain string. Superseded by <see cref="Token"/>.</summary>
        [Obsolete("Set Token (a Tamp.Secret, core ADR 0005) instead, so the token stays redacted. This string property will be removed in a future minor version.")]
        public string? SessionToken
        {
#pragma warning disable TAMP004 // back-compat read of the obsolete string form
            get => Token?.Reveal();
#pragma warning restore TAMP004
            init => Token = string.IsNullOrEmpty(value) ? null : new Secret("AWS_SESSION_TOKEN", value);
        }

        // Print only the non-secret members and the redacted Secrets; the generated form would print the
        // obsolete string properties, i.e. the raw key.
        private bool PrintMembers(StringBuilder builder)
        {
            builder.Append("AccessKeyId = ").Append(AccessKeyId)
                .Append(", SecretKey = ").Append(SecretKey)
                .Append(", Token = ").Append(Token)
                .Append(", Region = ").Append(Region);
            return true;
        }
    }

    /// <summary>
    /// Sign <paramref name="request"/> in place: computes the payload hash, adds the SigV4 headers
    /// (<c>x-amz-date</c>, <c>x-amz-content-sha256</c>, <c>x-amz-security-token</c> when a session token is
    /// present) and the <c>Authorization</c> header. <paramref name="service"/> is e.g. <c>bedrock</c>.
    /// <paramref name="nowUtc"/> is injectable for deterministic tests.
    /// <para>
    /// The request URI must be the one that is sent, percent-encoded once. AWS signs the path encoded a second time
    /// (<c>%3A</c> as <c>%253A</c>) for every service except Amazon S3; this method does that, so callers must not.
    /// Query names and values must already be fully percent-encoded. The signature covers <c>host</c>,
    /// <c>content-type</c> when the request has one, and every <c>x-amz-*</c> header present when this is called.
    /// </para>
    /// </summary>
    public static void Sign(HttpRequestMessage request, byte[] payload, string service, Credentials creds, DateTimeOffset nowUtc)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("Request URI is required for signing.");
        var secretKey = creds.SecretKey ?? throw new InvalidOperationException("AwsSigV4.Credentials.SecretKey is required for signing.");
        // The two places the credentials leave their Secrets: the security-token header and the signing-key derivation.
#pragma warning disable TAMP004
        var sessionToken = creds.Token?.Reveal();
#pragma warning restore TAMP004
        var amzDate = nowUtc.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var dateStamp = nowUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var payloadHash = Hex(Sha256(payload));

        SetHeader(request, "x-amz-date", amzDate);
        SetHeader(request, "x-amz-content-sha256", payloadHash);
        if (!string.IsNullOrEmpty(sessionToken))
            SetHeader(request, "x-amz-security-token", sessionToken);

        // Canonical headers MUST be sorted by lowercase name. AWS requires host, content-type if the request has one,
        // and every x-amz-* header; anything else (Accept) may stay unsigned.
        var signed = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = request.Headers.Host ?? uri.Authority,   // what HttpClient sends: the port only when it is not the default
        };
        if (request.Content?.Headers.ContentType is { } contentType)
            signed["content-type"] = CanonicalHeaderValue(contentType.ToString());
        foreach (var header in request.Headers)
        {
            var name = header.Key.ToLowerInvariant();
            if (name.StartsWith("x-amz-", StringComparison.Ordinal))
                signed[name] = string.Join(",", header.Value.Select(CanonicalHeaderValue));
        }

        var signedHeaderNames = string.Join(";", signed.Keys);
        var canonicalHeaders = new StringBuilder();
        foreach (var kv in signed)
            canonicalHeaders.Append(kv.Key).Append(':').Append(kv.Value).Append('\n');

        var canonicalRequest = new StringBuilder()
            .Append(request.Method.Method.ToUpperInvariant()).Append('\n')
            .Append(CanonicalPath(uri, service)).Append('\n')
            .Append(CanonicalQuery(uri)).Append('\n')
            .Append(canonicalHeaders).Append('\n')
            .Append(signedHeaderNames).Append('\n')
            .Append(payloadHash)
            .ToString();

        var scope = $"{dateStamp}/{creds.Region}/{service}/aws4_request";
        var stringToSign = new StringBuilder()
            .Append(Algorithm).Append('\n')
            .Append(amzDate).Append('\n')
            .Append(scope).Append('\n')
            .Append(Hex(Sha256(Encoding.UTF8.GetBytes(canonicalRequest))))
            .ToString();

#pragma warning disable TAMP004
        var signingKey = SigningKey(secretKey.Reveal(), dateStamp, creds.Region, service);
#pragma warning restore TAMP004
        var signature = Hex(HmacSha256(signingKey, Encoding.UTF8.GetBytes(stringToSign)));

        var authorization =
            $"{Algorithm} Credential={creds.AccessKeyId}/{scope}, SignedHeaders={signedHeaderNames}, Signature={signature}";
        SetHeader(request, "Authorization", authorization);
    }

    /// <summary>The SigV4 signing-key HMAC chain: kSecret → kDate → kRegion → kService → kSigning. Exposed for testing against AWS's documented vector.</summary>
    public static byte[] SigningKey(string secretKey, string dateStamp, string region, string service)
    {
        var kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretKey), Encoding.UTF8.GetBytes(dateStamp));
        var kRegion = HmacSha256(kDate, Encoding.UTF8.GetBytes(region));
        var kService = HmacSha256(kRegion, Encoding.UTF8.GetBytes(service));
        return HmacSha256(kService, Encoding.UTF8.GetBytes("aws4_request"));
    }

    private static void SetHeader(HttpRequestMessage request, string name, string value)
    {
        request.Headers.Remove(name);
        request.Headers.TryAddWithoutValidation(name, value);
    }

    // SigV4 "Trimall": no outer whitespace, and inner runs collapsed to one space.
    private static string CanonicalHeaderValue(string value)
        => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // AWS computes the signature over the path as it arrived, URI-encoded again, with empty segments dropped (Uri has
    // already resolved "." and ".."). So a model id's ":" is %3A on the wire and %253A here. Amazon S3 alone signs the
    // path exactly as sent.
    private static string CanonicalPath(Uri uri, string service)
    {
        var path = uri.AbsolutePath;
        if (service is "s3" or "s3express" or "s3-outposts" or "s3-object-lambda")
            return path;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return "/";
        return "/" + string.Join('/', segments.Select(EncodePathSegment)) + (path.EndsWith('/') ? "/" : "");
    }

    private static string CanonicalQuery(Uri uri)
    {
        var q = uri.Query.TrimStart('?');
        if (q.Length == 0) return string.Empty;
        // sort by key, then by value; Bedrock InvokeModel has no query params, so this is defensive/general.
        var pairs = q.Split('&').Select(p =>
        {
            var i = p.IndexOf('=');
            return i < 0 ? (Key: p, Val: "") : (Key: p[..i], Val: p[(i + 1)..]);
        }).OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Val, StringComparer.Ordinal);
        return string.Join("&", pairs.Select(p => $"{p.Key}={p.Val}"));
    }

    /// <summary>RFC 3986 URI-encode a single path segment (unreserved chars kept; everything else percent-encoded, uppercase hex). Used for the Bedrock model-id segment, whose <c>:</c> version suffix must become <c>%3A</c> (and an ARN's <c>/</c> <c>%2F</c>). The result goes into the request URL; <see cref="Sign"/> applies the second encoding the signature needs.</summary>
    public static string EncodePathSegment(string segment)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(segment))
        {
            var c = (char)b;
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || c == '-' || c == '.' || c == '_' || c == '~')
                sb.Append(c);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static byte[] Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
    }

    private static byte[] HmacSha256(byte[] key, byte[] data)
    {
        using var h = new HMACSHA256(key);
        return h.ComputeHash(data);
    }

    private static string Hex(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes)
            sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }
}
