using System.IO;
using System.Net;
using System.Net.Http;
using Tamp;
using Xunit;

namespace Tamp.Conformance.Tests;

public sealed class ConformanceRunnerTests : IDisposable
{
    private readonly AbsolutePath _root;
    private readonly ConformanceOptions _options;

    public ConformanceRunnerTests()
    {
        _root = AbsolutePath.Create(Path.Combine(Path.GetTempPath(), $"tamp-conf-run-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(_root.Value);
        _options = new ConformanceOptions { RepoRoot = _root, CommitSha = "abc123" };
    }

    public void Dispose() { try { Directory.Delete(_root.Value, recursive: true); } catch { /* best effort */ } }

    private AbsolutePath Write(string rel, string content)
    {
        var full = Path.Combine(_root.Value, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return AbsolutePath.Create(full);
    }

    // Fake extractor: emits one deterministic rule forbidding a floating version in csproj.
    private sealed class FakeExtractor : IRuleExtractor
    {
        public IReadOnlyList<AdrRule> Extract(string adrId, string adrText) => new[]
        {
            new AdrRule { Id = $"{adrId}-r1", Claim = "no floating versions", Kind = RuleKind.Deterministic, ForbiddenPattern = "Version=\"\\*\"", Scope = new[] { "**/*.csproj" }, ControlRefs = new[] { "CM-6" } },
        };
    }

    private sealed class FakeSemantic : ISemanticEvaluator
    {
        private readonly string _verdict;
        private readonly string? _resultModelId;
        public FakeSemantic(string verdict, string? modelId = null, string? resultModelId = null)
        {
            _verdict = verdict;
            ModelId = modelId;
            _resultModelId = resultModelId;
        }
        public string? ModelId { get; }
        public ConformanceResult Evaluate(AdrRuleSet set, AdrRule rule, IReadOnlyList<AbsolutePath> inScopeFiles) => new()
        {
            AdrRef = set.Adr, RuleId = rule.Id, Verdict = _verdict, Method = ConformanceMethod.Semantic, Blocks = _verdict != ConformanceVerdict.Pass,
            ModelId = _resultModelId,
        };
    }

    private sealed class CapturingSink : IBuildEventSink
    {
        public readonly List<BuildEvent> Events = new();
        public void Emit(BuildEvent e) { lock (Events) Events.Add(e); }
    }

    /// <summary>Run <paramref name="body"/> as a target so BuildEvents emits for real, and return the conformance payloads.</summary>
    private static List<ConformanceEvaluatedPayload> EmittedConformance(Action body)
    {
        var sink = new CapturingSink();
        var graph = new TargetGraph(new Dictionary<string, TargetSpec>
        {
            ["Check"] = new() { Name = "Check", Actions = new[] { body } },
        });
        new Executor(graph, output: TextWriter.Null, eventSink: sink).Run("Check");
        return sink.Events
            .Where(e => e.Type == BuildEventTypes.ConformanceEvaluated)
            .Select(e => (ConformanceEvaluatedPayload)e.Payload)
            .ToList();
    }

    private static AdrRuleWithRef SemanticRule(string adr = "0001") => new()
    {
        AdrRef = adr, Rule = new AdrRule { Id = $"{adr}-s1", Claim = "native UI only", Kind = RuleKind.Semantic, Scope = new[] { "**/*.cs" } },
    };

    private static AdrRuleWithRef DeterministicRule(string adr = "0002") => new()
    {
        AdrRef = adr, Rule = new AdrRule { Id = $"{adr}-r1", Claim = "no floating", ForbiddenPattern = "Version=\"\\*\"", Scope = new[] { "**/*.csproj" } },
    };

    [Fact]
    public void GenerateRules_Writes_A_RuleSet_Per_Adr_Into_The_Working_Tree()
    {
        Write("docs/adr/0001-first.md", "# ADR 0001\nno floating versions.\n");
        Write("docs/adr/0002-second.md", "# ADR 0002\nanother.\n");
        Write("docs/adr/README.md", "index — must be ignored");

        ConformanceRunner.GenerateRules(new FakeExtractor(), _options, extractedBy: "fake");

        Assert.True(File.Exists(RuleStore.RulesPath(_options.ResolvedRulesDir, "0001").Value));
        Assert.True(File.Exists(RuleStore.RulesPath(_options.ResolvedRulesDir, "0002").Value));
        Assert.False(File.Exists(RuleStore.RulesPath(_options.ResolvedRulesDir, "README").Value));
    }

    [Fact]
    public void Check_Fails_When_Code_Violates_A_Generated_Rule()
    {
        Write("docs/adr/0001-pins.md", "# ADR 0001\nexact pins only.\n");
        Write("src/App.csproj", "<Project>\n  <PackageReference Include=\"X\" Version=\"*\" />\n</Project>\n");
        ConformanceRunner.GenerateRules(new FakeExtractor(), _options);

        var result = ConformanceRunner.Check(_options);

        Assert.False(result.Passed);
        Assert.Equal(1, result.Fails);
        Assert.Contains(result.Results, r => r.Verdict == ConformanceVerdict.Fail && r.RuleId == "0001-r1");
    }

    [Fact]
    public void Check_Passes_When_Code_Honors_The_Rule()
    {
        Write("docs/adr/0001-pins.md", "# ADR 0001\nexact pins only.\n");
        Write("src/App.csproj", "<Project>\n  <PackageReference Include=\"X\" Version=\"1.2.3\" />\n</Project>\n");
        ConformanceRunner.GenerateRules(new FakeExtractor(), _options);

        Assert.True(ConformanceRunner.Check(_options).Passed);
    }

    [Fact]
    public void Missing_Rules_For_An_Adr_Is_Unknown_And_Blocks()
    {
        Write("docs/adr/0001-pins.md", "# ADR 0001\nexact pins.\n");   // no rules generated

        var result = ConformanceRunner.Check(_options);

        Assert.False(result.Passed);
        Assert.Contains(result.Results, r => r.RuleId == "rules-missing" && r.Verdict == ConformanceVerdict.Unknown);
    }

    [Fact]
    public void Stale_Rules_Are_Unknown_And_Block_And_Skip_Checking()
    {
        var adr = Write("docs/adr/0001-pins.md", "# ADR 0001\nexact pins.\n");
        ConformanceRunner.GenerateRules(new FakeExtractor(), _options);
        File.WriteAllText(adr.Value, "# ADR 0001\nCHANGED — pins plus something.\n");   // ADR edited, rules not refreshed

        var result = ConformanceRunner.Check(_options);

        Assert.False(result.Passed);
        Assert.Contains(result.Results, r => r.RuleId == "rules-stale" && r.Verdict == ConformanceVerdict.Unknown);
    }

    [Fact]
    public void Advisory_Mode_Never_Blocks_Even_On_A_Violation()
    {
        Write("docs/adr/0001-pins.md", "# ADR 0001\nexact pins.\n");
        Write("src/App.csproj", "<Project><PackageReference Version=\"*\" /></Project>");
        var advisory = _options with { Enforcing = false };
        ConformanceRunner.GenerateRules(new FakeExtractor(), advisory);

        var result = ConformanceRunner.Check(advisory);

        Assert.True(result.Passed);                 // advisory: reports, never blocks
        Assert.Equal(1, result.Fails);              // ...but the fail is still recorded
    }

    [Fact]
    public void CheckFetched_Runs_The_Findings_Ruleset_With_No_Local_Files_Or_Staleness_Gate()
    {
        // No ADRs and no committed .rules on disk — the fetched set IS the truth (findings is authoritative).
        Write("src/App.csproj", "<Project>\n  <PackageReference Include=\"X\" Version=\"*\" />\n</Project>\n");
        var fetched = new[]
        {
            new AdrRuleWithRef { AdrRef = "0001", Rule = new AdrRule { Id = "0001-r1", Claim = "no floating versions", ForbiddenPattern = "Version=\"\\*\"", Scope = new[] { "**/*.csproj" }, ZtPillar = "Data", ZtStage = 2 } },
        };

        var result = ConformanceRunner.CheckFetched(fetched, _options);

        Assert.False(result.Passed);                     // the fetched rule catches the floating version
        Assert.Equal(1, result.Fails);
        var fail = Assert.Single(result.Results, r => r.Verdict == ConformanceVerdict.Fail);
        Assert.Equal("0001-r1", fail.RuleId);
        Assert.Equal("Data", fail.ZtPillar);             // ZT overlay rides through the fetched path too
        Assert.DoesNotContain(result.Results, r => r.RuleId is "rules-missing" or "rules-stale");   // no local gates
    }

    [Fact]
    public void CheckFetched_Groups_A_Flat_Set_By_Adr()
    {
        Write("src/App.csproj", "<Project>\n  <PackageReference Include=\"X\" Version=\"1.2.3\" />\n</Project>\n");
        var fetched = new[]
        {
            new AdrRuleWithRef { AdrRef = "0001", Rule = new AdrRule { Id = "0001-r1", Claim = "no floating", ForbiddenPattern = "Version=\"\\*\"", Scope = new[] { "**/*.csproj" } } },
            new AdrRuleWithRef { AdrRef = "0002", Rule = new AdrRule { Id = "0002-r1", Claim = "no floating", ForbiddenPattern = "Version=\"\\*\"", Scope = new[] { "**/*.csproj" } } },
        };

        var result = ConformanceRunner.CheckFetched(fetched, _options);

        Assert.True(result.Passed);                       // exact pin honors both
        Assert.Equal(2, result.Results.Count);            // one verdict per fetched rule, across two ADRs
    }

    [Fact]
    public void Semantic_Rule_Uses_The_Evaluator_When_Present_Else_Unknown()
    {
        Write("docs/adr/0001-native.md", "# ADR 0001\nnative UI only.\n");
        var rulesPath = RuleStore.RulesPath(_options.ResolvedRulesDir, "0001");
        var set = new AdrRuleSet
        {
            Adr = "0001",
            SourceSha = AbsolutePath.Create(Path.Combine(_root.Value, "docs/adr/0001-native.md".Replace('/', Path.DirectorySeparatorChar))).Sha256(),
            Rules = new[] { new AdrRule { Id = "0001-r1", Claim = "native UI only", Kind = RuleKind.Semantic } },
        };
        RuleLoader.Save(set, rulesPath);

        Assert.Contains(ConformanceRunner.Check(_options).Results, r => r.RuleId == "0001-r1" && r.Verdict == ConformanceVerdict.Unknown);
        Assert.True(ConformanceRunner.Check(_options, new FakeSemantic(ConformanceVerdict.Pass)).Passed);
    }

    // ---- #30: a run with nothing to check is never a vacuous pass ----

    private static AdrRulesetFetch NotFound(string url = "https://findings.example/projects/self/adr-ruleset")
        => new() { Rules = Array.Empty<AdrRuleWithRef>(), Source = url, StatusCode = 404 };

    [Fact]
    public void CheckFetched_A_404_Fails_When_Enforcing_With_An_Unknown_Naming_Endpoint_And_Status()
    {
        var result = ConformanceRunner.CheckFetched(NotFound(), _options);

        Assert.False(result.Passed);
        var meta = Assert.Single(result.Results);
        Assert.Equal(ConformanceRunner.RunLevelAdrRef, meta.AdrRef);
        Assert.Equal(ConformanceRunner.RulesMissingRuleId, meta.RuleId);
        Assert.Equal(ConformanceVerdict.Unknown, meta.Verdict);
        Assert.True(meta.Blocks);
        Assert.Contains("https://findings.example/projects/self/adr-ruleset", meta.CodeEvidence);
        Assert.Contains("404", meta.CodeEvidence);
    }

    [Fact]
    public void CheckFetched_A_404_Reports_But_Passes_When_Advisory()
    {
        var result = ConformanceRunner.CheckFetched(NotFound(), _options with { Enforcing = false });

        Assert.True(result.Passed);                       // advisory: reported, never blocks
        Assert.Equal(1, result.Unknowns);                 // ...but the empty fetch is on the record
        Assert.False(Assert.Single(result.Results).Blocks);
    }

    [Fact]
    public void CheckFetched_An_Empty_200_Ruleset_Fails_When_Enforcing()
    {
        var fetch = new AdrRulesetFetch { Rules = Array.Empty<AdrRuleWithRef>(), Source = "https://f/projects/self/adr-ruleset", StatusCode = 200 };

        var result = ConformanceRunner.CheckFetched(fetch, _options);

        Assert.False(result.Passed);
        Assert.Contains("HTTP 200", Assert.Single(result.Results).CodeEvidence);
    }

    [Fact]
    public void CheckFetched_An_Empty_List_Fails_When_Enforcing()
    {
        // The list overload has no status to report, but an empty set still isn't a pass.
        var result = ConformanceRunner.CheckFetched(Array.Empty<AdrRuleWithRef>(), _options);

        Assert.False(result.Passed);
        Assert.Equal(ConformanceRunner.RulesMissingRuleId, Assert.Single(result.Results).RuleId);
    }

    [Fact]
    public void Check_With_No_Adrs_Fails_When_Enforcing_And_Passes_When_Advisory()
    {
        var enforcing = ConformanceRunner.Check(_options);
        var advisory = ConformanceRunner.Check(_options with { Enforcing = false });

        Assert.False(enforcing.Passed);
        var meta = Assert.Single(enforcing.Results);
        Assert.Equal(ConformanceRunner.RunLevelAdrRef, meta.AdrRef);
        Assert.Equal(ConformanceVerdict.Unknown, meta.Verdict);
        Assert.Contains("No ADRs found", meta.CodeEvidence);
        Assert.True(advisory.Passed);
        Assert.Equal(1, advisory.Unknowns);
    }

    [Fact]
    public void Check_With_Adrs_But_No_Rules_Fails_When_Enforcing()
    {
        var adr = Write("docs/adr/0001-process.md", "# ADR 0001\na process decision with nothing to check.\n");
        RuleLoader.Save(new AdrRuleSet { Adr = "0001", SourceSha = adr.Sha256(), Rules = Array.Empty<AdrRule>() },
            RuleStore.RulesPath(_options.ResolvedRulesDir, "0001"));

        var result = ConformanceRunner.Check(_options);

        Assert.False(result.Passed);
        Assert.Contains("have no rules to check", Assert.Single(result.Results).CodeEvidence);
    }

    [Fact]
    public void Gate_Throws_Naming_The_Endpoint_When_Findings_Answers_404()
    {
        var build = new FakeBuild(_options, new LegacyStore(rules: null));

        var ex = Assert.Throws<InvalidOperationException>(() => ConformanceGate.Run(build));

        Assert.Contains("1 unknown", ex.Message);
        Assert.Contains("https://findings.example", ex.Message);     // the reason is in the exception, not only the event
    }

    [Fact]
    public void Gate_Fetches_Over_Http_And_Reports_The_404_Status()
    {
        using var http = new HttpClient(new StatusHandler(HttpStatusCode.NotFound));
        var build = new FakeBuild(_options, new FindingsAdrRulesClient(http));

        var ex = Assert.Throws<InvalidOperationException>(() => ConformanceGate.Run(build));

        Assert.Contains("HTTP 404", ex.Message);
        Assert.Contains("https://findings.example/projects/self/adr-ruleset", ex.Message);
    }

    [Fact]
    public void Gate_Reports_But_Passes_A_404_When_Advisory()
    {
        using var http = new HttpClient(new StatusHandler(HttpStatusCode.NotFound));
        var build = new FakeBuild(_options with { Enforcing = false }, new FindingsAdrRulesClient(http));

        var result = ConformanceGate.Run(build);

        Assert.True(result.Passed);
        Assert.Equal(1, result.Unknowns);
    }

    [Fact]
    public void Gate_Still_Takes_The_Obsolete_String_Token()
    {
        // A build written against 0.5.0 overrides the string member; the integrated path must still run.
        var store = new LegacyStore(rules: new[] { DeterministicRule() });
        Write("src/App.csproj", "<Project><PackageReference Version=\"1.0.0\" /></Project>");

        var result = ConformanceGate.Run(new LegacyTokenBuild(_options, store));

        Assert.True(result.Passed);
        Assert.Equal("prj_legacy", store.SeenToken);
    }

    // ---- #31: semantic verdicts carry the model id ----

    [Fact]
    public void Semantic_Results_Carry_The_Evaluators_Model_Id()
    {
        Write("src/Ui.cs", "class Ui {}");

        var result = ConformanceRunner.CheckFetched(new[] { SemanticRule() }, _options, new FakeSemantic(ConformanceVerdict.Pass, modelId: "anthropic/claude-haiku-4-5"));

        Assert.Equal("anthropic/claude-haiku-4-5", Assert.Single(result.Results).ModelId);
    }

    [Fact]
    public void A_Model_Id_On_The_Result_Wins_Over_The_Evaluators()
    {
        Write("src/Ui.cs", "class Ui {}");

        var result = ConformanceRunner.CheckFetched(new[] { SemanticRule() }, _options,
            new FakeSemantic(ConformanceVerdict.Pass, modelId: "evaluator/default", resultModelId: "openai/gpt-x"));

        Assert.Equal("openai/gpt-x", Assert.Single(result.Results).ModelId);
    }

    [Fact]
    public void Emitted_Semantic_Event_Carries_Provenance_ModelId_And_Deterministic_Does_Not()
    {
        Write("src/Ui.cs", "class Ui {}");
        Write("src/App.csproj", "<Project><PackageReference Version=\"1.0.0\" /></Project>");
        var evaluator = new LlmSemanticEvaluator(new StaticModel("""{"verdict":"pass"}"""));

        var events = EmittedConformance(() =>
            ConformanceRunner.CheckFetched(new[] { SemanticRule(), DeterministicRule() }, _options, evaluator));

        var semantic = Assert.Single(events, e => e.RuleId == "0001-s1");
        Assert.Equal(ConformanceMethod.Semantic, semantic.Method);
        Assert.Equal("fake/model-1", semantic.Provenance!.ModelId);
        var deterministic = Assert.Single(events, e => e.RuleId == "0002-r1");
        Assert.Null(deterministic.Provenance!.ModelId);
    }

    [Fact]
    public void Meta_Verdicts_Are_Emitted_Without_A_Model_Id()
    {
        var events = EmittedConformance(() => ConformanceRunner.CheckFetched(new[] { SemanticRule() }, _options, semantic: null));

        var meta = Assert.Single(events);                  // semantic rule with no evaluator → unknown meta verdict
        Assert.Equal(ConformanceVerdict.Unknown, meta.Verdict);
        Assert.Null(meta.Provenance!.ModelId);
    }

    [Fact]
    public void Provenance_Names_A_Model_Only_For_Model_Produced_Verdicts()
    {
        ConformanceResult R(string method) => new() { AdrRef = "0001", RuleId = "r", Verdict = ConformanceVerdict.Pass, Method = method, ModelId = "m/x" };

        Assert.Equal("m/x", ConformanceRunner.ProvenanceFor(R(ConformanceMethod.Semantic), null, _options).ModelId);
        Assert.Equal("m/x", ConformanceRunner.ProvenanceFor(R(ConformanceMethod.Verify), null, _options).ModelId);
        Assert.Null(ConformanceRunner.ProvenanceFor(R(ConformanceMethod.Deterministic), null, _options).ModelId);
    }

    // ---- fakes for the gate ----

    private sealed class StaticModel : IChatCompletion
    {
        private readonly string _reply;
        public StaticModel(string reply) => _reply = reply;
        public string ModelId => "fake/model-1";
        public string Complete(string system, string user) => _reply;
    }

    /// <summary>A store written against the string members only (pre-0.6), so the interface's Secret bridges are exercised.</summary>
    private sealed class LegacyStore : IAdrRulesStore
    {
        private readonly IReadOnlyList<AdrRuleWithRef>? _rules;
        public LegacyStore(IReadOnlyList<AdrRuleWithRef>? rules) => _rules = rules;
        public string? SeenToken { get; private set; }
        public AdrRulesPushResult PushGeneration(string endpoint, string ingestToken, string extractionModelId, IReadOnlyList<AdrRuleWithRef> rules) => new();
        public IReadOnlyList<AdrRuleWithRef> FetchActive(string endpoint, string ingestToken)
        {
            SeenToken = ingestToken;
            return _rules ?? Array.Empty<AdrRuleWithRef>();
        }
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        public StatusHandler(HttpStatusCode status) => _status = status;
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => new(_status) { Content = new StringContent("{}") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));
    }

    private sealed class FakeBuild : IHazConformance
    {
        public FakeBuild(ConformanceOptions options, IAdrRulesStore store) { ConformanceOptions = options; AdrRulesStore = store; }
        public ConformanceOptions ConformanceOptions { get; }
        public IRuleExtractor RuleExtractor => new FakeExtractor();
        public IAdrRulesStore? AdrRulesStore { get; }
        public string? FindingsEndpoint => "https://findings.example";
        public Secret? FindingsIngestSecret => TestSecrets.Key("prj_test");
    }

    private sealed class LegacyTokenBuild : IHazConformance
    {
        public LegacyTokenBuild(ConformanceOptions options, IAdrRulesStore store) { ConformanceOptions = options; AdrRulesStore = store; }
        public ConformanceOptions ConformanceOptions { get; }
        public IRuleExtractor RuleExtractor => new FakeExtractor();
        public IAdrRulesStore? AdrRulesStore { get; }
        public string? FindingsEndpoint => "https://findings.example";
        public string? FindingsIngestToken => "prj_legacy";
    }

    // ---- #34: a half-configured findings setup is a configuration error, not a fallback ----

    private sealed class ConfigurableBuild : IHazConformance
    {
        public ConfigurableBuild(ConformanceOptions options, IAdrRulesStore? store, string? endpoint, Secret? token)
        {
            ConformanceOptions = options; AdrRulesStore = store; FindingsEndpoint = endpoint; FindingsIngestSecret = token;
        }
        public ConformanceOptions ConformanceOptions { get; }
        public IRuleExtractor RuleExtractor => new FakeExtractor();
        public IAdrRulesStore? AdrRulesStore { get; }
        public string? FindingsEndpoint { get; }
        public Secret? FindingsIngestSecret { get; }
    }

    /// <summary>Committed local rules that would FAIL this repo, so using them by mistake is visible.</summary>
    private void CommitFailingLocalRules(ConformanceOptions options)
    {
        Write("docs/adr/0001-pins.md", "# ADR 0001\nexact pins only.\n");
        Write("src/App.csproj", "<Project><PackageReference Version=\"*\" /></Project>");
        ConformanceRunner.GenerateRules(new FakeExtractor(), options);
    }

    public static TheoryData<string?, bool, string> HalfConfigured => new()
    {
        { null, true, "FindingsEndpoint is not set" },
        { "   ", true, "FindingsEndpoint is not set" },
        { "https://findings.example", false, "FindingsIngestSecret is not set" },
        { null, false, "FindingsEndpoint and FindingsIngestSecret is not set" },
    };

    [Theory]
    [MemberData(nameof(HalfConfigured))]
    public void Gate_With_A_Store_But_Missing_Settings_Fails_Naming_What_Is_Missing(string? endpoint, bool hasToken, string expected)
    {
        CommitFailingLocalRules(_options);
        var store = new LegacyStore(rules: new[] { DeterministicRule() });
        var build = new ConfigurableBuild(_options, store, endpoint, hasToken ? TestSecrets.Key("prj_x") : null);
        var log = new StringWriter();

        var ex = Assert.Throws<InvalidOperationException>(() => ConformanceGate.Run(build, log));

        Assert.Contains(expected, ex.Message);
        Assert.Contains("0 fail", ex.Message);                         // the failing local rules were NOT run
        Assert.Contains(expected, log.ToString());                      // and the log says why nothing was checked
        Assert.Null(store.SeenToken);                                   // nor was findings called
    }

    [Theory]
    [MemberData(nameof(HalfConfigured))]
    public void Gate_With_A_Store_But_Missing_Settings_Reports_But_Passes_When_Advisory(string? endpoint, bool hasToken, string expected)
    {
        CommitFailingLocalRules(_options);
        var advisory = _options with { Enforcing = false };
        var build = new ConfigurableBuild(advisory, new LegacyStore(rules: null), endpoint, hasToken ? TestSecrets.Key("prj_x") : null);

        var result = ConformanceGate.Run(build, TextWriter.Null);

        Assert.True(result.Passed);
        var meta = Assert.Single(result.Results);                       // only the config error; no local verdicts
        Assert.Equal(ConformanceRunner.RunLevelAdrRef, meta.AdrRef);
        Assert.Equal(ConformanceRunner.FindingsMisconfiguredRuleId, meta.RuleId);
        Assert.Equal(ConformanceVerdict.Unknown, meta.Verdict);
        Assert.False(meta.Blocks);
        Assert.Contains(expected, meta.CodeEvidence);
    }

    [Fact]
    public void Gate_With_No_Store_Checks_The_Committed_Rules_And_Says_So()
    {
        CommitFailingLocalRules(_options);
        // An endpoint and token with no store: the store alone decides the source.
        var build = new ConfigurableBuild(_options, store: null, "https://findings.example", TestSecrets.Key("prj_x"));
        var log = new StringWriter();

        var ex = Assert.Throws<InvalidOperationException>(() => ConformanceGate.Run(build, log));

        Assert.Contains("1 fail", ex.Message);                         // the committed rule ran and caught the floating version
        Assert.Contains("checking the committed rules", log.ToString());
        Assert.Contains("no AdrRulesStore is wired", log.ToString());
    }

    [Fact]
    public void Gate_Logs_The_Findings_Source_It_Fetched()
    {
        Write("src/App.csproj", "<Project><PackageReference Version=\"1.0.0\" /></Project>");
        var handler = new RulesetHandler();
        using var http = new HttpClient(handler);
        var build = new ConfigurableBuild(_options, new FindingsAdrRulesClient(http), "https://findings.example", TestSecrets.Key("prj_x"));
        var log = new StringWriter();

        Assert.True(ConformanceGate.Run(build, log).Passed);

        Assert.Contains("checking the active rule-set fetched from https://findings.example/projects/self/adr-ruleset (1 rule(s), HTTP 200)", log.ToString());
    }

    private sealed class RulesetHandler : HttpMessageHandler
    {
        private static readonly string Body = System.Text.Json.JsonSerializer.Serialize(new
        {
            rules = new[]
            {
                new
                {
                    adrRef = "0002", ruleId = "0002-r1", intent = "no floating", method = "deterministic",
                    checkSpec = System.Text.Json.JsonSerializer.Serialize(new { forbiddenPattern = "Version=\"\\*\"", scope = new[] { "**/*.csproj" } }),
                },
            },
        });
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => new(HttpStatusCode.OK) { Content = new StringContent(Body) };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));
    }

