# Developer documentation

[Documentation home](../README.md) · [Build instructions](../../README.md#development) · [Contributor guide](../CONTRIBUTING.md)

## Understand the application

- [Architecture](ARCHITECTURE.md) describes the WinUI host, Rust service, data stores and process boundaries.
- [Commands and events](PARITY_GATE.md) maps UI commands to service methods, tests and manual checks.
- [Plugins](../PLUGINS.md) describes the SDK, example project and package layout.
- [Transfer engine](../TRANSFER_TUNING.md) details copy strategies, retries and recovery. [Route calibration](TRANSFER_CALIBRATION.md) explains how to inspect routing decisions.

## Validate a change

- [Technical debt plan](TECHNICAL_DEBT.md) tracks the release sequence, evidence and remaining field checks.
- [File integrity rules](../INTEGRITY_RULES.md) list the guarantees that tests must preserve.
- [Desktop verification](WINUI_RUNTIME_VERIFICATION.md) covers the running app, UI scenarios and screenshots.
- [Transfer validation](TRANSFER_VALIDATION.md) covers workloads, storage targets and performance comparisons.
- [Validation status](../VALIDATION.md) distinguishes earlier evidence from open checks for the beta.

## Build and publish

- [CI and maintenance](CI_MAINTENANCE.md) covers automated checks and nightly builds.
- [Release process](../../.github/RELEASE.md) covers the first publication, tags and Windows packages.
- [Updater signing](UPDATER_RELEASE.md) explains keys, manifest fields and installer verification.
