using System.Net.Http;
using System.Text.Json;

namespace Tamp.Conformance;

/// <summary>
/// HTTP <see cref="IComplianceProfileClient"/> against tamp-findings'
/// <c>GET {endpoint}/projects/self/compliance-profile</c> (findings' ingest/gate surface is un-prefixed;
/// versioning lives in the response body), authenticated with the project ingest token (<c>prj_…</c>) as a
/// bearer credential. Read-only; the token never leaves the request header.
/// </summary>
public sealed class FindingsComplianceProfileClient : IComplianceProfileClient, IDisposable
{
    private const string Path = "/projects/self/compliance-profile";
    private readonly HttpClient _http;

    public FindingsComplianceProfileClient(HttpClient? http = null) => _http = http ?? new HttpClient();

    /// <summary>Fetch with a plain-string token. Superseded by the <see cref="Secret"/> overload.</summary>
    [Obsolete("Pass the ingest token as a Tamp.Secret (core ADR 0005) so it stays redacted. This string overload will be removed in a future minor version.")]
    public ComplianceProfile Get(string endpoint, string ingestToken) => Get(endpoint, FindingsAuth.Wrap(ingestToken));

    /// <inheritdoc cref="IComplianceProfileClient.Get(string, Secret)"/>
    public ComplianceProfile Get(string endpoint, Secret ingestToken)
    {
        var url = endpoint.TrimEnd('/') + Path;
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        FindingsAuth.Authorize(req, ingestToken);

        using var resp = _http.Send(req);
        var payload = new StreamReader(resp.Content.ReadAsStream()).ReadToEnd();
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"tamp-findings compliance-profile {(int)resp.StatusCode}: {payload}");

        return JsonSerializer.Deserialize<ComplianceProfile>(payload, JsonOpts)
               ?? throw new FormatException("compliance-profile returned no parseable body.");
    }

    public void Dispose() => _http.Dispose();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}
