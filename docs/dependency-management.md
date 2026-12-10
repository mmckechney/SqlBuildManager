# Dependency and supply-chain policy

## Central package management

NuGet versions are declared once in `src/Directory.Packages.props`. Project files contain
`PackageReference` entries without version attributes. When adding a package:

1. Add its version to `Directory.Packages.props`.
2. Add the unversioned `PackageReference` to the consuming project.
3. Refresh and commit every changed `packages.lock.json`.

The repository intentionally aligns shared test tooling and Microsoft.Extensions packages to one
version. Update Microsoft.Extensions packages together with `System.Diagnostics.EventLog`:
Hosting depends on EventLog through its logging provider. Use `VersionOverride` only for a
documented compatibility exception.

SqlClient updates also depend on central entries outside the SqlClient family. SqlClient 8.0.0
requires `System.Configuration.ConfigurationManager` >= 10.0.15, and its Azure extension
requires `Azure.Core` >= 1.65.0. Keep those floors compatible before using the solution-level
NuGet updater, which can restore each package change before applying the next one.

Keep central entries for directly referenced packages and documented security/compatibility
pins only. Transitive pinning is enabled, so an otherwise unused `PackageVersion` can cause
a downgrade error when a parent package is updated. Remove unnecessary entries rather than
adding project-level overrides. Keep the Pkcs and Microsoft.Bcl.Cryptography security pins
until their parent dependencies require patched versions; do not remove generated transitive
entries from lock files.

For a coordinated update, run `.\scripts\utility\update_sbm_nuget.ps1` from any directory
with `dotnet-outdated-tool` installed. It applies upgrades without intermediate restore checks,
then refreshes all lock-file roots and builds the solution. High and critical audit findings
fail the restore, as in CI; review major-version changes before accepting them. Updating
packages individually in an IDE can temporarily produce downgrade errors; update the
related packages together before restoring.

## Reproducible restore

Every project has a committed `packages.lock.json`. Normal local restores may update a lock file;
CI and container builds use locked mode and fail when a project file, central version, and lock file
do not agree.

Refresh locks after an intentional dependency change:

```powershell
dotnet restore .\src\SqlBuildManager-console.sln --force-evaluate
dotnet restore .\src\SqlBuildManager.DbInformation.UnitTest\SqlBuildManager.DbInformation.UnitTest.csproj --force-evaluate
dotnet restore .\src\SqlBuildManager.SqlBuild.Benchmarks\SqlBuildManager.SqlBuild.Benchmarks.csproj --force-evaluate
```

Verify the committed graph:

```powershell
dotnet restore .\src\SqlBuildManager-console.sln --locked-mode
dotnet restore .\src\SqlBuildManager.DbInformation.UnitTest\SqlBuildManager.DbInformation.UnitTest.csproj --locked-mode
dotnet restore .\src\SqlBuildManager.SqlBuild.Benchmarks\SqlBuildManager.SqlBuild.Benchmarks.csproj --locked-mode
```

`Directory.Build.props` enables NuGet auditing for direct and transitive packages. CI treats high
and critical advisories (`NU1903` and `NU1904`) as errors.

## Automated controls

Pull requests run:

- CodeQL analysis.
- Verified-secret scanning with TruffleHog.
- Locked NuGet restore and vulnerability auditing.
- A local container build followed by Trivy high/critical vulnerability scanning.

Images are pushed only after the vulnerability scan succeeds. Published images include BuildKit
SBOM and provenance attestations, plus a GitHub build-provenance attestation. Dependabot tracks
NuGet, Docker base images, and GitHub Actions.

GitHub secret scanning and push protection are repository settings, not workflow files. Enable both
under **Settings > Code security and analysis** in addition to the pull-request scanner.

## Container distribution

The production CLI and RelayProxy use framework-dependent .NET 11 output on the matching
`mcr.microsoft.com/dotnet/runtime:11.0-resolute` image. Dockerfiles copy central package metadata, project
manifests, and lock files before source so source-only changes reuse the restore layer. Test images
retain the SDK runtime because they execute `dotnet vstest`.
