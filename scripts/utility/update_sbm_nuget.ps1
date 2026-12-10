<#
.SYNOPSIS
    Updates NuGet packages, refreshes lock files, and builds the solution.
.DESCRIPTION
    Uses the installed dotnet-outdated-tool to upgrade packages without intermediate
    restores, then restores all lock-file roots and builds the solution.
.PARAMETER update
    When true, runs package upgrades before restoring and building. Default: true.
#>
[CmdletBinding()]
param (
    [Parameter()]
    [bool] $update = $true
)

$srcPath = Join-Path $PSScriptRoot '..\..\src'
$solution = Join-Path $srcPath 'SqlBuildManager-console.sln'
$lockRoots = @(
    $solution
    (Join-Path $srcPath 'SqlBuildManager.DbInformation.UnitTest\SqlBuildManager.DbInformation.UnitTest.csproj')
    (Join-Path $srcPath 'SqlBuildManager.SqlBuild.Benchmarks\SqlBuildManager.SqlBuild.Benchmarks.csproj')
)

if ($update) {
    dotnet outdated $srcPath --recursive --upgrade --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'NuGet upgrade failed.' }
}

foreach ($root in $lockRoots) {
    dotnet restore $root --force-evaluate '-warnaserror:NU1903,NU1904'
    if ($LASTEXITCODE -ne 0) { throw "NuGet restore failed for $root." }
}

dotnet build $solution --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Solution build failed.' }