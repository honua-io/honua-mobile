# Publishing Honua Mobile packages publicly

Honua Mobile has one immutable public release lane:
`mobile-dotnet-vX.Y.Z[-prerelease]` publishes `Honua.Mobile.Sdk`,
`Honua.Mobile.Offline`, `Honua.Mobile.Maui`, `Honua.Mobile.Maui.Maps`, and
`Honua.Mobile.Offline.Tasks` to nuget.org.

The lane builds once, retain the exact package bytes as workflow artifacts,
publish only from a verified signed annotated tag, verify an anonymous
consumer install from the public registry, and only then create a GitHub
Release with checksums. A failed public-consumer job is a failed release even
when the registry accepted the upload.

## One-time registry setup

The lane uses nuget.org Trusted Publishing (GitHub Actions OIDC), matching
`honua-sdk-dotnet`: no long-lived NuGet credential is
stored in this repository. The repository owner must complete these actions
outside GitHub:

1. On nuget.org, signed in as the Honua owner account (`makanikai`), add a
   Trusted Publishing policy for repository owner `honua-io`, repository
   `honua-mobile`, workflow file `publish-dotnet-mobile.yml`, environment
   `public-nuget`. Grant the policy permission to publish new packages for the first
   release of each ID, including `Honua.Mobile.Offline.Tasks` and
   `Honua.Mobile.Maui.Maps`. The account must
   control the selected IDs (reserve the `Honua.Mobile.*` prefix if desired).
2. Create a protected GitHub environment named `public-nuget` in this
   repository and require the desired human reviewers. In its deployment rules,
   allow the tag pattern `mobile-dotnet-v*`. It needs no secrets.

Never put a credential in `NuGet.config`, `.npmrc`, workflow inputs, release
notes, or repository variables.

## .NET prerequisite

The mobile packages consume the `Honua.Sdk.*` train pinned by
`HonuaSdkDotNetTrainVersion` in `Directory.Build.props`. Every transitive SDK
package for that exact version must already be on nuget.org. The package-smoke
job installs the locally packed mobile packages using only a local source and
nuget.org, so a missing private-only dependency fails before publication.

The mobile release uses the public Honua .NET SDK `6.4.0` train. The
optional `Honua.Mobile.Offline.Tasks` adapter targets .NET 11 and uses the typed
asset-request API in `Honua.Sdk.Field` `6.4.0`, pinned by
`HonuaWorkTasksSdkVersion` in `Directory.Build.props`.
To validate a public Field SDK version before adopting it, supply
`work_tasks_sdk_version` on a manual dry run. Signed releases require the
checked-in pin. The smoke job restores the adapter as the
only Mobile reference in its test project, checks the installed package bytes
and dependency versions, and exercises its offline queue and retry behavior.

The Windows packaging job builds the 2D map host from `src/Honua.Mobile.MapHost`
and ships one `Honua.Mobile.Maui.Maps` NuGet package with the neutral .NET 11
and Windows assemblies. When additional platform handlers ship, their native
build jobs must supply their target assemblies for the same package.
Applications get the prebuilt host through NuGet. The default 2D host includes
MapLibre and PMTiles. CesiumJS is reserved for the opt-in
`Honua.Mobile.Maui.Scenes` package.

The job restores fresh neutral and Windows consumers, checks the installed
candidate package bytes and runs the neutral controller. Chromium loads the
Windows consumer's deployed `HonuaMapAssets` and renders offline tiles. The
release job downloads that verified Maps package by workflow artifact ID and
includes it in the checksum set.

## Cut the .NET package set

1. Set `<PackageVersion>` in `Directory.Build.props` (inherited by all five
   package projects). Merge to protected `trunk` and let required CI pass.
2. Run the release candidate dry run on that commit. Use the checked-in version.

   ```bash
   gh workflow run publish-dotnet-mobile.yml --ref trunk \
     -f version=0.1.0-alpha.5 -f dry_run=true -f release_candidate=true
   ```

3. Record the successful run ID and dispatch the signing workflow while the
   validated commit is still the head of protected `trunk`. Substitute that run
   ID for `RUN_ID`.

   ```bash
   gh workflow run sign-dotnet-mobile.yml --ref trunk \
     -f version=0.1.0-alpha.5 -f candidate_run_id=RUN_ID
   ```

   The signer checks the dry-run receipt and package versions, verifies the
   Sigstore signature locally, and pushes the tag with the Honua GitHub App. A
   retry validates any existing remote tag against the signer and source commit.

4. Approve the `public-nuget` job after Package Smoke verifies the tag and its
   target against the pinned release policy. The workflow also accepts
   GitHub-verified OpenPGP or SSH signatures. The publish job checks that all
   five package versions are absent before pushing any member of the set.
5. Require the anonymous nuget.org restore and GitHub Release jobs to pass.

NuGet package versions cannot be replaced. Any content correction requires a
new version and tag. Publication is not atomic: if nuget.org accepts only part
of the set before a later push fails, do not rerun the tag workflow. Advance
all selected package versions and cut a new signed tag so the workflow never
treats a pre-existing public package as the artifact built by a different run.

## Public evidence

A completed release has all of these independent signals:

- the exact version is visible through the unauthenticated registry endpoint;
- the workflow's anonymous restore job passed with no private feed;
- the GitHub Release is tied to the signed source tag;
- release assets include `SHA256SUMS`;
- GitHub build-provenance attestations exist for the uploaded package bytes;
- the workflow run identifies the exact source commit and environment approval.
