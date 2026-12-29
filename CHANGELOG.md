# Changelog

All notable changes to Tamp.Conformance are documented in this file.

The format follows [Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/). Pre-1.0 versions may break public API freely between minor versions; the `0.x` line is a stabilization run.

## [Unreleased]

## [0.6.2] - 2026-12-28 - Bedrock requests for model ids with a `:` are signed correctly

### Fixed

- **`BedrockChat` signs model ids that contain `:` or `/` the way AWS verifies them** ([#48](https://github.com/tamp-build/tamp-conformance/issues/48)). For every service except Amazon S3, AWS computes a Signature Version 4 signature over the request path percent-encoded a second time (`%3A` as `%253A`). `AwsSigV4.Sign` used the path as sent, so the signature was wrong for any id with a reserved character: nearly every Claude model id and inference-profile id (`…-v1:0`) and every ARN. AWS answers such a request with 403 `SignatureDoesNotMatch`. Ids without one, such as `anthropic.claude-v2`, were signed correctly. The request URL has not changed.

  **After upgrading**, no code change is needed. If you percent-encoded a path twice before calling `AwsSigV4.Sign` to work around this, stop: pass the URL exactly as it is sent.

  The signatures were checked against botocore 1.45.9 and AWS's documented rules, for plain ids, ids with `:`, inference-profile ids and ARNs, with and without a session token. **They were not checked against a live Bedrock endpoint.**

- **An endpoint with a port is signed with the port.** With `ModelConfig.Endpoint` set to, say, `https://localhost:8443`, the `Host` header carried the port and the signed `host` did not, so the signature did not match.

- **Other differences from botocore in `AwsSigV4.Sign`**, which `BedrockChat` does not run into but direct callers can. It now signs the request's own HTTP method instead of always `POST`; signs `content-type` only when the request has one; signs every `x-amz-*` header already on the request; trims header values and collapses inner spaces; drops empty path segments; and sorts repeated query parameters by value. Signing a request again replaces the first signature instead of adding a second. The path is still signed as sent for S3.

## [0.6.1] - 2026-12-28 - quality-gate evidence names the Sonar server

### Fixed

- **A posted quality gate says which Sonar server attested it** ([#60](https://github.com/tamp-build/tamp-conformance/issues/60)). `QualityEmit.QualityGateBody` left the verdict's source out of the `POST /ingest/quality-gate` body, so every verdict posted with `Tamp.Conformance.Quality` was stored in tamp-findings with a blank source. The body now carries `source` from `QualityGateVerdict.Source`, cut to the 256 characters findings can store. A verdict with no source still serializes, without the property. Only the displayed evidence was affected, not scores or gate results.

- **The source names the server and project, not just `sonarqube`.** A verdict from `SonarCloudFetcher` (`snapshot.ToGateVerdict()`) now has the source `sonarcloud:<projectKey>` for sonarcloud.io and `sonarqube:<host[:port]>:<projectKey>` for any other server. The new `SonarCloudSnapshot.Source` carries it. `SonarQualityGate.Parse(json, analysisId)` does not know the server and still says `sonarqube`; the new overload `Parse(json, analysisId, source)` takes one.

  **After upgrading**, builds that use the fetcher and `QualityGateBody` need no code change. Code that compares a fetched verdict's `Source` with `"sonarqube"` must expect the longer form. Verdicts already stored in findings stay blank.

### Changed

- **Built against Tamp 1.21.2 (was 1.21.0).** `Tamp.Conformance` now requires `Tamp.Core` 1.21.2 or later. No change to the API from this.

## [0.6.0] - 2026-12-08 - the gate fails closed when it can't see its rules; keys and tokens are Secret

### Fixed

- **The conformance gate no longer passes when it has no rules to check** ([#30](https://github.com/tamp-build/tamp-conformance/issues/30)). `ConformanceRunner.CheckFetched` computed `Passed` as `All` over its results, and a fetch that came back empty produced none, so a tamp-findings 404 (wrong endpoint, a token scoped to another project, a ruleset never pushed) passed the build even with `Enforcing` on. `Check` did the same for a repo with no ADRs. A run that produces no verdicts now records one `unknown` with ADR ref `*` and rule id `rules-missing` (`ConformanceRunner.RunLevelAdrRef` / `RulesMissingRuleId`) naming the endpoint and HTTP status. It blocks when enforcing and is reported, without blocking, when advisory. `FetchActive` still returns an empty list on 404; the new `IAdrRulesStore.FetchRuleset` returns an `AdrRulesetFetch` that also carries the URL and status, the new `CheckFetched(AdrRulesetFetch, …)` overload puts them in the verdict, and `CheckAdrConformance` uses both and repeats the reason in its exception.

  **If your enforcing gate passed only because it checked nothing, it now fails.** That includes a repo whose ADRs all have empty rule-sets. Run advisory (`Enforcing = false`) until there are rules.

- **A half-configured findings setup is a configuration error, not a silent switch to the local rules** ([#34](https://github.com/tamp-build/tamp-conformance/issues/34)). `CheckAdrConformance` used the findings rule-set only when the store, endpoint and token were all set, and otherwise checked the committed local rules without a word, so a CI secret missing from a fork PR checked the build against whatever rules happened to be committed. The source is now decided by `AdrRulesStore` alone. With no store, the committed rules are checked. With a store but no `FindingsEndpoint` or `FindingsIngestSecret`, the run records one `unknown` with ADR ref `*` and rule id `findings-misconfigured` (`ConformanceRunner.FindingsMisconfiguredRuleId`) naming what is missing. It blocks when enforcing and is reported, without blocking, when advisory. The target now logs which rule source it used every time.

- **Semantic verdicts are emitted with `Provenance.ModelId`** ([#31](https://github.com/tamp-build/tamp-conformance/issues/31)). The runner never set it, so a `conformance.evaluated` event could not say which model made the call. `LlmSemanticEvaluator` now stamps the model's `IChatCompletion.ModelId` on every result (new `ConformanceResult.ModelId`), `ISemanticEvaluator` gains a defaulted `ModelId` the runner falls back on, and `Provenance.ModelId` is set for `semantic` and `verify` verdicts only. Deterministic and meta verdicts leave it null.

- **Verdicts that went through the verify pass are emitted with `Provenance.VerifyVerdict`** ([#36](https://github.com/tamp-build/tamp-conformance/issues/36)). Nothing set it, so tamp-findings stored every verified finding as verify `NotRun`, and an auditor could not see that a blocking semantic failure had been confirmed. Findings compares `verifyVerdict` with the verdict: equal means confirmed, different means disputed, absent means not run. So a confirmed violation carries `fail`. A violation the verify pass rejected (verdict `unknown`) carries `not-confirmed`, and one whose verify answer could not be parsed carries `unparseable` (`LlmSemanticEvaluator.VerifyNotConfirmed` / `VerifyUnparseable`), both of which findings reads as disputed. Verdicts that never reached a verify pass leave it null. The value is also on the new `ConformanceResult.VerifyVerdict`.

### Security

- **Model keys and the findings token are `Secret`, not `string`** ([#32](https://github.com/tamp-build/tamp-conformance/issues/32), core ADR 0005). Each is revealed only where the request header or SigV4 signature is built, so a build's `[Secret]` parameter passes straight through and a key that reaches a log line or exception prints as `<Secret:…>`.
  - `AnthropicChat(Secret, …)`, `OpenAiCompatibleChat(Secret, …)` and `OpenAiCompatibleChat.ForPoolside(Secret, …)`. The `string` overloads remain, marked `[Obsolete]`.
  - `AwsSigV4.Credentials.SecretKey` and `.Token` (`Secret?`, named after the AWS SDK's `ImmutableCredentials`). `SecretAccessKey` and `SessionToken` remain as `[Obsolete]` string views over them and are no longer `required`; signing without a key throws. The record's `ToString` no longer prints the key.
  - `IHazConformance.FindingsIngestSecret` (`Secret?`). `FindingsIngestToken` remains, `[Obsolete]`, and the new member falls back to it, so a build that overrides the string keeps working.
  - `IAdrRulesStore.PushGeneration(string, Secret, …)` and `FetchRuleset(string, Secret)`, with default implementations that bridge to the string members, so custom stores keep compiling. `FindingsAdrRulesClient` implements both.

  The obsolete members will be removed in a future minor version.

- **Every other findings client takes the ingest token as a `Secret` too** ([#35](https://github.com/tamp-build/tamp-conformance/issues/35)). All findings clients now set their `Authorization` header in one place, the only place the token is revealed.
  - `FindingsDiagnosticsClient.PostNdjson`, `FindingsEvidenceClient.PostNdjson` / `PostEventsFile`, `FindingsZtProfileClient.Get`, `FindingsComplianceProfileClient.Get` and `ControlProfileSource.FromFindings` gain `Secret` overloads. Their `string` overloads, and `FindingsAdrRulesClient`'s `PushGeneration(string, string, …)` / `FetchActive`, are now `[Obsolete]`.
  - `IDiagnosticsIngestClient`, `IEvidenceIngestClient`, `IZtProfileClient` and `IComplianceProfileClient` gain `Secret` members with default implementations that hand the token to the string member, so custom clients keep compiling.
  - `ControlProfileSource.FromConfig` keeps its string token: it takes env-style configuration, and an overload taking `Secret?` would make a `null` argument ambiguous.

## [0.5.0] - 2026-11-20 - .NET 11 in, .NET 8 and .NET 9 out

### Changed

- **Multi-targets `net10.0;net11.0`** instead of `net8.0;net9.0;net10.0` ([ADR 0015](https://github.com/tamp-build/tamp/blob/main/docs/adr/0015-target-framework-strategy.md)). .NET 11 shipped 2026-11-10 and .NET 8 and .NET 9 reached end of support the same day; the rule is to add a TFM the day a release ships and drop one the day Microsoft ends its support. `global.json` pins SDK 11.0.100.

  **If you target `net8.0` or `net9.0`, stay on the previous version** — this one carries no assets your project can resolve.

- **`Tamp.*` pinned to 1.21.0**, which carries a SARIF fix worth knowing about if this project's output is read as evidence: before 1.21.0, a SARIF result whose scanner omitted `level` was read as `none` — the least severe value — instead of the declared `warning`, on every runtime before net11 ([tamp#166](https://github.com/tamp-build/tamp/issues/166)).

- **Publishing moved to nuget.org trusted publishing (OIDC).** The `tamp_nuget_api_key` org secret expired 2026-11-01 along with every other pre-2026-08-17 nuget.org key. The publish job now mints a short-lived key from its own OIDC token, so there is no long-lived credential to rotate or leak.

## [0.4.0] — 2026-11-04 — Bounded regex execution; a timeout is never a clean result

### Security

- **Regex execution is bounded (Sonar S6444, ReDoS hardening)** ([#26](https://github.com/tamp-build/tamp-conformance/issues/26)). Every regex the package builds now passes one match timeout, defined once in `RegexLimits.MatchTimeout` (2 s). The model-output parsers in `LlmRuleExtractor` (think-block strip, fenced-object match) also move to `RegexOptions.NonBacktracking`: both were quadratic on long responses full of unterminated fences or unclosed `<think>` tags (measured 7.7 s on a 1.8 MB response, now ~12 ms) with identical match results on normal output. Path-glob matchers use the same linear engine.
- **A regex timeout is never a clean result.** Model-output parsing throws the new `ModelOutputParseTimeoutException` (a `FormatException`, naming the response length), so rule extraction fails loudly instead of returning "no rules", and the semantic evaluator reports `error`. A timed-out deterministic `forbiddenPattern`/`requiredPattern` yields an `error` verdict (blocking when enforcing), not pass or fail. A runaway reverse-examination signal throws `RegexMatchTimeoutException` naming the signal and `file:line` instead of being skipped.

## [0.3.0] — 2026-10-12

### Added

- **`OpenGrepSarifSource`** (#16) — a pluggable `IQualitySource` that reads opengrep SARIF and normalizes it into the SAST bucket (`FindingType.Vulnerability`), with severity from the rule's `security-severity` (CVSS) and a `level` fallback. Routing stays type-driven, so it dedups/aggregates alongside the SonarQube + Roslyn sources.
- **Token-usage capture at the model seam** (#12) — `IChatCompletion.CompleteWithUsage` (non-breaking default interface method; existing implementors keep working and report `ModelUsage.None`). `AnthropicChat`, `OpenAiCompatibleChat`, and `BedrockChat` override it to surface real counts (Anthropic also captures cache read/write tokens). `ModelUsage` / `ChatResult`, a thread-safe `UsageAccumulator` (rolls up per capability + modelId, with latency), and a config `ModelPricing` table (dated default; tokens are facts, price is policy — unknown model → cost `null`, local/Ollama → `$0` but still counted). Counts only; never prompt/response content.

> #12 emit-to-findings is deferred to the companion findings cost ticket (wire shape TBD); this lands the tamp-side capture/aggregate/cost. Both #16 and #12 remain open epics — this advances the locked source list and the usage-capture scope respectively.

## [0.2.0] — 2026-10-12

### Added

- **Evidence-signing seam (`Tamp.Conformance.Signing`)** — first increment of the signed-evidence-bundles epic ([#15](https://github.com/tamp-build/tamp-conformance/issues/15), ADR 0005). `IEvidenceSigner` with `NullSigner` (unsigned), `CosignManagedKeySigner` (Tier-1 managed-key / CA-chain via a KMS or `pkcs11:` key reference), and `KeylessOidcSigner` (Tier-2 GHA/GitLab.com keyless). `EvidenceSignerFactory.Detect(env)` auto-selects from the environment (explicit `TAMP_SIGN_KEY` key-ref → managed; ambient OIDC → keyless; otherwise **NullSigner**).
- **Per-run manifest model** — `EvidenceItem` (axis / artifactId / sha256 + the `toolCode`+`toolVersion`+`controlRefs` provenance stamp) and `EvidenceManifest`, which renders a deterministic **in-toto v1 Statement** (subject = commit SHA) for DSSE signing, plus `DsseEnvelope` types and SHA-256 helpers.
- **Signing is optional by construction** — `EvidenceSignerFactory.SignSafelyAsync` never throws: on an agent that can't sign (local/dev, un-wired CI, missing cosign, KMS/OIDC fault) it returns `null` and the run still posts its evidence **unsigned** (weakened). Whether unsigned evidence is acceptable is findings' policy-tier decision, not the producer's.

> Scope: seam + model + detection only. Wiring signing into the findings-ingest POST, the exact cosign/DSSE wire format, and per-CI reference setups are deferred until findings' build-level verify endpoint (TFND-210) lands; `CosignSignerBase.BuildSignArgs` is the single tested surface to pin then. Not yet posted anywhere, so no behavior change to existing evidence flow.

### Added

- **`superseded[]` on the adr-rules push result (`AdrRulesPushResult.Superseded`).** When a generation push invalidates a reviewed rule (findings TFND-196 forces content-changed rules back to Draft), any POA&M that rule backed is auto-cancelled and reported in the push response. The client now surfaces these as `SupersededPoam` records (`poamId`/`mandateId`/`reason`, plus a `JsonExtensionData` catch-all so the contract can evolve). Validated live end-to-end: raised an `mfa` mandate POA&M, then a checkSpec change cancelled it and returned it in `superseded[]` with an audited reason.
- **`Tamp.Conformance.Bedrock` adapter.** `BedrockChat : IChatCompletion` — a thin shim over the AWS Bedrock Runtime `InvokeModel` API for Anthropic (Claude) models, with **hand-rolled SigV4** signing (no AWS SDK dependency, matching the other adapters). The request body is the Bedrock-flavored Anthropic Messages format (`anthropic_version: "bedrock-2023-05-31"`); the model id is a URL path segment (its `:version` suffix is percent-encoded; the signature did not account for that until 0.6.2, see #48). Credentials come from the standard AWS env vars (`AWS_ACCESS_KEY_ID`/`AWS_SECRET_ACCESS_KEY`/optional `AWS_SESSION_TOKEN`) and only ever enter the signature; region via `AWS_REGION` or override; endpoint overridable for GovCloud/FIPS/VPC endpoints. The SigV4 signer is unit-tested against AWS's documented signing-key vector.
- **Reverse-examination coverage context (`RuleStore.AdrCoverageContext`).** Fixes #5. The decision-detector judged "is this already covered by an ADR?" from ADR **titles only** (`AdrSummaries`), which false-positived a decision whose ADR title lacked the keyword (e.g. ADR 0019 covers `tamp mcp`, but its title never says "MCP"). `AdrCoverageContext` gives the judge the title **plus a bounded body excerpt** (leads with the Status/summary line and opening prose, whitespace-collapsed, capped per ADR). Verified live: with body context the MCP dep no longer surfaces as undocumented. Trades some recall for precision (fuller context → more abstention) — an acceptable bias for an advisory; excerpt length is the knob.
- **Reverse-examination → tamp-findings (`FindingsDiagnosticsClient`).** `IDiagnosticsIngestClient` POSTs the `undocumented-decision:<kind>` advisory notes (`diagnostic.emitted`) to findings' `POST /ingest/diagnostics` (findings ADR 0013) — a **separate** endpoint from `/ingest/conformance` so advisory counts never muddy the conformance verdict counts. findings binds each note to a CV by `provenance.commitSha`, defaults its control to CM-3, and never gates/POA&Ms on it. Proven live against the lab: reverse-examination over tamp → 3 undocumented decisions → `accepted=3`.
- **`ModelConfig.Temperature`.** Optional sampling temperature, **default `null`** (omit → provider default). Deliberately opt-in: the newest Claude models (e.g. `claude-opus-4-8`) have *deprecated* `temperature` and reject the request if it's sent. Attestation reproducibility comes from freezing the verdict + provenance, not from this knob; it exists for OpenAI-compatible/older endpoints that still honor it. Threaded through both adapters (dropped on the wire when null).

### Changed

- **Local-model robustness (from the model eval).** Three fixes so smaller/thinking models fail *diagnosably* instead of cryptically:
  - **Default `MaxTokens` 4096 → 8192.** Rule extraction emits a sizeable JSON array; 4k silently truncated it (Sonnet in the eval), surfacing only as a downstream parse error.
  - **Truncation is now a clear error.** Both adapters read the provider's stop signal (Anthropic `stop_reason: "max_tokens"`, OpenAI-compatible `finish_reason: "length"`) and throw *"response was truncated at max_tokens (N); raise ModelConfig.MaxTokens"* instead of returning cut-off JSON. (This reclassified a local model's earlier "no JSON found" as what it really was — a truncated thinking response.)
  - **JSON extraction tolerates reasoning output.** `LlmRuleExtractor` now strips inline `<think>`/`<thinking>` blocks (whose braces would fool the object scan) and prefers a fenced ```json block before falling back to the outermost `{…}` — so verbose/thinking local models parse.

## [0.1.0] — 2026-09-28 — Agentic ADR-conformance: generate · check · attest

First release. Turns a repo's ADRs into machine-checkable rules, checks code against them (deterministic + model-backed), and emits the `conformance.evaluated` attestation contract from Tamp.Core 1.17.1 (core [ADR 0023](https://github.com/tamp-build/tamp/blob/main/docs/adr/0023-attestation-evidence-contract.md)) — integrated with **tamp-findings** as the authoritative rule store and evidence sink. Proven end-to-end live against a findings lab (tamp-core project): extract → push → fetch → check → ingest → gate, including a real go/no-go block on a genuine drift.

### Added

- **Fetch-from-findings check path (integrated gate).** `ConformanceRunner.CheckFetched(rules, options, semantic?)` runs a rule-set **fetched from tamp-findings** (the authoritative store, ADR 0003) instead of the committed local rules — it groups the flat active set back into per-ADR sets, and has no local-file read and no ADR-file staleness gate (the fetched set *is* the truth). `ICheckAdrConformance` prefers this path automatically when a store + endpoint + token are wired (`IHazConformance.AdrRulesStore` / `FindingsEndpoint` / `FindingsIngestToken`), falling back to the committed local rules for standalone/offline runs. Retires the git rule-lockfile as the authoritative source when the integrated path is on. Proven live: fetch 90 rules → check tamp → blocking gate.
- **Zero-Trust overlay, end to end.** The four ZT/mandate annotations (`ztPillar`/`ztFunction`/`ztStage`/`mandateId`) ride on `AdrRule`, round-trip through generation-push + ruleset-fetch, and — via Tamp.Core 1.17.1 — flow through `ConformanceResult` onto the emitted `conformance.evaluated` event on every path (deterministic, semantic, semantic-without-evaluator). Rule overlay and verdict overlay are one consistent set, so findings scores ZTMM maturity and reconciles binary mandates from the evidence (proven live: `ztPillar` on 21, `mandateId` on 5).

- **Rule model + loader.** `AdrRule` / `AdrRuleSet` and `RuleLoader` — camelCase JSON `adr-rules.json` (the committed "lockfile for architectural intent"), with `IsStale` detecting an ADR that changed without its rules being refreshed (`sourceSha` mismatch).
- **Deterministic conformance check (`ConformanceCheck`).** Pure predicate evaluation (forbidden/required regex, glob-scoped) yielding the four-valued `pass | fail | unknown | error` verdict — a matched forbidden pattern is `fail` with the offending line as evidence; a scope that matched no files is `unknown` (never a silent pass); a fault is `error`. Emits `conformance.evaluated` via `BuildEvents.Conformance(...)`.
- **Rule generation scaffolding (`RuleGeneration`).** `Seed` (empty rule-set stamped with the ADR hash) and `Generate` (via a host-provided `IRuleExtractor`).
- **Reverse-examination triggers (`ReverseExamination`).** Deterministic decision-signal scan feeding a host-provided `IDecisionDetector`; advisory only.
- **Semantic seams.** `ISemanticEvaluator` / `IRuleExtractor` / `IDecisionDetector` — the model-backed plug-in points the deterministic path does not depend on.
- **BYOK model seam + provider-agnostic rule extraction.** `IChatCompletion` (thin provider shim) + `ModelConfig` (endpoint-overridable for gov/Azure/air-gapped endpoints), and `LlmRuleExtractor` — an `IRuleExtractor` that turns ADR prose into rules via any provider, with the extraction prompt, deterministic/semantic classification, calibrated abstention, and JSON parsing all in core (unit-tested without a network).
- **`Tamp.Conformance.Anthropic` adapter.** `AnthropicChat : IChatCompletion` — a thin shim over the Anthropic Messages API (the recommended default), endpoint-overridable, key resolved from `ANTHROPIC_API_KEY` or `~/.claude/credentials.json`, never emitted. Verified end-to-end extracting rules from a live ADR.
- **`Tamp.Conformance.OpenAiCompatible` adapter.** One `OpenAiCompatibleChat : IChatCompletion` that, via a base-URL override, covers **OpenAI, Azure OpenAI, Poolside, and any self-hosted / air-gapped OpenAI-compatible endpoint** (vLLM, Ollama). Configurable auth (`Authorization: Bearer` or Azure's raw `api-key` header), a `ForPoolside` convenience, clean standard payloads (no `cache_control`), and tolerant of an extra `reasoning_content` (Poolside thinking).
- **Target surface + orchestration.** `ConformanceOptions` / `RuleStore` (per-ADR rule-set layout, ADR + code-file discovery) and `ConformanceRunner`: `GenerateRules` (write-to-working-tree only — no git op, so branch protection is respected by construction) and `Check` (read-only; fails closed on **missing** or **stale** rules, runs the deterministic path, routes semantic rules to the evaluator or `unknown`, and honors advisory vs enforcing). Exposed as Tamp.Components-style DIM targets `IAdrRules` (write) and `ICheckAdrConformance` (read-only gate) via `IHazConformance`.
- **Semantic evaluator (`LlmSemanticEvaluator`).** Provider-agnostic `ISemanticEvaluator` over any `IChatCompletion`: an evaluation pass returns a four-valued verdict, and — only on a claimed `fail` — an **adversarial verify pass** confirms it, downgrading any violation that can't re-quote both the ADR text and the exact code line to `unknown` (never a false `fail`). A `fail` lacking quotable evidence is `unknown` without even needing the verify call; file-scope budget-capped; verdict frozen with `modelId` for reproducible evidence.

- **adr-rules store clients (`FindingsAdrRulesClient`).** findings is the authoritative adr-rules store (findings ADR 0012 / tamp-conformance ADR 0003). `PushGeneration` → `POST /projects/self/adr-rules` (whole-set replace; upsert by (adrRef,ruleId), absent rules soft-retire; returns {upserted,retired,active}); `FetchActive` → `GET /projects/self/adr-ruleset` (the active set the analyzer runs). `AdrRule` extended with ZT/mandate annotations (`ztPillar`/`ztFunction`/`ztStage`/`mandateId`/`reviewStatus`); our check definition rides `checkSpec` (opaque to findings, symmetric for us). Bearer `prj_`.
- **ZT ruleset fetch (`FindingsZtProfileClient`).** `IZtProfileClient` fetching findings' `GET /projects/self/zt-profile` (Bearer `prj_`; 404 → not-ZT-scored → null) — the CISA ZTMM model (pillars → functions → stages, cross-cutting folded per-pillar) + the project's operational mandates with an `inForce` flag (the emit-but-flag-dormant contract, driven by the EO registry). findings is the system of record (ADR 0003); the tooling fetches, derives, and posts back.
- **tamp-findings ingest wiring.** `FindingsEvidenceClient` (`IEvidenceIngestClient`) POSTs the canonical BuildEvent stream (NDJSON) to findings' `POST /ingest/conformance` (Bearer `prj_`/`cli_` ingest token); findings filters `conformance.evaluated` and skips the rest, so the whole `TAMP_EVENTS` stream can be forwarded. `FindingsComplianceProfileClient` re-pointed to findings' canonical read path `GET /projects/self/compliance-profile` (un-prefixed; versioning in the body). Both contracts reconciled directly with tamp.findings.
- **Per-project extraction profile + control-framework source.** `ExtractionProfile` injects per-project context (control framework, control example/catalogue hint, project/stack conventions) into the extraction prompt while the integrity clauses (deterministic/semantic split, abstention, strict JSON) stay fixed. `ControlProfileSource` picks the framework via **two mutually-exclusive tracks** — **Manual** (standalone/export) or **FromFindings** (fetch the project's framework + controls from tamp-findings via the ingest token, so extraction matches the exact project the evidence lands in). `FromConfig` enforces the exclusivity fail-closed. `IComplianceProfileClient` + `FindingsComplianceProfileClient` implement the `GET /api/v1/projects/self/compliance-profile` contract.

- **Reverse-examination detector (`LlmDecisionDetector`).** Provider-agnostic `IDecisionDetector`: deterministic `ReverseExamination.Triggers` flag cheap candidates (new dependency, new endpoint, …), then the model judges which are architecturally significant AND uncovered by an existing ADR (abstains generously). `ReverseExamination.Detect(...)` runs the end-to-end flow and surfaces each as an **advisory** SARIF `note` diagnostic (`undocumented-decision:<kind>`) — never blocks. `RuleStore.AdrSummaries` supplies the "known ADRs" context.

### Not yet

- Stamping the resolved framework into the committed `adr-rules` (reproducibility).
- A worked dogfood: committed `adr-rules` for tamp's own ADRs + the gate wired into a build. (Requires the tamp-findings compliance-profile endpoint for the integrated path.)
