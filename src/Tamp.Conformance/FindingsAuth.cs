using System.Net.Http;
using System.Net.Http.Headers;

namespace Tamp.Conformance;

/// <summary>
/// The one place a tamp-findings ingest token leaves its <see cref="Secret"/> (core ADR 0005): the
/// <c>Authorization: Bearer</c> header of an outgoing request. Every findings client authenticates through here.
/// </summary>
internal static class FindingsAuth
{
    /// <summary>The <see cref="Secret.Name"/> given to a token that arrived as a plain string through an obsolete overload.</summary>
    internal const string TokenName = "FindingsIngestToken";

    /// <summary>Wrap a token that arrived as a plain string (an obsolete overload) so it is handled like any other.</summary>
    internal static Secret Wrap(string ingestToken) => new(TokenName, ingestToken);

    /// <summary>Set <c>Authorization: Bearer &lt;token&gt;</c> and <c>Accept: application/json</c> on <paramref name="request"/>.</summary>
    internal static void Authorize(HttpRequestMessage request, Secret ingestToken)
    {
        ArgumentNullException.ThrowIfNull(ingestToken);
#pragma warning disable TAMP004 // the header is where the token has to be in clear
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ingestToken.Reveal());
#pragma warning restore TAMP004
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// Bridge for a custom client written against the string member: reveal the token to hand it over. Used only by
    /// the default implementations of the interfaces' <see cref="Secret"/> members.
    /// </summary>
    internal static string RevealForLegacyImplementation(Secret ingestToken)
    {
        ArgumentNullException.ThrowIfNull(ingestToken);
#pragma warning disable TAMP004 // the implementation only accepts a string
        return ingestToken.Reveal();
#pragma warning restore TAMP004
    }
}
