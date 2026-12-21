namespace CadenceStudio.Core.Updates;

// QUALIFICATION BUILD ONLY. Replaces src/CadenceStudio.Core/Updates/ReleaseTrustAnchor.cs when
// CadenceQualificationBuild=true. The key is the repository's published test-only fixture key
// (tests/SigningFixture.Core/test-only-private.pem); it has no production authority.
internal static class ReleaseTrustAnchor
{
    internal static IReadOnlyList<ReleaseTrustKey> Keys { get; } =
    [
        new ReleaseTrustKey(
            "cadence-test-only",
            ReleaseTrustRole.Release,
            ReleaseKeyLifecycle.Active,
            "ecdsa-sha256",
            256,
            "8ad0ccf7274bb153f1e8c31c986b59d44c4c690a036168534f9337f0362894fb",
            """
-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEavsFOOpCTpCrLfbSKfrTWmZ6l2/W
k+NWP7SvtoihuCA3PXsQoHLEdui+l+V8FhURsATb1gSxqBR79V7pmRM7Bw==
-----END PUBLIC KEY-----
""")
    ];
}
