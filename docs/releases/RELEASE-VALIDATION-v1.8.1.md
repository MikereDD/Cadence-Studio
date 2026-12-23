# v1.8.1 release validation — Windows x64

Qualified application source: `f014a8e0f297fd7e441e3e36da4611a9fa03e5da`. Production Setup SHA-256: `2b0cbedae2e4234a9f0badedd6570ab1eea9c8d84bb6d6d3e2eb193aead9fcaf`. A later documentation-only revision is not a new build. The packaged v1.8.0 README and release notes are superseded by [these instructions](RELEASE-NOTES-v1.8.1.md). Do not regenerate the installer from the documentation revision and reuse the original hash.

Guarded matrix: 21 suites, 1,465 checks; Sandbox S1–S5: 335 checks; independent S5 repeat: 75. Production and qualification receipts agree on 679 of 684 entries; both Core copies, the app, Infrastructure and generated release metadata differ as reviewed. Sandbox testing used qualification materials, not production HTTPS. See [bridge contract](../UPDATER-INSTALLER-BRIDGE.md) and [staged verification](../UPDATER-PRODUCTION-HTTPS-VERIFICATION.md).

Before distribution require independent detached signature verification, approval of the disclosed reboot gap and review of installed documentation. No legacy feed offer. Qualify development delivery before stable activation for a later release. N-02 follow-up for v1.8.2: distinguish PID reuse from live Setup without losing fail-closed protection; test both cases and real reboot recovery. ARM64 and actual power loss remain unqualified.
