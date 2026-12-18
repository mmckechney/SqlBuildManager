<#
.SYNOPSIS
    Checks post-provision environment lookup offline, without running the hook.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$tokens = $null
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $repoRoot 'infra\scripts\postprovision.ps1'), [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) { throw "Unable to parse postprovision.ps1: $parseErrors" }
$helper = $ast.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-AzdEnvValue'
}, $true)
if ($null -eq $helper) { throw 'Post-provision environment helper was not found.' }
. ([scriptblock]::Create($helper.Extent.Text))

$variableName = 'SBM_POSTPROVISION_TEST_VALUE'
$previousValue = [Environment]::GetEnvironmentVariable($variableName)
$state = @{ Calls = 0; ExitCode = 0; Value = 'mwmsbm800' }

function azd {
    if (($args -join ' ') -ne "env get-value $variableName") { throw "Unexpected azd call: $args" }
    $state.Calls++
    $global:LASTEXITCODE = $state.ExitCode
    if ($null -ne $state.Value) { $state.Value }
    Write-Error 'Update available: run winget upgrade Microsoft.Azd' -ErrorAction Continue
}

try {
    [Environment]::SetEnvironmentVariable($variableName, $null)
    $value = @(Get-AzdEnvValue $variableName)
    if ($value.Count -ne 1 -or $value[0] -cne 'mwmsbm800') {
        throw 'The azd update notice must not contaminate the environment value.'
    }

    [Environment]::SetEnvironmentVariable($variableName, 'from-process')
    $value = Get-AzdEnvValue $variableName
    if ($value -cne 'from-process' -or $state.Calls -ne 1) {
        throw 'Process environment values must take precedence without invoking azd.'
    }

    [Environment]::SetEnvironmentVariable($variableName, $null)
    $state.ExitCode = 1
    if ($null -ne (Get-AzdEnvValue $variableName)) {
        throw 'Failed azd lookups must not return a value.'
    }

    $state.ExitCode = 0
    $state.Value = $null
    if ($null -ne (Get-AzdEnvValue $variableName)) {
        throw 'An update notice alone must not become an environment value.'
    }

    Write-Host 'PASS: Post-provision environment lookup ignores azd stderr and preserves process overrides.' -ForegroundColor Green
}
finally {
    [Environment]::SetEnvironmentVariable($variableName, $previousValue)
}
