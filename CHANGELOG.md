# Changelog

All notable changes to the openFHIR Firely Server plugin are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

Release notes are generated from this file by the [release workflow](.github/workflows/release.yml):
keep the `## [Unreleased]` section up to date as changes merge. When a release is cut (the version
is entered when dispatching the workflow), the Unreleased section is promoted to that version and
becomes the body of the GitHub release, together with the Firely Server compatibility derived from
the referenced Vonk SDK version.

## [Unreleased]

## [2.1.0] - 2026-12-30

- **Firely Server:** 6.5 or later (Vonk SDK `6.5-*`)

### Added

- `OpenFhirPlugin:Interceptor:Pix:Mode` `pixm` looks EHR IDs up in a central IHE PIXm patient identifier manager and
  reports every EHR there, so that other systems can find a patient's EHRs too. The default, `local`, keeps them on the
  Patient in Firely Server as before.
- In `pixm` mode, a corrected patient identifier is reported for all of the Patient's EHRs. If one of the reports fails,
  the client gets an error, and a Patient with EHRs in several CDRs has the old identifiers reported again.
- `ehrIdSystem` in the CDR registry file: the identifier system of a CDR's EHR IDs in the PIX manager.

### Changed

- Creating a Patient with the same CDR more than once in `X-OpenEhrCdr` creates one EHR there, not one per mention.
- YamlDotNet updated to 18.x, for [GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h).

### Fixed

- Creating a Patient in several CDRs (`X-OpenEhrCdr: local,cloud`) returns the EHR ID of every CDR, not only the first.
- Creating a Patient that already has an EHR ID for the same CDR replaces that ID. Before, the Patient had both, and data
  was stored in the EHR it came with.
- When no EHR can be created for a new Patient, the client gets the complete error. The response was cut off, and
  pointed at the Patient that had just been deleted.

## [2.0.0] - 2026-09-04

- **Firely Server:** 6.5 or later (Vonk SDK `6.5-*`)

Requires **openFHIR 3.0.0 or later** — the plugin now talks to openFHIR through its FHIR-native
operations instead of the legacy REST endpoints.

### Changed

- **Breaking:** FHIR → openEHR conversion now uses `POST /$toopenehr?format=canonical`
  (Bundle body, `application/fhir+json`) instead of the legacy convert endpoint.
- **Breaking:** openEHR → FHIR conversion now uses `POST /$tofhir` with a `Parameters`
  request (`composition`, `templateId`, and `context` with `ehr_id`/`patient`).
- The new operations are addressed at the openFHIR server root (no `/openfhir` prefix);
  errors are returned and parsed as `OperationOutcome`.
- AQL translation still uses the legacy `/openfhir/toaql` endpoint, which has no
  3.0.0 replacement.

### Fixed

- Engine-generated `OperationOutcome` entries and engine-marked `Provenance` entries are
  stripped from `$tofhir` response bundles (with the bundle `total` adjusted);
  mapping-produced `Provenance` resources are preserved.

### Added

- xUnit unit test suite for `OpenFhirClient` (stubbed HTTP, no running server required).
- GitHub Actions CI (build + unit tests) and release workflow; this changelog.
- E2E test hardening: containers are cleaned up after each run, and the Firely Server
  `appsettings.json` used by the E2E stack is tracked in the repository.

## [1.1.0] - 2026-05-26

### Added

- FHIR STU3 support — the plugin now handles STU3, R4, and R5 information models,
  dispatching serialization and Vonk integration per request version.
- Additional IPS sections in the `$summary` (International Patient Summary) operation,
  including `DeviceUseStatement` in the IPS query FHIRPaths.

### Changed

- `toaql` transaction handling amended for newer openFHIR functionality.

### Fixed

- Hardcoded `templateId` in the IPS summary flow — the template is now resolved
  from configuration.

## [1.0.0] - 2026-05-11

Initial release of the openFHIR Firely Server plugin — a port of the Java
[openfhir-hapi-interceptor](https://github.com/openFHIR/openfhir-hapi-interceptor) to a
Firely Server (.NET 8) plugin.

### Added

- Transparent routing of FHIR create/update/delete requests for mapped resource types to an
  openEHR CDR through openFHIR, while unmapped requests pass through to Firely Server.
- FHIR search over openEHR data via openFHIR AQL translation (`toaql`).
- Automatic EHR provisioning in the openEHR CDR when a `Patient` is created, with a
  compensating delete if provisioning fails.
- `$summary` operation producing an International Patient Summary from openEHR data.
- Multi-CDR configuration via `cdrs.yml`.

[Unreleased]: https://github.com/openFHIR/openfhir-firely-plugin/compare/2.1.0...HEAD
[2.1.0]: https://github.com/openFHIR/openfhir-firely-plugin/compare/2.0.0...2.1.0
[2.0.0]: https://github.com/openFHIR/openfhir-firely-plugin/compare/1.1.0...2.0.0
[1.1.0]: https://github.com/openFHIR/openfhir-firely-plugin/compare/1.0.0...1.1.0
[1.0.0]: https://github.com/openFHIR/openfhir-firely-plugin/releases/tag/1.0.0
