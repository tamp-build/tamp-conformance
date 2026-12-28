using System.Text.Json;

namespace Tamp.Conformance.Quality;

/// <summary>
/// One condition of a quality gate, as the source evaluated it. <see cref="Status"/> is the source's
/// RAW level (e.g. Sonar "OK" / "ERROR" / "WARN"), preserved verbatim for the evidence panel — the
/// overall <see cref="QualityGateVerdict.Status"/> is the mapped pass/fail/warn.
/// </summary>
public sealed record GateCondition(string Metric, string Op, string Threshold, string Actual, string Status);

/// <summary>
/// A quality-gate verdict — an attested external control result. The tool/CI already rendered the
/// decision; the producer only reports it (findings decides whether it blocks). Maps to Shape 3
/// (POST /ingest/quality-gate → the qualityGate gate).
/// </summary>
/// <param name="Source">
/// The server that rendered the verdict, shown with the evidence: <c>sonarcloud:&lt;projectKey&gt;</c> or
/// <c>sonarqube:&lt;host[:port]&gt;:&lt;projectKey&gt;</c> when <see cref="SonarCloudFetcher"/> fetched it, plain
/// <c>sonarqube</c> when the server is not known.
/// </param>
/// <param name="Status">Mapped pass/fail/warn, or unknown.</param>
/// <param name="AnalysisId">The analysis the verdict belongs to, when known.</param>
/// <param name="Conditions">The conditions as the source evaluated them.</param>
/// <param name="Measures">Numeric measures reported with the verdict.</param>
public sealed record QualityGateVerdict(
    string Source,
    string Status,
    string? AnalysisId,
    IReadOnlyList<GateCondition> Conditions,
    IReadOnlyDictionary<string, double> Measures);

/// <summary>Parses a SonarQube <c>measures/component</c> response into a <see cref="QualityGateVerdict"/>.</summary>
public static class SonarQualityGate
{
    private static readonly string[] MeasureMetrics =
        { "bugs", "vulnerabilities", "code_smells", "security_hotspots", "ncloc", "sqale_index" };

    private const string UnknownServer = "sonarqube";

    /// <summary>Parse a response whose server is not known: the verdict's source is <c>sonarqube</c>.</summary>
    /// <param name="measuresJson">The <c>measures/component</c> response (must include alert_status + quality_gate_details).</param>
    /// <param name="analysisId">The analysis this was pinned to.</param>
    public static QualityGateVerdict Parse(string measuresJson, string? analysisId = null) =>
        Parse(measuresJson, analysisId, source: null);

    /// <summary>Parse a response and record which server it came from.</summary>
    /// <param name="measuresJson">The <c>measures/component</c> response (must include alert_status + quality_gate_details).</param>
    /// <param name="analysisId">The analysis this was pinned to.</param>
    /// <param name="source">The verdict's <see cref="QualityGateVerdict.Source"/>; <c>sonarqube</c> when null or blank.</param>
    public static QualityGateVerdict Parse(string measuresJson, string? analysisId, string? source)
    {
        using var doc = JsonDocument.Parse(measuresJson);
        var measures = new Dictionary<string, string>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("component", out var comp) &&
            comp.TryGetProperty("measures", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
            {
                var metric = m.TryGetProperty("metric", out var mk) ? mk.GetString() : null;
                var value = m.TryGetProperty("value", out var mv) ? mv.GetString() : null;
                if (metric is not null && value is not null) measures[metric] = value;
            }
        }

        var status = MapStatus(measures.GetValueOrDefault("alert_status"));
        var conditions = ParseConditions(measures.GetValueOrDefault("quality_gate_details"));

        var numeric = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var metric in MeasureMetrics)
            if (measures.TryGetValue(metric, out var v) && double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var d))
                numeric[metric] = d;

        return new QualityGateVerdict(
            string.IsNullOrWhiteSpace(source) ? UnknownServer : source, status, analysisId, conditions, numeric);
    }

    private static string MapStatus(string? alertStatus) => (alertStatus ?? "").ToUpperInvariant() switch
    {
        "OK" => "pass",
        "ERROR" => "fail",
        "WARN" => "warn",
        _ => "unknown",
    };

    private static IReadOnlyList<GateCondition> ParseConditions(string? qualityGateDetails)
    {
        var list = new List<GateCondition>();
        if (string.IsNullOrWhiteSpace(qualityGateDetails)) return list;
        JsonDocument details;
        try { details = JsonDocument.Parse(qualityGateDetails); }
        catch { return list; }
        using (details)
        {
            if (!details.RootElement.TryGetProperty("conditions", out var conds) || conds.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var c in conds.EnumerateArray())
            {
                list.Add(new GateCondition(
                    Metric: Str(c, "metric") ?? "",
                    Op: Str(c, "op") ?? "",
                    Threshold: Str(c, "error") ?? "",
                    Actual: Str(c, "actual") ?? "",
                    Status: (Str(c, "level") ?? "").ToUpperInvariant())); // raw Sonar level, verbatim
            }
        }
        return list;
    }

    private static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
