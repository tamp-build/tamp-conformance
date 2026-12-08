using Tamp;

namespace Tamp.Conformance;

/// <summary>The aggregate outcome of a conformance check.</summary>
public sealed record ConformanceRunResult
{
    public required IReadOnlyList<ConformanceResult> Results { get; init; }

    /// <summary>True when nothing blocks (every verdict is <c>pass</c>, or the run is advisory).</summary>
    public bool Passed { get; init; }

    public int Fails => Results.Count(r => r.Verdict == ConformanceVerdict.Fail);
    public int Unknowns => Results.Count(r => r.Verdict == ConformanceVerdict.Unknown);
    public int Errors => Results.Count(r => r.Verdict == ConformanceVerdict.Error);
}

/// <summary>
/// Orchestrates the two capabilities over a repo's ADRs. <see cref="GenerateRules"/> is the write path —
/// it writes committed rule-sets into the working tree and touches nothing in git (branch protection is
/// respected by construction; the surrounding workflow commits via a PR). <see cref="Check"/> is the
/// read-only gate: it never writes, fails closed on stale/missing rules, runs the deterministic path, and
/// routes semantic rules to an <see cref="ISemanticEvaluator"/> when one is supplied (else they are
/// <c>unknown</c> — a semantic rule with no evaluator cannot be a silent pass).
/// </summary>
public static class ConformanceRunner
{
    /// <summary>Generate/refresh a rule-set per ADR and write it under the rules directory. Working-tree only.</summary>
    public static void GenerateRules(IRuleExtractor extractor, ConformanceOptions options, string? extractedBy = null)
    {
        foreach (var (adrId, file) in RuleStore.AdrFiles(options.ResolvedAdrDir))
        {
            var set = RuleGeneration.Generate(adrId, file, extractor, extractedBy);
            RuleLoader.Save(set, RuleStore.RulesPath(options.ResolvedRulesDir, adrId));
        }
    }

    /// <summary>
    /// The <see cref="ConformanceResult.AdrRef"/> of a run-level meta-verdict — one about the run as a whole rather
    /// than a single ADR. Today that is the <c>rules-missing</c> verdict a run with nothing to check emits.
    /// </summary>
    public const string RunLevelAdrRef = "*";

    /// <summary>
    /// The <see cref="ConformanceResult.RuleId"/> of the <c>unknown</c> meta-verdict for rules that are not there:
    /// per ADR (no rule-set file for it) or, with <see cref="RunLevelAdrRef"/>, for a run that had no rules at all.
    /// </summary>
    public const string RulesMissingRuleId = "rules-missing";

    /// <summary>
    /// The <see cref="ConformanceResult.RuleId"/> of the run-level <c>unknown</c> recorded when an
    /// <c>AdrRulesStore</c> is wired without its findings endpoint or token: the configured source could not be
    /// read, and the committed rules are deliberately not used in its place.
    /// </summary>
    public const string FindingsMisconfiguredRuleId = "findings-misconfigured";

    /// <summary>
    /// Check code against the committed rules. Read-only; emits <c>conformance.evaluated</c> for every verdict.
    /// A run with nothing to check (no ADRs, or ADRs with no rules) is a run-level <c>unknown</c>
    /// (<see cref="RunLevelAdrRef"/> / <see cref="RulesMissingRuleId"/>), which blocks when enforcing — never a vacuous pass.
    /// </summary>
    public static ConformanceRunResult Check(ConformanceOptions options, ISemanticEvaluator? semantic = null)
    {
        var results = new List<ConformanceResult>();
        var codeFiles = RuleStore.CodeFiles(options.RepoRoot, options.IgnoreDirs);
        var adrs = RuleStore.AdrFiles(options.ResolvedAdrDir);

        foreach (var (adrId, adrFile) in adrs)
        {
            var rulesPath = RuleStore.RulesPath(options.ResolvedRulesDir, adrId);

            if (!File.Exists(rulesPath.Value))
            {
                results.Add(Meta(adrId, RulesMissingRuleId, ConformanceVerdict.Unknown,
                    $"No rule-set for ADR {adrId} — run AdrRules to generate one.", options));
                continue;
            }

            var set = RuleLoader.Load(rulesPath);

            if (RuleLoader.IsStale(set, adrFile))
            {
                results.Add(Meta(adrId, "rules-stale", ConformanceVerdict.Unknown,
                    $"ADR {adrId} changed since its rules were generated — run AdrRules to refresh, then commit.", options));
                continue;   // don't check against stale rules
            }

            RunSet(set, codeFiles, options, semantic, results);
        }

        if (results.Count == 0)
        {
            var reason = adrs.Count == 0
                ? $"No ADRs found under {options.ResolvedAdrDir.Value}, so nothing was checked. Point ConformanceOptions.AdrDirectory at the ADRs, or run advisory (Enforcing = false) until there are some."
                : $"The {adrs.Count} ADR(s) under {options.ResolvedAdrDir.Value} have no rules to check, so nothing was checked. Run AdrRules to generate them.";
            results.Add(Meta(RunLevelAdrRef, RulesMissingRuleId, ConformanceVerdict.Unknown, reason, options));
        }

        return Finish(results, options);
    }

