<#
.SYNOPSIS
    Checks Azure kubelogin selection offline, without running the hook.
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
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Initialize-AzureKubelogin'
}, $true)
if ($null -eq $helper) { throw 'Post-provision kubelogin helper was not found.' }
. ([scriptblock]::Create($helper.Extent.Text))

$fileName = if ($IsWindows) { 'kubelogin.exe' } else { 'kubelogin' }
$defaultPath = Join-Path (Join-Path $HOME '.azure-kubelogin') $fileName
$wrongPath = Join-Path (Join-Path $repoRoot 'mock-int128') $fileName
$azurePath = Join-Path (Join-Path $repoRoot 'mock-azure') $fileName
$originalPath = $env:PATH
$state = @{
    Existing = @($defaultPath, $wrongPath, $azurePath)
    Commands = @($wrongPath, $azurePath)
    Calls = [Collections.Generic.List[string]]::new()
    DefaultExitCode = 0
    AzureExitCode = 0
}

function Assert-Kubelogin([bool] $condition, [string] $message) {
    if (-not $condition) { throw $message }
}

function Get-Command {
    param($Name, $CommandType, [switch]$All, $ErrorAction)
    Assert-Kubelogin ($Name -eq 'kubelogin' -and $CommandType -eq 'Application' -and $All) 'Only applications on PATH may be considered.'
    foreach ($source in $state.Commands) { [pscustomobject]@{ Source = $source } }
}

function Test-Path {
    param($LiteralPath, $PathType)
    Assert-Kubelogin ($PathType -eq 'Leaf') 'Executable candidates must be files.'
    return $LiteralPath -in $state.Existing
}

$azureHelp = {
    Assert-Kubelogin (($args -join ' ') -eq 'convert-kubeconfig --help') 'Selection must only probe help, not modify credentials.'
    $state.Calls.Add('azure')
    $global:LASTEXITCODE = $state.AzureExitCode
    '--login string: devicecode, azurecli'
}

try {
    Set-Item -LiteralPath "Function:\$defaultPath" -Value {
        Assert-Kubelogin (($args -join ' ') -eq 'convert-kubeconfig --help') 'Default installation must also be checked for Azure support.'
        $state.Calls.Add('default')
        $global:LASTEXITCODE = $state.DefaultExitCode
        '--login string: devicecode, azurecli'
    }
    Set-Item -LiteralPath "Function:\$wrongPath" -Value {
        $state.Calls.Add('int128')
        $global:LASTEXITCODE = 0
        'Usage: kubectl oidc-login'
    }
    Set-Item -LiteralPath "Function:\$azurePath" -Value $azureHelp

    $selected = Initialize-AzureKubelogin
    Assert-Kubelogin ($selected -eq $defaultPath -and ($state.Calls -join ',') -eq 'default') 'The Azure CLI default installation must take precedence over a conflicting PATH application.'
    Assert-Kubelogin ($env:PATH -eq "$(Split-Path -Parent $defaultPath)$([IO.Path]::PathSeparator)$originalPath") 'Child processes must resolve the selected Azure kubelogin before the original PATH.'

    $state.Existing = @($wrongPath, $azurePath)
    $state.Calls.Clear()
    $env:PATH = $originalPath
    $selected = Initialize-AzureKubelogin
    Assert-Kubelogin ($selected -eq $azurePath -and ($state.Calls -join ',') -eq 'int128,azure') 'A conflicting int128 application must be skipped in favor of a compatible application later on PATH.'
    Assert-Kubelogin ($env:PATH.StartsWith("$(Split-Path -Parent $azurePath)$([IO.Path]::PathSeparator)")) 'The compatible PATH application must also be first for Azure CLI and kubectl.'

    $state.Existing = @($defaultPath, $wrongPath, $azurePath)
    $state.DefaultExitCode = 1
    $state.Calls.Clear()
    Assert-Kubelogin ((Initialize-AzureKubelogin) -eq $azurePath) 'A failed help probe must be rejected even when its output advertises Azure support.'

    foreach ($existing in @(@($wrongPath, $azurePath), @())) {
        $state.Existing = $existing
        $state.AzureExitCode = 1
        $env:PATH = $originalPath
        $failure = $null
        try { Initialize-AzureKubelogin } catch { $failure = $_.Exception.Message }
        Assert-Kubelogin ($null -ne $failure -and $failure -match 'az aks install-cli' -and $failure -match 'int128') 'Missing or incompatible installations must fail with actionable instructions.'
        Assert-Kubelogin ($env:PATH -eq $originalPath) 'Failed selection must not change PATH.'
    }

    Write-Host 'PASS: Azure kubelogin selection rejects int128, prioritizes Azure installations, and configures child process lookup.' -ForegroundColor Green
}
finally {
    $env:PATH = $originalPath
    foreach ($path in @($defaultPath, $wrongPath, $azurePath)) {
        Remove-Item -LiteralPath "Function:\$path" -ErrorAction SilentlyContinue
    }
}