    // ---- #36: Provenance.VerifyVerdict on the emitted event ----

    /// <summary>Claims a violation, then answers the adversarial verify pass with the reply it was given.</summary>
    private sealed class ClaimingModel : IChatCompletion
    {
        private readonly string _verifyReply;
        public ClaimingModel(string verifyReply) => _verifyReply = verifyReply;
        public string ModelId => "fake/verifier";
        public string Complete(string system, string user) => system.Contains("adversarial")
            ? _verifyReply
            : """{"verdict":"fail","file":"src/Ui.cs","line":1,"codeEvidence":"class Ui {}","adrQuote":"native UI only"}""";
    }

    /// <summary>tamp-findings' reading of verifyVerdict (ConformanceIngestService.ParseVerify): equal → confirmed, different → disputed, absent → not run.</summary>
    private static string FindingsReads(ConformanceEvaluatedPayload p)
        => string.IsNullOrWhiteSpace(p.Provenance?.VerifyVerdict) ? "NotRun"
         : string.Equals(p.Provenance.VerifyVerdict, p.Verdict, StringComparison.OrdinalIgnoreCase) ? "Confirmed" : "Disputed";

    [Theory]
    [InlineData("""{"confirmed":true,"reason":"yes"}""", "fail", "fail", "Confirmed")]
    [InlineData("""{"confirmed":false,"reason":"no"}""", "unknown", "not-confirmed", "Disputed")]
    [InlineData("garbage", "unknown", "unparseable", "Disputed")]
    public void Emitted_Verify_Event_Carries_The_Verify_Verdict(string verifyReply, string verdict, string verifyVerdict, string findingsReads)
    {
        Write("src/Ui.cs", "class Ui {}");
        var evaluator = new LlmSemanticEvaluator(new ClaimingModel(verifyReply));

        var e = Assert.Single(EmittedConformance(() => ConformanceRunner.CheckFetched(new[] { SemanticRule() }, _options, evaluator)));

        Assert.Equal(ConformanceMethod.Verify, e.Method);
        Assert.Equal(verdict, e.Verdict);
        Assert.Equal(verifyVerdict, e.Provenance!.VerifyVerdict);
        Assert.Equal("fake/verifier", e.Provenance.ModelId);
        Assert.Equal(findingsReads, FindingsReads(e));
    }

