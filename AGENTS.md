# AGENTS.md — PclIO

Read [CONTRIBUTING.md](CONTRIBUTING.md), [README.md](README.md) and the relevant format documentation first. These instructions supplement them; keep changes focused and follow existing code conventions.

## Project boundaries

- `src/PclIO`: managed point-cloud readers, models, format detection, streaming points and exporters. Keep the engine independent of IOScene; it never writes to the console or contacts the network. Report non-fatal problems through `PclDocument.Warnings`.
- `src/PclIO.Scene`: converts to IOScene in metres and owns that adapter boundary. `src/PclIO.Cli` combines the two and owns command-line behavior.
- `tests/PclIO.Tests` and `tests/PclIO.Scene.Tests`: regression tests for the engine and scene adapter. Update [format support](docs/format-support.md) when capabilities or limitations change.

## Build and validation

Use the SDK selected in `global.json` and install both .NET 8 and .NET 10 runtimes. From the repository root:

```sh
dotnet restore PclIO.slnx
dotnet build PclIO.slnx -c Release --no-restore
dotnet format PclIO.slnx --verify-no-changes --severity error --no-restore
dotnet test PclIO.slnx -c Release --no-build
```

Run focused tests during development; validate behavior changes for both target frameworks (the solution test command runs both). Keep warnings as errors in `src`; preserve nullability, formatting and XML documentation on public APIs. CI covers Windows, Linux and macOS.

Validate reader and exporter changes against known synthetic points, coordinate transforms, units, point counts and channel values. Keep streaming behavior and avoid whole-cloud buffering. Do not invent missing data; make unsupported cases explicit. Preserve deterministic output (invariant culture and ordinal ordering). Compare before/after outputs for affected exports outside the repository, documenting intentional differences.

## Clean-room development and fixtures

Write original code based on observed file data and public standards. Do not copy or translate code, tables or constants from other implementations, vendor software, SDKs, headers or binaries; do not use vendor-internal symbol names or publish detailed proprietary format notes. Follow [CONTRIBUTING.md](CONTRIBUTING.md) for neutral descriptions of necessary format facts. Treat all input as untrusted and preserve existing validation and resource limits.

Build synthetic test inputs in tests. Locate optional real files only through `TestFiles`; `PCLIO_TEST_FILES` or local uncommitted `test_files` enables private-fixture tests. See [fixture policy](docs/test-fixtures.md). Never commit scans, models, customer data or details such as private filenames, paths, site names, scanner serials, GUIDs or counts. Keep private fixture information and personal data out of commits, PRs and docs.

## Pull requests

Add regression tests for behavior changes and note commands, results, skipped checks, and before/after comparisons in the PR. Use small, reviewable diffs and imperative commit messages. Do not merge, tag or publish a release without maintainer authorization.
