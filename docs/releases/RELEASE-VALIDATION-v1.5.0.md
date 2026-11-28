# Cadence Studio v1.5.0 — Release Validation

Status: PENDING — NOT AUTHORIZED FOR PUBLICATION

- Application: Cadence Studio
- Version: 1.5.0
- Channel: stable
- Source: https://github.com/MikereDD/Cadence-Studio
- Target tag: v1.5.0
- Manifest schema: 3 (Cadence implementation)
- Updater protocol: 3
- Minimum compatible updater protocol: To be verified
- Source commit: PENDING
- Tag commit correspondence: PENDING

## Candidate qualification evidence

### Source and review

- Feature and release preparation merged into release/v1.5.0.
- Candidate application-code commit: 379e117126184d1b608e4a96ca52028c1d74713d
- GitHub pull request: #2
- PR state at review: OPEN, MERGEABLE.
- GitHub CI: No checks reported.
- Final main commit and v1.5.0 tag: PENDING.

### Build and regression verification

- Debug application build: PASS, 0 errors.
- Full Release solution build: PASS, 0 errors.
- Release build analyzer warnings: 152.
- git diff --check: PASS.
- Seven local regression suites: PASS.
- Library M3: 33 checks, 0 failures.
- Startup isolation: 9 checks, 0 failures.
- Manifest security: 18 checks, 0 failures.
- Audio, Library, Library V2 and Library UI: PASS.

### Manual feature verification

- Telegram Desktop audio sharing demonstrated.
- Telegram recipient selection and final confirmation remain in Telegram.
- Theme-aware Telegram icon visually verified in Dark Monochrome,
  Aurora Pulse and Obsidian Gold.
- Playlist destination dialog and dark styling visually verified.
- Playlist creation demonstrated with 2-track and 3,433-track examples.
- Large-playlist optimization compiled and manual testing performed.
- Dedicated benchmark timings and automated deletion tests: PENDING.

### Outstanding release gates

- Final merged main commit and tag verification.
- Final source-specific installer and both portable packages.
- SHA-256 and detached signatures for the rebuilt final assets.
- Windows platform signing identity review.
- Final installer upgrade and user-state preservation verification.
- Feature-specific failure-path and large-playlist performance coverage.
- Asset publication and published-byte verification.

Earlier v1.5.0 packages were signed and independently verified,
but they were built before commit 379e117. They must not be reused
as final release assets.

Existing Windows executables and installer were observed as
Authenticode NotSigned. Detached signatures do not replace
Windows platform signing identity verification.

Manual installation remains the planned distribution method.
Stable automatic-update discovery is not activated.

The successful tests above do not constitute approval to publish.
Any remaining deviation must be documented and explicitly approved.
## Qualification checklist

- [ ] Release build passed for final source commit
- [ ] Feature-specific failure-path tests passed
- [ ] Library and Queue context-menu GUI tests passed
- [ ] Windows installer and both portable packages built
- [ ] Every release asset SHA-256 verified
- [ ] Required detached signing and verification completed
- [ ] Application and updater signing identities verified
- [ ] Release identity and version metadata consistent
- [ ] Windows isolated install and upgrade tested
- [ ] Existing user state preserved
- [x] Startup/recovery and relevant security regressions passed
- [x] Update-discovery limitation explicitly documented
- [ ] Final tag resolves to recorded source commit
- [ ] Published GitHub assets match validated artifacts
- [ ] Known deviations documented and approved

No stable online update manifest is to be published as part of
this manual-install release without separate authorization and validation.