<#
.SYNOPSIS
    Checks per-image Git commit caching and optional post-provision builds offline.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path $repoRoot 'scripts\ContainerRegistry\image_build_helpers.ps1')
$state = @{
    Root = $repoRoot
    Head = ('a' * 40)
    Values = @{}
    Builds = 0
    Saves = 0
    GitFails = $false
    ReadFails = $false
    SaveFails = $false
    RelayMode = $false
    RelayBuildFails = $false
    RelayStarts = 0
    Scripts = [Collections.Generic.List[string]]::new()
}

function Assert-Cache([bool] $condition, [string] $message) {
    if (-not $condition) { throw $message }
}

function Assert-CacheThrows([scriptblock] $action, [string] $pattern) {
    $failure = $null
    try { & $action } catch { $failure = $_.Exception.Message }
    Assert-Cache ($null -ne $failure -and $failure -match $pattern) "Expected '$pattern', received '$failure'."
}

function git {
    Assert-Cache (($args -join ' ') -eq "-C $($state.Root) rev-parse --verify HEAD") 'Only HEAD may be inspected; worktree cleanliness must not affect caching.'
    $global:LASTEXITCODE = [int]$state.GitFails
    if (-not $state.GitFails) { return $state.Head }
}

function azd {
    $global:LASTEXITCODE = 0
    switch ($args[1]) {
        'get-values' {
            Assert-Cache ($args[-1] -eq 'offline') 'Read cache from the requested environment.'
            $global:LASTEXITCODE = [int]$state.ReadFails
            foreach ($entry in $state.Values.GetEnumerator()) { "$($entry.Key)=`"$($entry.Value)`"" }
            Write-Error 'Update available: synthetic azd notice' -ErrorAction Continue
        }
        'set' {
            Assert-Cache ($args[-1] -eq 'offline') 'Save cache to the requested environment.'
            $global:LASTEXITCODE = [int]$state.SaveFails
            if (-not $state.SaveFails) {
                $state.Values[$args[2]] = $args[3]
                $state.Saves++
            }
        }
        'get-value' {
            if ($state.RelayMode) { return "mock-$($args[2])" }
            $global:LASTEXITCODE = 1
        }
        default { throw "Unexpected azd command: $args" }
    }
}

function az {
    Assert-Cache $state.RelayMode 'Image cache checks must not contact Azure.'
    $global:LASTEXITCODE = 0
    switch -Regex ($args -join ' ') {
        '^relay namespace show ' { return 'mock-relay-namespace' }
        '^role assignment list ' { return 'existing-sender-assignment' }
        '^identity show ' { return '{"id":"mock-relay-identity","clientId":"mock-relay-client"}' }
        '^sql server list ' { return 'sql-offline-a.database.windows.net' }
        '^acr build ' { $state.Builds++; $global:LASTEXITCODE = [int]$state.RelayBuildFails; return }
        '^container create ' { $state.RelayStarts++; return }
        '^container show ' {
            if ($args -notcontains '--query') { $global:LASTEXITCODE = 1; return }
            if ($args -contains 'provisioningState') { return 'Succeeded' }
            return 'Running'
        }
        default { throw "Unexpected Azure command in offline Relay check: $args" }
    }
}
function Write-Host { param($Object, $ForegroundColor) }
function Start-Sleep { param([int] $Seconds) }

$build = { $state.Builds++; $global:LASTEXITCODE = 0 }
$variables = @(
    'POSTPROVISION_IMAGE_BUILD_COMMIT', 'RELAY_PROXY_IMAGE_BUILD_COMMIT',
    'RUNTIME_IMAGE_BUILD_COMMIT', 'EXTERNAL_TEST_IMAGE_BUILD_COMMIT', 'DEPENDENT_TEST_IMAGE_BUILD_COMMIT'
)
foreach ($variable in $variables) {
    $before = $state.Builds
    Invoke-AzdCachedImageBuild -envName offline -repoRoot $repoRoot -image test-image -commitVariable $variable -build $build
    Assert-Cache ($state.Builds -eq $before + 1 -and $state.Values[$variable] -eq $state.Head) 'Missing image commits must build and save HEAD independently.'
    Invoke-AzdCachedImageBuild -envName offline -repoRoot $repoRoot -image test-image -commitVariable $variable -build $build
    Assert-Cache ($state.Builds -eq $before + 1) 'A matching commit must skip the build.'
}
Assert-Cache ($state.Saves -eq 5) 'Cache hits must not rewrite commit state.'
$variable = $variables[0]
$state.Head = 'b' * 40
Invoke-AzdCachedImageBuild -envName offline -repoRoot $repoRoot -image test-image -commitVariable $variable -build $build
Assert-Cache ($state.Builds -eq 6 -and $state.Values[$variable] -eq $state.Head) 'Changed commits must rebuild and update only that image.'
Assert-Cache ($state.Values[$variables[1]] -eq ('a' * 40)) 'One image must not update another image cache.'

$state.Head = 'c' * 40
$before = $state.Saves
Assert-CacheThrows {
    Invoke-AzdCachedImageBuild -envName offline -repoRoot $repoRoot -image test-image -commitVariable $variable -build { throw 'Synthetic build failure' }
} 'Synthetic build failure'
Assert-CacheThrows {
    Invoke-AzdCachedImageBuild -envName offline -repoRoot $repoRoot -image test-image -commitVariable $variable -build { $global:LASTEXITCODE = 9 }
} "failed with exit code '9'"
Assert-Cache ($state.Saves -eq $before -and $state.Values[$variable] -eq ('b' * 40)) 'Failed builds must preserve the previous successful commit.'

$state.SaveFails = $true
Assert-CacheThrows {
    Invoke-AzdCachedImageBuild -envName offline -repoRoot $repoRoot -image test-image -commitVariable $variable -build $build
} 'was built, but its commit could not be saved'
Assert-Cache ($state.Values[$variable] -eq ('b' * 40)) 'Failed persistence must not report a cache hit on retry.'
$state.SaveFails = $false
$before = $state.Builds
$state.ReadFails = $true
Assert-CacheThrows {
    Invoke-AzdCachedImageBuild -envName offline -repoRoot $repoRoot -image test-image -commitVariable $variable -build $build
} 'Unable to read image build state'
$state.ReadFails = $false
$state.GitFails = $true
Assert-CacheThrows {
    Invoke-AzdCachedImageBuild -envName offline -repoRoot $repoRoot -image test-image -commitVariable $variable -build $build
} 'Unable to determine the Git commit'
$state.GitFails = $false
Assert-Cache ($state.Builds -eq $before) 'Git and environment lookup failures must stop before building.'

$state.RelayMode = $true
$state.Values.Clear()
$state.Builds = 0
$state.Saves = 0
$relay = Join-Path $repoRoot 'scripts\ContainerRegistry\build_and_deploy_relay_proxy.ps1'
& $relay -envName offline -resourceGroupName rg-offline -repoRoot $repoRoot
& $relay -envName offline -resourceGroupName rg-offline -repoRoot $repoRoot
Assert-Cache ($state.Builds -eq 1 -and $state.Saves -eq 1 -and $state.RelayStarts -eq 2) 'Relay cache hits must skip only the build, not container deployment.'
Assert-Cache ($state.Values['RELAY_PROXY_IMAGE_BUILD_COMMIT'] -eq $state.Head) 'Relay builds must use their own commit variable.'
$state.Head = 'd' * 40
$state.RelayBuildFails = $true
Assert-CacheThrows { & $relay -envName offline -resourceGroupName rg-offline -repoRoot $repoRoot } 'The ACR build for the Relay proxy failed'
Assert-Cache ($state.Saves -eq 1 -and $state.RelayStarts -eq 2 -and $state.Values['RELAY_PROXY_IMAGE_BUILD_COMMIT'] -eq ('c' * 40)) 'Failed Relay builds must neither update the commit nor replace the container.'
$state.RelayMode = $false

$fixture = [IO.Directory]::CreateTempSubdirectory('SbmPostProvisionCache-').FullName
$originalEnvironment = @{}
$hookEnvironment = @{
    AZURE_ENV_NAME = 'offline'
    RESOURCE_GROUP_NAME = 'rg-offline'
    AZD_PROJECT_PATH = $fixture
    DEPLOY_SQLSERVER = 'false'
    DEPLOY_POSTGRESQL = 'false'
    DEPLOY_MYSQL = 'false'
    DEPLOY_RELAY_PROXY = 'false'
    DEPLOY_AKS = 'false'
    DEPLOY_BATCH_ACCOUNT = 'false'
    BUILD_BATCH_PACKAGES = 'false'
    BUILD_CONTAINER_IMAGES = 'true'
}
try {
    foreach ($entry in $hookEnvironment.GetEnumerator()) {
        $originalEnvironment[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
    $containerScripts = Join-Path $fixture 'scripts\ContainerRegistry'
    $infraScripts = Join-Path $fixture 'infra\scripts'
    New-Item -ItemType Directory -Path $containerScripts, $infraScripts | Out-Null
    Copy-Item (Join-Path $repoRoot 'scripts\test_config_paths.ps1') (Join-Path $fixture 'scripts')
    Copy-Item (Join-Path $repoRoot 'scripts\ContainerRegistry\image_build_helpers.ps1') $containerScripts
    Copy-Item (Join-Path $repoRoot 'infra\scripts\postprovision.ps1') $infraScripts
    Set-Content (Join-Path $containerScripts 'run_private_postprovision_container.ps1') '$global:LASTEXITCODE = 0'
    foreach ($name in @('build_runtime_image_fromenv.ps1', 'build_external_test_image.ps1', 'build_dependent_test_image.ps1')) {
        @'
param($envName, $resourceGroupName, $path, [bool] $wait = $true)
if ($envName -ne 'offline' -or $resourceGroupName -ne 'rg-offline' -or -not $wait) {
    throw 'Image build arguments changed.'
}
$state.Builds++
$state.Scripts.Add((Split-Path $PSCommandPath -Leaf))
$global:LASTEXITCODE = 0
'@ | Set-Content (Join-Path $containerScripts $name)
    }
    $state.Root = $fixture
    $state.Head = 'c' * 40
    $state.Values.Clear()
    $state.Builds = 0
    $state.Saves = 0
    $hook = Join-Path $infraScripts 'postprovision.ps1'
    & $hook
    Assert-Cache ($state.Builds -eq 3 -and $state.Saves -eq 3) 'All enabled optional images must build and cache independently.'
    & $hook
    Assert-Cache ($state.Builds -eq 3 -and $state.Saves -eq 3) 'Repeated post-provision must skip all unchanged optional image builds.'
    $state.Head = 'd' * 40
    & $hook
    Assert-Cache ($state.Builds -eq 6 -and $state.Saves -eq 6) 'A new commit must rebuild all enabled optional images.'
    Assert-Cache (($state.Scripts | Select-Object -Unique).Count -eq 3) 'The hook must invoke each optional image builder.'
    $env:BUILD_CONTAINER_IMAGES = 'false'
    $state.Head = 'e' * 40
    & $hook
    Assert-Cache ($state.Builds -eq 6) 'Existing optional-build opt-outs must remain effective.'
}
finally {
    foreach ($entry in $originalEnvironment.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}

Write-Output 'PASS: Per-image commit cache, build failures, azd persistence, and repeated optional post-provision builds.'
