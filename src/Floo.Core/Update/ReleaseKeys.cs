namespace Floo.Core.Update;

/// <summary>
/// The public halves of the keys that sign Floo releases, as base64 SubjectPublicKeyInfo
/// (ECDSA P-256). A release is installed only if one of these signed it.
///
/// The private half is kept on the PC that builds releases, encrypted for its Windows user
/// (see tools/Floo.Release). To move to a new key, add it here, release once signed with the
/// old key, and then sign with the new one; remove the old key a release later.
/// </summary>
public static class ReleaseKeys
{
    public static IReadOnlyList<string> Trusted { get; } =
    [
        // Key id 376a5c97e44259a2, made 2026-12-06.
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEG4SCRg4XEnwYA8P/wAl5V6B1BsS1v67SyK8PXmA5Ac7edhCxbRSn86RAST5YTj10q2vhErG31XpeFb0L4K43kQ==",
    ];
}
