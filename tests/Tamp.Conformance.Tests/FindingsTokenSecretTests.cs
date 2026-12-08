using System.IO;
using System.Net;
using System.Net.Http;
using Xunit;

namespace Tamp.Conformance.Tests;

/// <summary>
/// #35: every findings client takes the ingest token as a <see cref="Secret"/>. The obsolete string forms still
/// work, and a custom client that implements only the string members still receives the token through the
/// interfaces' default <see cref="Secret"/> members.
/// </summary>
public sealed class FindingsTokenSecretTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Authorization;
        private readonly string _json;
        public CapturingHandler(string json) => _json = json;
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_json) };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));
    }

    private const string Counts = """{"accepted":1,"skipped":0}""";
    private const string Compliance = """{"framework":{"id":"soc2","name":"SOC 2"}}""";
    private const string Zt = """{"model":{"name":"CISA ZTMM","version":"2.0","pillars":[]},"targets":[]}""";

#pragma warning disable CS0618 // the soft-landing string overloads are what these tests exercise
    [Fact]
    public void Obsolete_String_Overloads_Still_Send_The_Token_As_Bearer()
    {
        var h = new CapturingHandler(Counts);
        using (var http = new HttpClient(h))
        {
            new FindingsDiagnosticsClient(http).PostNdjson("https://f", "prj_diag", "{}");
            Assert.Equal("Bearer prj_diag", h.Authorization);
        }

        h = new CapturingHandler(Counts);
        using (var http = new HttpClient(h))
        {
            var client = new FindingsEvidenceClient(http);
            client.PostNdjson("https://f", "prj_ev", "{}");
            Assert.Equal("Bearer prj_ev", h.Authorization);

            var file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, "{}");
                client.PostEventsFile("https://f", "prj_file", file);
                Assert.Equal("Bearer prj_file", h.Authorization);
            }
            finally { File.Delete(file); }
        }

        h = new CapturingHandler(Zt);
        using (var http = new HttpClient(h))
        {
            new FindingsZtProfileClient(http).Get("https://f", "prj_zt");
            Assert.Equal("Bearer prj_zt", h.Authorization);
        }

        h = new CapturingHandler(Compliance);
        using (var http = new HttpClient(h))
        {
            var client = new FindingsComplianceProfileClient(http);
            client.Get("https://f", "prj_cp");
            Assert.Equal("Bearer prj_cp", h.Authorization);

            ControlProfileSource.FromFindings("https://f", "prj_src", client).Resolve();
            Assert.Equal("Bearer prj_src", h.Authorization);
        }

        h = new CapturingHandler("""{"rules":[]}""");
        using (var http = new HttpClient(h))
        {
            var client = new FindingsAdrRulesClient(http);
            Assert.Empty(client.FetchActive("https://f", "prj_rules"));
            Assert.Equal("Bearer prj_rules", h.Authorization);
        }
    }
#pragma warning restore CS0618

    [Fact]
    public void Evidence_File_Overload_Takes_A_Secret()
    {
        var h = new CapturingHandler(Counts);
        using var http = new HttpClient(h);
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "{}");
            Assert.Equal(1, new FindingsEvidenceClient(http).PostEventsFile("https://f", TestSecrets.Key("prj_file"), file).Accepted);
            Assert.Equal("Bearer prj_file", h.Authorization);
        }
        finally { File.Delete(file); }
    }

    // ---- custom clients written against the string members only ----

    private sealed class StringOnlyDiagnostics : IDiagnosticsIngestClient
    {
        public string? Token;
        public DiagnosticsIngestResult PostNdjson(string endpoint, string ingestToken, string ndjson) { Token = ingestToken; return new(); }
    }

    private sealed class StringOnlyEvidence : IEvidenceIngestClient
    {
        public string? Token;
        public IngestResult PostNdjson(string endpoint, string ingestToken, string ndjson) { Token = ingestToken; return new(); }
    }

    private sealed class StringOnlyZt : IZtProfileClient
    {
        public string? Token;
        public ZtProfile? Get(string endpoint, string ingestToken) { Token = ingestToken; return null; }
    }

    private sealed class StringOnlyCompliance : IComplianceProfileClient
    {
        public string? Token;
        public ComplianceProfile Get(string endpoint, string ingestToken)
        {
            Token = ingestToken;
            return new ComplianceProfile { Framework = new FrameworkInfo { Id = "soc2", Name = "SOC 2" } };
        }
    }

    [Fact]
    public void Secret_Members_Bridge_To_Clients_That_Implement_Only_The_String_Ones()
    {
        var diag = new StringOnlyDiagnostics();
        ((IDiagnosticsIngestClient)diag).PostNdjson("https://f", TestSecrets.Key("t-diag"), "{}");
        Assert.Equal("t-diag", diag.Token);

        var ev = new StringOnlyEvidence();
        ((IEvidenceIngestClient)ev).PostNdjson("https://f", TestSecrets.Key("t-ev"), "{}");
        Assert.Equal("t-ev", ev.Token);

        var zt = new StringOnlyZt();
        Assert.Null(((IZtProfileClient)zt).Get("https://f", TestSecrets.Key("t-zt")));
        Assert.Equal("t-zt", zt.Token);

        var cp = new StringOnlyCompliance();
        Assert.Equal("SOC 2", ControlProfileSource.FromFindings("https://f", TestSecrets.Key("t-cp"), cp).Resolve().Framework);
        Assert.Equal("t-cp", cp.Token);
    }

    [Fact]
    public void FromFindings_Rejects_A_Null_Secret()
        => Assert.Throws<ArgumentNullException>(() => ControlProfileSource.FromFindings("https://f", (Secret)null!));
}
