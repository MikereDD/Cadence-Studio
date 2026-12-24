# Production HTTPS verification of the installer updater

Status (2026-12-24): **the Stage 2 update passed**, `1.9.1-dev.1` to `1.9.1-dev.2`, development sequence 1. By owner decision its live negative checks were not repeated, because the same cases had passed against isolated feeds. The storage host that served the download was not recorded. **Stage 3 has not been executed.** Each stage needs its own owner authorization; signing and publication are owner actions.

## What is already covered, and what is not

`tests/CadenceStudio.InstallerFeed.Tests` drives the shipped `HttpsInstallerUpdateFeed` over real TLS: production URLs, origin and redirect rules, size and time limits, signature, replay and corruption handling. Its server is on loopback and its signing key is `cadence-test-only`. It therefore says nothing about:

- the real certificate chains and names of `raw.githubusercontent.com`, `github.com` and GitHub's release storage;
- GitHub's actual redirect targets, headers and caching (`raw.githubusercontent.com` may serve an old document for some minutes);
- the production key `cadence-release-2026-01` and the production signing process;
- proxies and TLS inspection on user networks.

Those can only be established by the stages below. The stable channel is not production-verified until Stage 3 passes.

## Stage 1: bridge published, installer feed absent

Precondition: owner has authorized the v1.8.1 release. `updates/stable/installer-manifest.json` does not exist.

1. Owner signs `CadenceStudio-1.8.1-win-x64-Setup.exe`; the `.sig` is uploaded beside it.
2. On a disposable Windows environment **with networking**, download both from the GitHub release and run `Verify-CadenceRelease.ps1`. Expected: `VERIFIED … cadence-release-2026-01`, and the SHA-256 equals the qualified candidate's.
3. Install over v1.8.0. In Settings → Updates choose *Check for updates*.
   Expected: "No stable installer update is published yet." This is a live 404 over production TLS.
4. Repeat step 3 with networking disabled. Expected: "could not reach the approved feed".
5. With v1.7.0 and v1.8.0, check for updates. Expected: no v1.8.1 offer (the legacy document carries none).

Stop if any result differs.

## Stage 2: development-channel canary

Purpose: one complete automatic update over production HTTPS, with production signatures, without offering anything to stable users.

Precondition: owner authorizes two development builds and one development manifest. `ProductInfo.UpdateChannel` is `development` in both builds, so they read `updates/development/installer-manifest.json`; stable clients never request that path. The builds use the production trust anchor and production transport, **not** `CadenceQualificationBuild`.

1. Build `1.8.1-dev.1` and `1.8.1-dev.2` from the qualified commit with only version and channel changed. `installer/CadenceStudio.iss` currently derives `VersionInfoVersion` from the version and accepts only numeric versions, so this needs a small packaging change first, reviewed and qualified before the canary.
2. Owner signs both Setups and the development manifest (sequence above every development sequence ever used). Publish dev.2 as a GitHub **prerelease** and then the manifest.
3. In a disposable networked environment install dev.1 and update through the UI. Record the DNS names contacted, every redirect host, the certificate issuers, `transaction.json`, `updater.log` and `setup.log`.
   Expected: Committed; dev.2 running; registration, shortcuts, uninstaller and user data preserved; only the approved hosts contacted.
4. Negative checks against the live feed, each expected to change nothing:
   - replace the manifest with the previous one (lower sequence): rejected as a rollback;
   - publish a manifest whose `.sig` belongs to another document: rejected;
   - delete the release asset after the manifest is offered: "Release download returned HTTP 404", no partial file;
   - disconnect the network during the Setup download: fails, a retry succeeds.
5. Recover the development feed by publishing a newly authorized higher sequence. Never re-use or lower a sequence.

## Stage 3: stable activation

Precondition: Stage 2 passed, and v1.8.2 (or later) is qualified and separately authorized. Stable activation for v1.8.1 itself serves no purpose: only installations that already run v1.8.1 read the installer feed.

1. Run the publisher cross-manifest check from Typezer∅ Release Standards (`scripts/Test-UpdateManifestSet.ps1`) on the exact documents to publish, together with the documents they replace.
2. Publish the signed Setup and `.sig`, download them again from GitHub and compare hashes, and only then publish the manifest and its signature together.
3. In a disposable networked environment update a clean v1.8.1 installation. Expected: Committed.
4. Confirm that v1.7.0 and v1.8.0 are still not offered the release.
5. Withdrawal: delete `installer-manifest.json` and `.sig` (clients report no update), or supersede with a higher sequence. A client that saw a sequence never accepts a lower one.

## Record for each stage

Date, operator, authorization reference, commit, artifact SHA-256 values, document sequence, URLs with redirect hosts, certificate issuers and validity, results of every numbered step, and transaction evidence.
