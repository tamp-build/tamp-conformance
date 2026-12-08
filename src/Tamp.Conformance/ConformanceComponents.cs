using Tamp;

namespace Tamp.Conformance;

/// <summary>
/// What a build supplies to the conformance targets: where to look (<see cref="ConformanceOptions"/>), the
/// rule extractor (for <see cref="IAdrRules"/>), and optionally a semantic evaluator (for
/// <see cref="ICheckAdrConformance"/>). Mirrors the Tamp.Components <c>IHaz*</c> injection pattern.
/// </summary>
public interface IHazConformance
{
    ConformanceOptions ConformanceOptions { get; }

    /// <summary>Rule extractor used by <see cref="IAdrRules"/>. A BYOK adapter (Anthropic, OpenAI-compatible, …) wrapped by <c>LlmRuleExtractor</c>.</summary>
    IRuleExtractor RuleExtractor { get; }

    /// <summary>Optional semantic evaluator for <see cref="ICheckAdrConformance"/>; when null, semantic rules resolve to <c>unknown</c>.</summary>
    ISemanticEvaluator? SemanticEvaluator => null;

    /// <summary>
    /// Optional adr-rules store. When set together with <see cref="FindingsEndpoint"/> + <see cref="FindingsIngestSecret"/>,
    /// <see cref="ICheckAdrConformance"/> fetches the <b>authoritative</b> active rule-set from tamp-findings (ADR 0003)
    /// and checks against it, instead of the committed local rules. Null → the local committed rules are used (standalone/offline).
    /// </summary>
    IAdrRulesStore? AdrRulesStore => null;

    /// <summary>tamp-findings base URL for the fetch-from-findings check path. Null unless the integrated path is wired.</summary>
    string? FindingsEndpoint => null;

    /// <summary>
    /// Project-scoped ingest token (<c>prj_…</c>) for the fetch-from-findings check path, as a <see cref="Secret"/>
    /// (core ADR 0005) — bind a <c>[Secret]</c> parameter straight to it. It is revealed only into the request's
    /// <c>Authorization</c> header. Null unless wired. The default implementation wraps the obsolete
    /// <see cref="FindingsIngestToken"/>, so builds that still override the string keep working.
    /// </summary>
    Secret? FindingsIngestSecret
    {
        get
        {
#pragma warning disable CS0618 // the bridge from the obsolete string member
            var legacy = FindingsIngestToken;
#pragma warning restore CS0618
            return string.IsNullOrWhiteSpace(legacy) ? null : new Secret("FindingsIngestToken", legacy);
        }
    }

    /// <summary>Project-scoped ingest token as a plain string. Superseded by <see cref="FindingsIngestSecret"/>.</summary>
    [Obsolete("Override FindingsIngestSecret (a Tamp.Secret, core ADR 0005) instead, so the token stays redacted. This string member will be removed in a future minor version.")]
    string? FindingsIngestToken => null;
}

/// <summary>
/// The <c>AdrRules</c> target — regenerate the committed rule-sets from the ADRs. <b>Write path</b>: it
/// writes only into the working tree (under the rules directory) and performs no git operation, so branch
/// protection is respected by construction — the developer (or an automated PR) commits the result through
/// the normal reviewed workflow.
/// </summary>
public interface IAdrRules : IHazConformance
{
    Target AdrRules => _ => _
        .Description("Regenerate adr-rules from the ADRs (writes the working tree; commit via a reviewed PR).")
        .Executes(() => ConformanceRunner.GenerateRules(RuleExtractor, ConformanceOptions));
}

/// <summary>
/// The <c>CheckAdrConformance</c> target — verify code against the rules. <b>Read-only</b>: never writes.
/// When a findings store + endpoint + token are wired (<see cref="IHazConformance.AdrRulesStore"/>), it fetches
/// the <b>authoritative</b> active rule-set from tamp-findings (ADR 0003) and checks against it; otherwise it
/// falls back to the committed local rules (and their staleness gate). Routes semantic rules to the evaluator
/// when configured, and throws (failing the build) when enforcing and any verdict is not <c>pass</c> — including
/// a run with no rules to check (a findings 404, an empty fetched set, or no ADRs), which is an <c>unknown</c>, not a pass.
/// </summary>
public interface ICheckAdrConformance : IHazConformance
{
    Target CheckAdrConformance => _ => _
        .Description("Check code against the adr-rules (authoritative from tamp-findings when wired, else committed rules); fails closed on blocking verdicts.")
        .Executes(() => { ConformanceGate.Run(this); });
}

/// <summary>The body of <see cref="ICheckAdrConformance.CheckAdrConformance"/>, kept separate so it can be tested without a build.</summary>
internal static class ConformanceGate
{
    internal static ConformanceRunResult Run(IHazConformance build)
    {
        var store = build.AdrRulesStore;
        var endpoint = build.FindingsEndpoint;
        var token = build.FindingsIngestSecret;

        // The integrated (fetch-from-findings) path runs only when it is fully configured.
        var result = store is not null && !string.IsNullOrWhiteSpace(endpoint) && token is not null
            ? ConformanceRunner.CheckFetched(store.FetchRuleset(endpoint, token), build.ConformanceOptions, build.SemanticEvaluator)
            : ConformanceRunner.Check(build.ConformanceOptions, build.SemanticEvaluator);

        if (!result.Passed)
        {
            // A run with nothing to check says why in the exception too, not only in its event.
            var empty = result.Results.FirstOrDefault(r =>
                r.AdrRef == ConformanceRunner.RunLevelAdrRef && r.RuleId == ConformanceRunner.RulesMissingRuleId);
            throw new InvalidOperationException(
                $"ADR conformance failed: {result.Fails} fail, {result.Unknowns} unknown, {result.Errors} error " +
                $"({result.Results.Count(r => r.Blocks)} blocking). " +
                (empty is null ? "" : empty.CodeEvidence + " ") +
                "See the conformance.evaluated events for detail.");
        }
        return result;
    }
}