    /// <summary>
    /// Check code against a rule-set <b>fetched from tamp-findings</b> (the authoritative store, ADR 0003) —
    /// the integrated gate. Same read-only, four-valued, emitting behavior as <see cref="Check"/>, but the
    /// rules come from the flat active set findings serves (grouped back into per-ADR sets), so there is no
    /// local rule file to read and no ADR-file staleness gate: the fetched set <i>is</i> the truth. Use this
    /// wherever findings is wired; <see cref="Check"/> stays for standalone/offline runs against committed rules.
    /// An empty <paramref name="fetched"/> set is a run-level <c>unknown</c> that blocks when enforcing; prefer the
    /// <see cref="CheckFetched(AdrRulesetFetch, ConformanceOptions, ISemanticEvaluator?)"/> overload, whose verdict
    /// can name the endpoint and HTTP status.
    /// </summary>
    public static ConformanceRunResult CheckFetched(
        IReadOnlyList<AdrRuleWithRef> fetched, ConformanceOptions options, ISemanticEvaluator? semantic = null)
        => CheckFetched(new AdrRulesetFetch { Rules = fetched }, options, semantic);

    /// <summary>
    /// <see cref="CheckFetched(IReadOnlyList{AdrRuleWithRef}, ConformanceOptions, ISemanticEvaluator?)"/> over the
    /// outcome of <see cref="IAdrRulesStore.FetchRuleset"/>. When the fetch returned no rules — a 404, or an empty
    /// active set — the run records a run-level <c>unknown</c> (<see cref="RunLevelAdrRef"/> /
    /// <see cref="RulesMissingRuleId"/>) naming the endpoint and status. It blocks when enforcing and is reported,
    /// without blocking, when advisory. A gate that cannot see its rules never reports a pass.
    /// </summary>
    public static ConformanceRunResult CheckFetched(
        AdrRulesetFetch fetch, ConformanceOptions options, ISemanticEvaluator? semantic = null)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var results = new List<ConformanceResult>();
        var codeFiles = RuleStore.CodeFiles(options.RepoRoot, options.IgnoreDirs);

        foreach (var group in fetch.Rules.GroupBy(r => r.AdrRef).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var rules = group.Select(r => r.Rule).ToList();
            var set = new AdrRuleSet
            {
                Adr = group.Key,
                // No ADR-file hash on the wire; stamp a deterministic content hash of the fetched rules so
                // provenance.rulesSha still pins which interpretation ran (findings is authoritative anyway).
                SourceSha = "findings:" + AbsolutePath.Sha256Of(string.Join("\n", rules.Select(RuleFingerprint))),
                ExtractedBy = "tamp-findings",
                Rules = rules,
            };
            RunSet(set, codeFiles, options, semantic, results);
        }

        if (results.Count == 0)
            results.Add(Meta(RunLevelAdrRef, RulesMissingRuleId, ConformanceVerdict.Unknown, EmptyFetchReason(fetch), options));

