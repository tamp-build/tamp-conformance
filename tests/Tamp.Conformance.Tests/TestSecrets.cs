namespace Tamp.Conformance.Tests;

/// <summary>Wraps a test credential in a <see cref="Secret"/>, the way a build's <c>[Secret]</c> parameter arrives.</summary>
internal static class TestSecrets
{
    public static Secret Key(string value) => new("test-key", value);
}
