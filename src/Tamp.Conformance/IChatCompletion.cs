namespace Tamp.Conformance;

/// <summary>
/// The thin provider seam: send a system + user prompt, get text back. Each BYOK adapter
/// (<c>Tamp.Conformance.Anthropic</c>, <c>.OpenAiCompatible</c>, …) implements this as a small HTTP
/// shim; the valuable, provider-agnostic logic (extraction prompt, rule schema, JSON parsing, calibrated
/// abstention) lives in core and is unit-testable without a network call. Keeping providers behind this
/// interface is what makes bring-your-own-key work — including in-boundary / air-gapped endpoints, which
/// only differ by <see cref="ModelConfig.Endpoint"/>.
/// </summary>
public interface IChatCompletion
{
    /// <summary>Complete a single-turn prompt. Implementations return the assistant's text content only.</summary>
    string Complete(string system, string user);

    /// <summary>
    /// Complete a prompt and also surface the provider-reported token usage (#12). Default implementation
    /// calls <see cref="Complete"/> and reports <see cref="ModelUsage.None"/>, so existing implementors keep
    /// working unchanged; the BYOK adapters override this to return real counts. Callers that want usage use
    /// this and feed a <see cref="UsageAccumulator"/>; <see cref="Complete"/> stays the text-only convenience.
    /// </summary>
    ChatResult CompleteWithUsage(string system, string user) => new(Complete(system, user), ModelUsage.None);

    /// <summary>Identifier frozen into the attestation <c>Provenance.ModelId</c> (e.g. <c>anthropic/claude-opus-4-8</c>).</summary>
    string ModelId { get; }
}

/// <summary>
/// Provider-neutral model knobs. The API key is the adapter's concern (each adapter takes it as a
/// <c>Tamp.Secret</c>, core ADR 0005, and reveals it only into the request), not carried here, so core stays
/// independent of any provider's auth.
/// <see cref="Endpoint"/> is the base-URL override that points an adapter at a gov region, Azure, Poolside,
/// or a self-hosted air-gapped endpoint.
/// </summary>
public sealed record ModelConfig
{
    /// <summary>Base URL override; null uses the adapter's default (e.g. the public provider endpoint).</summary>
    public string? Endpoint { get; init; }

    /// <summary>Model identifier as the provider expects it, e.g. <c>claude-opus-4-8</c> or <c>poolside/laguna-s-2.1</c>.</summary>
    public required string ModelId { get; init; }

    /// <summary>
    /// Max output tokens. Defaults to <c>8192</c> — rule extraction emits a JSON array that can be sizeable, and a
    /// too-small budget truncates it into invalid JSON (a silent failure the adapters now turn into a clear
    /// "response truncated" error). Raise it for very large ADRs.
    /// </summary>
    public int MaxTokens { get; init; } = 8192;

    /// <summary>
    /// Optional sampling temperature. <b>Defaults to <see langword="null"/></b> — the field is omitted and the
    /// provider's default applies. This is deliberate: the newest Claude models (e.g. <c>claude-opus-4-8</c>)
    /// have <b>deprecated</b> <c>temperature</c> and reject the request if it is sent, so we never send it unless
    /// asked. Attestation reproducibility does <b>not</b> depend on this knob anyway — a semantic verdict is made
    /// once and <b>frozen</b> with its <c>modelId</c>/<c>commitSha</c>/<c>rulesSha</c> provenance (ADR 0023 /
    /// tamp-findings ADR 0001), never recomputed. Set a value only for a provider/model that still supports it
    /// (many OpenAI-compatible and older endpoints do) when you want to pin sampling.
    /// </summary>
    public double? Temperature { get; init; }
}
