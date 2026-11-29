# Cadence Studio v1.6.0 — Release Validation

## Release identity

- Version: 1.6.0
- Channel: stable
- Release title: Amazon Music Integration
- Target tag: v1.6.0
- Distribution: GitHub Releases only
- Installation: manual
- Stable automatic-update discovery: unpublished
- Qualified development commit: 315b4975e19725956be15583a94e71a70e2bdb50
- Release branch: release/v1.6.0

## Development qualification

- Release solution build: PASS, zero compilation errors.
- Self-contained Windows x64 publication: PASS.
- Final regression: 10 executable C# suites and one JavaScript suite.
- PASS markers: 467.
- Known duplicate and parent markers: 102.
- Adjusted PASS markers: 365.
- Failures: 0.
- Skips: 0.
- Fresh Amazon authentication: 11/11 owner-reported checks
  on the preceding hardened candidate.
- Corrected recovery panel: 10/10 owner-reported checks.
- Post-crash restart: 7/7 owner-reported checks.
- Controlled browser termination: PASS.
- Local playback containment: PASS.
- Authentication persistence after restart: PASS.
- Frozen source and published assembly integrity: PASS.
- Regression evidence integrity: 30/30 files verified.
- Qualified feature commit synchronized to Forgejo.

PASS markers are not represented as unique test cases.

## Evidence

Development qualification evidence retained on NETZACH:

- Cadence-M38-FinalRegression-20261128-190427
- Cadence-M376-Requalification-20261128-185248
- Cadence-M376-20261128-185052
- Cadence-M37-20261128-183145

Evidence directories are retained outside the public repository.
Browser profiles, authentication state, and private diagnostic data
must not be included in release artifacts.

## Remaining qualification limits

- Genuine WebView2 Runtime-free Windows installation not verified.
- Missing-Runtime fallback tested through isolated simulation.
- Renderer-specific recovery not independently exercised.
- Live negative browser-event enforcement not independently exercised.
- Already-dispatched browser JavaScript cannot be recalled.
- Live authentication qualification covered the tested Amazon US flow,
  not every region or authentication variant.

## Release engineering gates

- [x] Owner approval of v1.6.0 release scope.
- [x] Development candidate qualification.
- [x] Qualified feature synchronized to Forgejo.
- [x] Version metadata and documentation verification.
- [ ] Release candidate build and regression.
- [ ] Self-contained portable qualification.
- [ ] Framework-dependent portable qualification.
- [ ] Installer generation and artifact verification.
- [ ] Release signing and signature verification.
- [ ] Isolated installer upgrade and uninstall qualification.
- [ ] Final release qualification assessment.
- [ ] Main branch integration.
- [ ] GitHub release tag and publication.

Final release commit, package hashes, signing results, and publication
identity remain pending.