    [Fact]
    public void Non_Verify_Verdicts_Are_Emitted_Without_A_Verify_Verdict()
    {
        Write("src/Ui.cs", "class Ui {}");
        Write("src/App.csproj", "<Project><PackageReference Version=\"1.0.0\" /></Project>");
        var evaluator = new LlmSemanticEvaluator(new StaticModel("""{"verdict":"pass"}"""));

        var events = EmittedConformance(() =>
            ConformanceRunner.CheckFetched(new[] { SemanticRule(), DeterministicRule() }, _options, evaluator));

        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Null(e.Provenance!.VerifyVerdict));
        Assert.All(events, e => Assert.Equal("NotRun", FindingsReads(e)));
    }

    [Fact]
    public void Provenance_Carries_A_Verify_Verdict_Only_For_The_Verify_Method()
    {
        ConformanceResult R(string method) => new() { AdrRef = "0001", RuleId = "r", Verdict = ConformanceVerdict.Fail, Method = method, VerifyVerdict = "fail" };

        Assert.Equal("fail", ConformanceRunner.ProvenanceFor(R(ConformanceMethod.Verify), null, _options).VerifyVerdict);
        Assert.Null(ConformanceRunner.ProvenanceFor(R(ConformanceMethod.Semantic), null, _options).VerifyVerdict);
        Assert.Null(ConformanceRunner.ProvenanceFor(R(ConformanceMethod.Deterministic), null, _options).VerifyVerdict);
    }
}