        return Finish(results, options);
    }

    /// <summary>A run that could not read its configured rule source: one run-level <c>unknown</c>, blocking when enforcing.</summary>
    internal static ConformanceRunResult Misconfigured(string reason, ConformanceOptions options)
        => Finish(new List<ConformanceResult>
        {
            Meta(RunLevelAdrRef, FindingsMisconfiguredRuleId, ConformanceVerdict.Unknown, reason, options),
        }, options);

    private static string EmptyFetchReason(AdrRulesetFetch fetch)
    {
        var from = fetch.Source is null ? "tamp-findings" : $"tamp-findings ({fetch.Source})";
        return fetch.StatusCode switch
        {
            404 => $"{from} answered HTTP 404 for the active rule-set, so nothing was checked. The endpoint may be wrong, " +
                   "the ingest token may be scoped to another project, or no rule generation has been pushed.",
            { } status => $"{from} answered HTTP {status} with an empty active rule-set, so nothing was checked. Push a rule generation first.",
            null => $"The rule-set fetched from {from} is empty, so nothing was checked.",
        };
    }

    /// <summary>
    /// Every run produces at least one verdict (an empty run records a <c>rules-missing</c> unknown), so this is never
    /// <c>All</c> over nothing.
    /// </summary>
    private static ConformanceRunResult Finish(List<ConformanceResult> results, ConformanceOptions options)
    {
        var passed = !options.Enforcing || results.TrueForAll(r => r.Verdict == ConformanceVerdict.Pass);
        return new ConformanceRunResult { Results = results, Passed = passed };
    }

    private static string RuleFingerprint(AdrRule r)
        => string.Join("|", r.Id, r.Kind, r.ForbiddenPattern, r.RequiredPattern,
            r.Scope is null ? "" : string.Join(",", r.Scope), r.Claim);

    /// <summary>Run one rule-set (deterministic + semantic) against the code, appending verdicts and emitting each.</summary>
    private static void RunSet(
        AdrRuleSet set, IReadOnlyList<AbsolutePath> codeFiles, ConformanceOptions options,
        ISemanticEvaluator? semantic, List<ConformanceResult> results)
    {
        // Deterministic rules — pure, reproducible, emitted.
        results.AddRange(ConformanceCheck.CheckDeterministic(set, options.RepoRoot, codeFiles, options.CommitSha, options.Enforcing, emit: true));

        // Semantic rules — routed to the model-backed evaluator, or unknown when none is wired.
        foreach (var rule in set.Rules.Where(r => r.Kind == RuleKind.Semantic))
        {
            var inScope = ConformanceCheck.FilesInScope(rule, options.RepoRoot, codeFiles);
            ConformanceResult r;
            if (semantic is null)
            {
                r = Meta(set.Adr, rule.Id, ConformanceVerdict.Unknown, "Semantic rule but no evaluator configured.", options, rule.ControlRefs, rule);
            }
            else
            {
                r = semantic.Evaluate(set, rule, inScope);
                r = r with
                {
                    Blocks = options.Enforcing && r.Verdict != ConformanceVerdict.Pass,
                    ModelId = r.ModelId ?? semantic.ModelId,
                };
                Emit(r, set, options);
            }
            results.Add(r);
        }
    }

    private static ConformanceResult Meta(
        string adrId, string ruleId, string verdict, string reason, ConformanceOptions options, IReadOnlyList<string>? controlRefs = null, AdrRule? rule = null)
    {
        var r = new ConformanceResult
        {
            AdrRef = adrId,
            RuleId = ruleId,
            Verdict = verdict,
            CodeEvidence = reason,
            Method = ConformanceMethod.Deterministic,
            Blocks = options.Enforcing && verdict != ConformanceVerdict.Pass,
            ControlRefs = controlRefs,
            ZtPillar = rule?.ZtPillar,
            ZtFunction = rule?.ZtFunction,
            ZtStage = rule?.ZtStage,
            MandateId = rule?.MandateId,
        };
        Emit(r, null, options);
        return r;
    }

    private static void Emit(ConformanceResult r, AdrRuleSet? set, ConformanceOptions options)
    {
        BuildEvents.Conformance(
            adrRef: r.AdrRef, ruleId: r.RuleId, verdict: r.Verdict, method: r.Method,
            adrQuote: r.AdrQuote, codeEvidence: r.CodeEvidence, file: r.File, line: r.Line,
            blocks: r.Blocks, provenance: ProvenanceFor(r, set, options), controlRefs: r.ControlRefs,
            ztPillar: r.ZtPillar, ztFunction: r.ZtFunction, ztStage: r.ZtStage, mandateId: r.MandateId);
    }

    /// <summary>
    /// The provenance a verdict is emitted with. <see cref="Provenance.ModelId"/> is set only for a model-produced
    /// (<c>semantic</c>/<c>verify</c>) verdict, so a deterministic or meta verdict never claims a model.
    /// <see cref="Provenance.VerifyVerdict"/> is set only for a <c>verify</c> verdict, from
    /// <see cref="ConformanceResult.VerifyVerdict"/>; tamp-findings reads it as confirmed when it equals the verdict and
    /// disputed when it differs (see <see cref="LlmSemanticEvaluator.VerifyNotConfirmed"/>).
    /// </summary>
    internal static Provenance ProvenanceFor(ConformanceResult r, AdrRuleSet? set, ConformanceOptions options) => new()
    {
        CommitSha = options.CommitSha,
        RulesSha = set?.SourceSha,
        Method = r.Method,
        ModelId = r.Method is ConformanceMethod.Semantic or ConformanceMethod.Verify ? r.ModelId : null,
        VerifyVerdict = r.Method == ConformanceMethod.Verify ? r.VerifyVerdict : null,
    };
}
