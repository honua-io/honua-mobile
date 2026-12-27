# Honua Mobile Agent Skills

Agent skills in this directory give coding agents concise, verified procedures
for building .NET MAUI and offline-first field applications on `Honua.Mobile.*`
(`0.1.0`, `Honua.Sdk.*` `7.0.0`, `net11.0`).

## Available skills

| Skill | Focus |
| --- | --- |
| [offline-replica-sync](offline-replica-sync/SKILL.md) | Encrypted GeoPackage and native gRPC replica sync, atomic local edits, conflict resolution, upload acknowledgements, and offline XYZ tile storage |
| [gps-geofence-capture](gps-geofence-capture/SKILL.md) | Foreground GPS capture, external GNSS metadata evidence, battery-safe background lifecycles, and SDK geometry geofence workflows |
| [spki-pinning-and-auth](spki-pinning-and-auth/SKILL.md) | Platform secure token storage, OAuth token refresh, additive SPKI SHA-256 certificate pinning, and credential-safe HTTP pipelines |

## Verification

Every skill in this directory is checked automatically by two gates:

1. **Compile gate (`scripts/check-doc-snippets.py`)** — extracts every fenced
   C# block from every `SKILL.md` and compiles it against freshly packed
   `Honua.Mobile.*` NuGet packages with `TreatWarningsAsErrors=true`.
2. **Contract and runtime suite (`tests/Honua.Mobile.Maui.Tests/AgentSkillsVerificationTests.cs`)**
   — enforces valid `SKILL.md` frontmatter, line budget (`<= 120` lines), and
   executes every skill's offline storage, location/geofence, SPKI pinning,
   and token-refresh workflows against real SDK implementations.
