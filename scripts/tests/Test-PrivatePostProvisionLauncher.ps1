<#
.SYNOPSIS
    Checks private bootstrap builds, log monitoring and cleanup without Azure calls.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$launcher = Join-Path $repoRoot 'scripts\ContainerRegistry\run_private_postprovision_container.ps1'
$state = @{}
$originalDirectory = [Environment]::CurrentDirectory
$originalLocation = (Get-Location).Path

function azd {
    $global:LASTEXITCODE = 0
    switch ($args[1]) {
        'get-value' { return "mock-$($args[-1])" }
        'get-values' {
            if ($args[-1] -ne 'offline') { throw 'Image cache must read the selected azd environment.' }
            return "POSTPROVISION_IMAGE_BUILD_COMMIT=`"$($state.StoredCommit)`""
        }
        'set' {
            if ($args[2] -ne 'POSTPROVISION_IMAGE_BUILD_COMMIT' -or $args[-1] -ne 'offline') {
                throw 'Bootstrap build commit must be saved independently in the selected environment.'
            }
            $state.StoredCommit = $args[3]
            $state.CommitWrites++
            return
        }
        default { throw "Unexpected azd command: $args" }
    }
}

function git {
    if (($args -join ' ') -ne "-C $repoRoot rev-parse --verify HEAD") {
        throw "Unexpected Git command (the worktree must not be checked for cleanliness): $args"
    }
    $global:LASTEXITCODE = 0
    return $state.Head
}

function az {
    $global:LASTEXITCODE = 0
    switch -Regex ($args -join ' ') {
        '^account show ' { return 'mock-subscription' }
        '^sql server list ' { return @('sql-offline-a', 'sql-offline-b') }
        '^sql server ad-admin list ' {
            return '{"login":"admin@example.invalid","sid":"original-admin"}'
        }
        '^sql server ad-admin update ' {
            $server = $args[[Array]::IndexOf($args, '--server-name') + 1]
            $principal = $args[[Array]::IndexOf($args, '--object-id') + 1]
            $state.AdminUpdates.Add("${server}:$principal")
            return
        }
        '^acr build ' {
            $state.BuildCalls++
            $state.Context = $args[-1]
            if (-not [IO.Path]::IsPathFullyQualified($state.Context) -or
                -not (Test-Path -LiteralPath (Join-Path $state.Context 'Dockerfile'))) {
                throw 'ACR must receive an absolute path to the populated build context.'
            }
            $dockerfileIndex = [Array]::IndexOf($args, '--file')
            if ($dockerfileIndex -lt 0 -or $args[$dockerfileIndex + 1] -ne (Join-Path $state.Context 'Dockerfile')) {
                throw 'ACR must receive the absolute Dockerfile path, not a path relative to the build context.'
            }
            if ((Get-Location).Path -ne $originalLocation) {
                throw 'The launcher must not change into the build context.'
            }
            # Native commands can leave the process directory at their launch location.
            [Environment]::CurrentDirectory = (Get-Location).Path
            if ($state.BuildFails) { $global:LASTEXITCODE = 1 }
            return
        }
        '^container show ' {
            if ($args -notcontains '--query') {
                $global:LASTEXITCODE = 1
                return
            }
            switch ($args[[Array]::IndexOf($args, '--query') + 1]) {
                'provisioningState' { return 'Succeeded' }
                'containers[0].instanceView.currentState.state' {
                    $index = [Math]::Min($state.StateReads++, $state.ContainerStates.Count - 1)
                    return $state.ContainerStates[$index]
                }
                'containers[0].instanceView.currentState.exitCode' { return "$($state.ExitCode)" }
                default { throw "Unexpected container query: $args" }
            }
        }
        '^container create ' { $state.ContainerCreated = $true; return }
        '^container logs ' {
            $index = [Math]::Min($state.LogReads++, $state.Snapshots.Count - 1)
            return $state.Snapshots[$index]
        }
        '^container delete ' { $state.ContainerDeleted = $true; return }
        default { throw "Unexpected Azure command: $args" }
    }
}

function Start-Sleep { param([int] $Seconds) }

function Write-Host {
    param($Object, [switch] $NoNewline, $ForegroundColor)
    if ($NoNewline) { $state.LogOutput.Add([string]$Object) }
}

function Remove-Item {
    param([string] $LiteralPath, [switch] $Recurse, [switch] $Force)
    if ($LiteralPath -ne $state.Context) { throw "Unexpected cleanup path: $LiteralPath" }
    $state.CleanupAttempted = $true
    if ($state.CleanupFails) { throw 'Simulated build context lock.' }
    Microsoft.PowerShell.Management\Remove-Item @PSBoundParameters
}

try {
    $cases = @(
        @{ BuildFails = $true; CleanupFails = $true; Live = $false; ExitCode = 0 }
        @{ BuildFails = $true; CleanupFails = $false; Live = $false; ExitCode = 0 }
        @{ BuildFails = $false; CleanupFails = $true; Live = $false; ExitCode = 0 }
        @{ BuildFails = $false; CleanupFails = $false; Live = $false; ExitCode = 0 }
        @{ BuildFails = $false; CleanupFails = $false; Live = $true; ExitCode = 0 }
        @{ BuildFails = $false; CleanupFails = $false; Live = $true; ExitCode = 17 }
        @{ BuildFails = $false; CleanupFails = $false; Live = $true; ExitCode = 0; StoredCommit = ('a' * 40) }
        @{ BuildFails = $false; CleanupFails = $false; Live = $false; ExitCode = 0; StoredCommit = ('b' * 40) }
    )
    foreach ($case in $cases) {
            $buildFails = $case.BuildFails
            $cleanupFails = $case.CleanupFails
            $state = @{
                BuildFails = $buildFails
                CleanupFails = $cleanupFails
                Context = $null
                Head = ('a' * 40)
                StoredCommit = if ($case.ContainsKey('StoredCommit')) { $case.StoredCommit } else { '' }
                CommitWrites = 0
                BuildCalls = 0
                ContainerCreated = $false
                ContainerDeleted = $false
                CleanupAttempted = $false
                ExitCode = $case.ExitCode
                AdminUpdates = [Collections.Generic.List[string]]::new()
                StateReads = 0
                LogReads = 0
                LogOutput = [Collections.Generic.List[string]]::new()
                ContainerStates = @('Terminated')
                Snapshots = @('Initialization completed.')
            }
            $cacheHit = $state.StoredCommit -eq $state.Head
            if ($case.Live) {
                $state.ContainerStates = @('Running', 'Running', 'Terminated')
                $state.Snapshots = @("Initializing`nERROR 2005", "Initializing`nERROR 2005", "Initializing`nERROR 2005 (HY000)`nFinal status.")
            }
            $failure = $null
            $warnings = @()
            try {
                & $launcher -envName offline -resourceGroupName rg-offline -repoRoot $repoRoot `
                    -deploySqlServer $case.Live -deployPostgreSQL $false -deployMySQL $false `
                    -WarningVariable warnings -WarningAction SilentlyContinue
            }
            catch { $failure = $_ }
            try {
                if ($state.CleanupAttempted -eq $cacheHit) { throw 'Only actual builds should create and clean up a build context.' }
                if ($state.BuildCalls -ne [int](-not $cacheHit)) { throw 'Only missing or changed commits should rebuild the bootstrap image.' }
                if ($state.CommitWrites -ne [int](-not $cacheHit -and -not $buildFails)) { throw 'Only successful new builds may update the cached commit.' }
                if (-not $buildFails -and $state.StoredCommit -ne $state.Head) { throw 'Successful builds must record HEAD, even when later initialization fails.' }
                if ($state.ContainerCreated -eq $buildFails) { throw 'A failed build must stop before container creation.' }
                if ($state.ContainerDeleted -ne $state.ContainerCreated) { throw 'Created containers must be cleaned up on both success and failure.' }
                if (-not $buildFails -and ($state.LogOutput -join '') -cne $state.Snapshots[-1]) {
                    throw 'Cumulative log snapshots must be printed incrementally, including partial lines and final output, without replay.'
                }
                if ($case.Live) {
                    if ($state.LogReads -ne 3) { throw 'Running containers must be monitored through the final terminated log snapshot.' }
                    $expected = 'sql-offline-a:mock-POSTPROVISION_IDENTITY_PRINCIPAL_ID,sql-offline-b:mock-POSTPROVISION_IDENTITY_PRINCIPAL_ID,sql-offline-a:original-admin,sql-offline-b:original-admin'
                    if (($state.AdminUpdates -join ',') -ne $expected) {
                        throw 'Both captured SQL administrators must be restored, even after a nonzero container exit.'
                    }
                }
                if ($buildFails) {
                    if ($null -eq $failure -or
                        $failure.Exception.Message -ne 'The ACR build for the private post-provision image failed.') {
                        throw "The original build failure must be preserved; received '$failure'."
                    }
                    if ($cleanupFails -and "$warnings" -notmatch 'Simulated build context lock') {
                        throw 'Secondary cleanup failures must be reported as warnings.'
                    }
                }
                elseif ($case.ExitCode -ne 0) {
                    if ($null -eq $failure -or $failure.Exception.Message -ne "Private post-provision container failed with exit code '$($case.ExitCode)'.") {
                        throw 'Nonzero container exit codes must fail the launcher.'
                    }
                }
                elseif ($cleanupFails) {
                    if ($null -eq $failure -or $failure.Exception.Message -notmatch 'Bootstrap cleanup failed:.*Simulated build context lock') {
                        throw 'Cleanup failures must fail an otherwise successful operation.'
                    }
                }
                elseif ($null -ne $failure -or ($null -ne $state.Context -and (Test-Path -LiteralPath $state.Context))) {
                    throw "Successful bootstrap must remove its build context; received '$failure'."
                }
            }
            finally {
                if ($null -ne $state.Context -and (Test-Path -LiteralPath $state.Context)) {
                    Microsoft.PowerShell.Management\Remove-Item -LiteralPath $state.Context -Recurse -Force
                }
            }
    }
    Write-Output 'PASS: Private bootstrap build paths, incremental logs, exit codes, administrator restoration and cleanup.'
}
finally {
    [Environment]::CurrentDirectory = $originalDirectory
}
