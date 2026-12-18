# Post-provision hook for Azure Developer CLI (azd)
# Grants managed identity SQL permissions and optionally generates settings files
$ErrorActionPreference = 'Stop'

# Helper function to get azd environment value (checks $env first, then azd env get-value)
function Get-AzdEnvValue {
    param([string]$Name)
    $value = [System.Environment]::GetEnvironmentVariable($Name)
    if ([string]::IsNullOrWhiteSpace($value)) {
        $value = azd env get-value $Name 2>$null
        if ($LASTEXITCODE -ne 0 -or $value -like "ERROR:*") {
            $value = $null
        }
    }
    return $value
}

function Initialize-AzureKubelogin {
    $fileName = if ($IsWindows) { 'kubelogin.exe' } else { 'kubelogin' }
    $candidates = @(
        (Join-Path (Join-Path $HOME '.azure-kubelogin') $fileName)
        Get-Command kubelogin -CommandType Application -All -ErrorAction SilentlyContinue |
            Select-Object -ExpandProperty Source
    )
    $kubeloginPath = $null
    foreach ($candidate in ($candidates | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
        $helpOutput = @(& $candidate convert-kubeconfig --help 2>$null)
        if ($LASTEXITCODE -eq 0 -and ($helpOutput -match '--login') -and ($helpOutput -match 'azurecli')) {
            $kubeloginPath = $candidate
            break
        }
    }
    if (-not $kubeloginPath) {
        throw "Azure kubelogin was not found. Install it with 'az aks install-cli' and put the Azure kubelogin directory ahead of int128/kubelogin on PATH."
    }
    # Azure CLI and kubectl also resolve the bare kubelogin command in child processes.
    $env:PATH = "$(Split-Path -Parent $kubeloginPath)$([IO.Path]::PathSeparator)$env:PATH"
    return $kubeloginPath
}

Write-Host ""
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "Post-Provision: Private Initialization" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan

# Get the environment and deployed resource names from azd outputs.
$envName = Get-AzdEnvValue "AZURE_ENV_NAME"
$resourceGroupName = Get-AzdEnvValue "RESOURCE_GROUP_NAME"

Write-Host "Environment: $envName" -ForegroundColor DarkGreen
Write-Host "Resource Group: $resourceGroupName" -ForegroundColor DarkGreen

# Get the repo root (where azure.yaml is located)
# First try AZD_PROJECT_PATH, then derive from script location, then fall back to current directory
$repoRoot = Get-AzdEnvValue "AZD_PROJECT_PATH"
if ([string]::IsNullOrWhiteSpace($repoRoot)) {
    # Derive from script location - this script is in /infra/scripts, so grandparent is repo root
    # Try $PSScriptRoot first (works when script is invoked directly)
    if (-not [string]::IsNullOrWhiteSpace($PSScriptRoot)) {
        $repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
    }
    # Then try $MyInvocation.MyCommand.Path (works for dot-sourced or invoked scripts)
    elseif ($MyInvocation.MyCommand.Path) {
        $repoRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path))
    }
}
if ([string]::IsNullOrWhiteSpace($repoRoot)) {
    $repoRoot = Get-Location
}
Write-Host "Repo Root: $repoRoot" -ForegroundColor DarkGreen
. (Join-Path $repoRoot 'scripts\ContainerRegistry\image_build_helpers.ps1')
. (Join-Path $repoRoot 'scripts\test_config_paths.ps1')
$outputPath = Get-TestConfigPath -envName $envName -repoRoot $repoRoot -Create

$sbmExe = Join-Path $repoRoot "src\SqlBuildManager.Console\bin\Debug\net11.0\sbm.exe"
write-Host "SBM Executable: $sbmExe" -ForegroundColor DarkGreen

$sqlServerDeployed = Get-AzdEnvValue "DEPLOY_SQLSERVER"
$pgDeployed = Get-AzdEnvValue "DEPLOY_POSTGRESQL"
$mySqlDeployed = Get-AzdEnvValue "DEPLOY_MYSQL"
$aksDeployed = Get-AzdEnvValue "DEPLOY_AKS"
if ($aksDeployed -eq "true") {
    $kubeloginPath = Initialize-AzureKubelogin
}
$mySqlAuthMode = Get-AzdEnvValue "MYSQL_AUTH_MODE"
if ([string]::IsNullOrWhiteSpace($mySqlAuthMode)) {
    $mySqlAuthMode = "ManagedIdentity"
}
if ($mySqlDeployed -eq "true" -and $mySqlAuthMode -notin @("ManagedIdentity", "Password")) {
    throw "Invalid MYSQL_AUTH_MODE='$mySqlAuthMode'."
}
$useMySqlManagedIdentityAuth = ($mySqlDeployed -eq "true" -and $mySqlAuthMode -eq "ManagedIdentity")
$privateInitializationScript = Join-Path $repoRoot "scripts\ContainerRegistry\run_private_postprovision_container.ps1"
if (-not (Test-Path $privateInitializationScript)) {
    throw "Private initialization script not found at '$privateInitializationScript'."
}

if ($useMySqlManagedIdentityAuth) {
    Write-Host ""
    Write-Host "========================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: MySQL Graph Permissions" -ForegroundColor Cyan
    Write-Host "========================================" -ForegroundColor Cyan

    $mySqlGraphPermissionScript = Join-Path $repoRoot "scripts\Database\grant_mysql_graph_permissions.ps1"
    if (-not (Test-Path $mySqlGraphPermissionScript)) {
        throw "MySQL Graph permission script not found at '$mySqlGraphPermissionScript'."
    }

    & $mySqlGraphPermissionScript `
        -envName $envName `
        -resourceGroupName $resourceGroupName

    & (Join-Path $repoRoot "scripts\Database\set_mysql_entra_admin.ps1") `
        -envName $envName -resourceGroupName $resourceGroupName `
        -userObjectId (Get-AzdEnvValue "AZURE_PRINCIPAL_ID") `
        -userLogin (Get-AzdEnvValue "AZURE_PRINCIPAL_NAME")
}
elseif ($mySqlDeployed -eq "true") {
    Write-Host "MySQL auth mode is '$mySqlAuthMode' - skipping MySQL Graph permission assignment." -ForegroundColor DarkGray
}

& $privateInitializationScript `
    -envName $envName `
    -resourceGroupName $resourceGroupName `
    -repoRoot $repoRoot `
    -deploySqlServer ($sqlServerDeployed -ne "false") `
    -deployPostgreSQL ($pgDeployed -eq "true") `
    -deployMySQL ($mySqlDeployed -eq "true") `
    -deployRelayProxy ((Get-AzdEnvValue "DEPLOY_RELAY_PROXY") -eq "true") `
    -mySqlUseManagedIdentityAuth $useMySqlManagedIdentityAuth

$relayProxyDeployed = Get-AzdEnvValue "DEPLOY_RELAY_PROXY"
if ($relayProxyDeployed -eq "true") {
    Write-Host ""
    Write-Host "========================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Relay Proxy" -ForegroundColor Cyan
    Write-Host "========================================" -ForegroundColor Cyan

    $relayProxyScript = Join-Path $repoRoot "scripts\ContainerRegistry\build_and_deploy_relay_proxy.ps1"
    if (-not (Test-Path $relayProxyScript)) {
        throw "Relay proxy deployment script not found at '$relayProxyScript'."
    }

    & $relayProxyScript `
        -envName $envName `
        -resourceGroupName $resourceGroupName `
        -repoRoot $repoRoot
}

if ($aksDeployed -eq "true") {

    $aksClusterName = Get-AzdEnvValue "AKS_CLUSTER_NAME"
    $userAssignedIdentity = Get-AzdEnvValue "MANAGED_IDENTITY_NAME"
    $userAssignedClientId = Get-AzdEnvValue "MANAGED_IDENTITY_CLIENT_ID"
    $serviceAccountName = Get-AzdEnvValue "AKS_SERVICE_ACCOUNT_NAME"

    Write-Host "Retrieving credentials for: $aksClusterName to be able to run kubectl commands" -ForegroundColor DarkGreen
    az aks get-credentials --name $aksClusterName --resource-group $resourceGroupName --overwrite-existing -o table
    if ($LASTEXITCODE -ne 0) { throw "Unable to retrieve deployer credentials for '$aksClusterName'." }
    & $kubeloginPath convert-kubeconfig -l azurecli
    if ($LASTEXITCODE -ne 0) { throw "Unable to configure deployer Azure CLI authentication for AKS." }

    Write-Host "Create 'sqlbuildmanager' Kubernetes namespace" -ForegroundColor DarkGreen
    $namespaceYaml = @"
apiVersion: v1
kind: Namespace
metadata:
  name: sqlbuildmanager
"@
    $namespaceCreated = $false
    for ($attempt = 1; $attempt -le 20 -and -not $namespaceCreated; $attempt++) {
        $namespaceYaml | kubectl apply -f -
        if ($LASTEXITCODE -eq 0) { $namespaceCreated = $true }
        elseif ($attempt -lt 20) {
            Write-Host 'Waiting for the deploying operator AKS RBAC assignment to propagate...' -ForegroundColor Yellow
            Start-Sleep -Seconds 15
        }
    }
    if (-not $namespaceCreated) { throw "Unable to provision the sqlbuildmanager namespace as the deployer." }


    #create Kubernetes service principal
    Write-Host "Creating Kubernetes Service Principal $serviceAccountName associated with $userAssignedIdentity having Client ID $userAssignedClientId" -ForegroundColor DarkGreen
    $svcAcctYml = @"
apiVersion: v1
kind: ServiceAccount
metadata:
  annotations:
    azure.workload.identity/client-id: $userAssignedClientId 
  labels:
    azure.workload.identity/use: 'true'
  name: $serviceAccountName
  namespace: sqlbuildmanager
"@

    $svcAcctYml | kubectl apply -f -
    if ($LASTEXITCODE -ne 0) { throw "Unable to provision the worker service account." }

}


# Generate MI-only settings files if GENERATE_MI_SETTINGS is set
# $generateSettings = Get-AzdEnvValue "GENERATE_MI_SETTINGS"
# if ($generateSettings -eq "true") {
    Write-Host ""
    Write-Host "=================================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Generating MI-Only Settings Files" -ForegroundColor Cyan
    Write-Host "=================================================" -ForegroundColor Cyan
    
    $settingsScriptPath = Join-Path $repoRoot "scripts\create_all_settingsfiles_mi_only.ps1"
    
    # Ensure output directory exists
    if (-not (Test-Path $outputPath)) {
        New-Item -ItemType Directory -Path $outputPath -Force | Out-Null
    }
    
    if (Test-Path $settingsScriptPath) {
        & $settingsScriptPath -envName $envName -resourceGroupName $resourceGroupName -path $outputPath -sbmExe $sbmExe `
            -batch:((Get-AzdEnvValue "DEPLOY_BATCH") -eq "true") `
            -aks:((Get-AzdEnvValue "DEPLOY_AKS") -eq "true") `
            -aci:((Get-AzdEnvValue "DEPLOY_ACI") -eq "true") `
            -containerApp:((Get-AzdEnvValue "DEPLOY_CONTAINERAPP") -eq "true")
    } else {
        Write-Host "Settings script not found at: $settingsScriptPath" -ForegroundColor Yellow
        Write-Host "Run manually: .\scripts\create_all_settingsfiles_mi_only.ps1 -envName $envName" -ForegroundColor Yellow
    }

    if ($useMySqlManagedIdentityAuth) {
        & $settingsScriptPath -envName $envName -resourceGroupName $resourceGroupName -path $outputPath -sbmExe $sbmExe `
            -databasePlatform MySQL -settingsFileSuffix "mysql-mi-only" `
            -batch:((Get-AzdEnvValue "DEPLOY_BATCH") -eq "true") `
            -aks:((Get-AzdEnvValue "DEPLOY_AKS") -eq "true") `
            -aci:((Get-AzdEnvValue "DEPLOY_ACI") -eq "true") `
            -containerApp:((Get-AzdEnvValue "DEPLOY_CONTAINERAPP") -eq "true")
    }
    elseif ($mySqlDeployed -eq "true") {
        $mySqlPasswordSettingsScriptPath = Join-Path $repoRoot "scripts\create_all_settingsfiles_mysql_password.ps1"
        if (Test-Path $mySqlPasswordSettingsScriptPath) {
            & $mySqlPasswordSettingsScriptPath -envName $envName -resourceGroupName $resourceGroupName -path $outputPath -sbmExe $sbmExe
        } else {
            Write-Host "MySQL password settings script not found at: $mySqlPasswordSettingsScriptPath" -ForegroundColor Yellow
        }
    }
# } else {
#     Write-Host ""
#     Write-Host "Tip: Set GENERATE_MI_SETTINGS=true to auto-generate MI-only settings files" -ForegroundColor DarkGray
#     Write-Host "  azd env set GENERATE_MI_SETTINGS true" -ForegroundColor DarkGray
# }

# Generate SQL Server database override config files (only if SQL Server is deployed)
$sqlServerDeployedForConfig = Get-AzdEnvValue "DEPLOY_SQLSERVER"
if ($sqlServerDeployedForConfig -ne "false") {
    Write-Host ""
    Write-Host "===============================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Creating Database Config Files" -ForegroundColor Cyan
    Write-Host "===============================================" -ForegroundColor Cyan

    $dbConfigScriptPath = Join-Path $repoRoot "scripts\Database\create_database_override_files.ps1"

    # Ensure output directory exists
    if (-not (Test-Path $outputPath)) {
        New-Item -ItemType Directory -Path $outputPath -Force | Out-Null
    }

    if (Test-Path $dbConfigScriptPath) {
        & $dbConfigScriptPath -envName $envName -path $outputPath
    } else {
        Write-Host "Database config script not found at: $dbConfigScriptPath" -ForegroundColor Yellow
        Write-Host "Run manually: .\scripts\Database\create_database_override_files.ps1 -envName $envName -path $outputPath" -ForegroundColor Yellow
    }
} else {
    Write-Host "SQL Server not deployed — skipping database config generation" -ForegroundColor DarkGray
}

# Generate PostgreSQL database override config files
$pgDeployedForConfig = Get-AzdEnvValue "DEPLOY_POSTGRESQL"
if ($pgDeployedForConfig -eq "true") {
    Write-Host ""
    Write-Host "======================================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Creating PostgreSQL Database Config Files" -ForegroundColor Cyan
    Write-Host "======================================================" -ForegroundColor Cyan

    $pgDbConfigScriptPath = Join-Path $repoRoot "scripts\Database\create_pg_database_override_files.ps1"
    if (Test-Path $pgDbConfigScriptPath) {
        & $pgDbConfigScriptPath -envName $envName -path $outputPath
    } else {
        Write-Host "PostgreSQL config script not found at: $pgDbConfigScriptPath" -ForegroundColor Yellow
    }
}

# Generate MySQL database override config files
$mySqlDeployedForConfig = Get-AzdEnvValue "DEPLOY_MYSQL"
if ($mySqlDeployedForConfig -eq "true") {
    Write-Host ""
    Write-Host "==================================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Creating MySQL Database Config Files" -ForegroundColor Cyan
    Write-Host "==================================================" -ForegroundColor Cyan

    $mySqlDbConfigScriptPath = Join-Path $repoRoot "scripts\Database\create_mysql_database_override_files.ps1"
    if (Test-Path $mySqlDbConfigScriptPath) {
        & $mySqlDbConfigScriptPath -envName $envName -path $outputPath -resourceGroupName $resourceGroupName -authenticationMode $mySqlAuthMode
    } else {
        Write-Host "MySQL config script not found at: $mySqlDbConfigScriptPath" -ForegroundColor Yellow
    }
}

# Build and upload Batch application packages (only if Batch is deployed)
$buildBatch = Get-AzdEnvValue "BUILD_BATCH_PACKAGES"
$batchDeployed = Get-AzdEnvValue "DEPLOY_BATCH_ACCOUNT"
if ($buildBatch -eq "true" -and $batchDeployed -ne "false") {
    Write-Host ""
    Write-Host "====================================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Building Batch Application Packages" -ForegroundColor Cyan
    Write-Host "====================================================" -ForegroundColor Cyan

    $batchScriptPath = Join-Path $repoRoot "scripts\Batch\build_and_upload_batch_fromenv.ps1"

    if (Test-Path $batchScriptPath) {
        & $batchScriptPath -envName $envName -resourceGroupName $resourceGroupName -path $outputPath -action "BuildAndUpload"
    } else {
        Write-Host "Batch build script not found at: $batchScriptPath" -ForegroundColor Yellow
        Write-Host "Run manually: .\scripts\Batch\build_and_upload_batch_fromenv.ps1 -envName $envName" -ForegroundColor Yellow
    }
} else {
    Write-Host ""
    Write-Host "Tip: Set BUILD_BATCH_PACKAGES=true to build and upload Batch application packages" -ForegroundColor DarkGray
    Write-Host "  azd env set BUILD_BATCH_PACKAGES true" -ForegroundColor DarkGray
}
# Build and push Docker container images (only if Container Registry is deployed)
$buildContainers = Get-AzdEnvValue "BUILD_CONTAINER_IMAGES"
$crDeployed = "true"
if ($buildContainers -eq "true" -and $crDeployed -ne "false") {
    Write-Host ""
    Write-Host "=========================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Building Container Images" -ForegroundColor Cyan
    Write-Host "=========================================" -ForegroundColor Cyan
    
    $containerScriptPath = Join-Path $repoRoot "scripts\ContainerRegistry\build_runtime_image_fromenv.ps1"
    
    if (Test-Path $containerScriptPath) {
        Invoke-AzdCachedImageBuild -envName $envName -repoRoot $repoRoot -image 'sqlbuildmanager:latest-vNext' `
            -commitVariable 'RUNTIME_IMAGE_BUILD_COMMIT' -build {
            & $containerScriptPath -envName $envName -resourceGroupName $resourceGroupName -path $outputPath -wait $true
        }
    } else {
        Write-Host "Container build script not found at: $containerScriptPath" -ForegroundColor Yellow
        Write-Host "Run manually: .\scripts\ContainerRegistry\build_runtime_image_fromenv.ps1 -envName $envName" -ForegroundColor Yellow
    }
} else {
    Write-Host ""
    Write-Host "Tip: Set BUILD_CONTAINER_IMAGES=true to build and push Docker container images" -ForegroundColor DarkGray
    Write-Host "  azd env set BUILD_CONTAINER_IMAGES true" -ForegroundColor DarkGray
}


# Build and push Docker testing container image (only if Container Registry is deployed)
$buildContainers = Get-AzdEnvValue "BUILD_CONTAINER_IMAGES"
if ($buildContainers -eq "true" -and $crDeployed -ne "false") {
    Write-Host ""
    Write-Host "================================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Building Testing Container Image" -ForegroundColor Cyan
    Write-Host "================================================" -ForegroundColor Cyan
    
    $containerScriptPath = Join-Path $repoRoot "scripts\ContainerRegistry\build_external_test_image.ps1"
    
    if (Test-Path $containerScriptPath) {
        Invoke-AzdCachedImageBuild -envName $envName -repoRoot $repoRoot -image 'sqlbuildmanager-tests:test-runner' `
            -commitVariable 'EXTERNAL_TEST_IMAGE_BUILD_COMMIT' -build {
            & $containerScriptPath -envName $envName -resourceGroupName $resourceGroupName -wait $true
        }
    } else {
        Write-Host "Container build script not found at: $containerScriptPath" -ForegroundColor Yellow
        Write-Host "Run manually: .\scripts\ContainerRegistry\build_external_test_image.ps1 -envName $envName -resourceGroupName $resourceGroupName" -ForegroundColor Yellow
    }
} else {
    Write-Host ""
    Write-Host "Tip: Set BUILD_CONTAINER_IMAGES=true to build and push Docker container images" -ForegroundColor DarkGray
    Write-Host "  azd env set BUILD_CONTAINER_IMAGES true" -ForegroundColor DarkGray
}

# Build and push Docker dependent tests container image (only if Container Registry is deployed)
$buildContainers = Get-AzdEnvValue "BUILD_CONTAINER_IMAGES"
if ($buildContainers -eq "true" -and $crDeployed -ne "false") {
    Write-Host ""
    Write-Host "========================================================" -ForegroundColor Cyan
    Write-Host "Post-Provision: Building Dependent Tests Container Image" -ForegroundColor Cyan
    Write-Host "========================================================" -ForegroundColor Cyan
    
    $containerScriptPath = Join-Path $repoRoot "scripts\ContainerRegistry\build_dependent_test_image.ps1"
    
    if (Test-Path $containerScriptPath) {
        Invoke-AzdCachedImageBuild -envName $envName -repoRoot $repoRoot -image 'sqlbuildmanager-dependent-tests:dependent-test-runner' `
            -commitVariable 'DEPENDENT_TEST_IMAGE_BUILD_COMMIT' -build {
            & $containerScriptPath -envName $envName -resourceGroupName $resourceGroupName -wait $true
        }
    } else {
        Write-Host "Container build script not found at: $containerScriptPath" -ForegroundColor Yellow
        Write-Host "Run manually: .\scripts\ContainerRegistry\build_dependent_test_image.ps1 -envName $envName -resourceGroupName $resourceGroupName" -ForegroundColor Yellow
    }
} 

Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host "Deployment Complete!" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green
Write-Host ""
Write-Host "This deployment uses Managed Identity for all service-to-service authentication:" -ForegroundColor Cyan
Write-Host "  - Azure SQL: Entra ID (Azure AD) only authentication" -ForegroundColor Cyan
Write-Host "  - Event Hub: RBAC roles (EventHubsDataReceiver/EventHubsDataSender)" -ForegroundColor Cyan
Write-Host "  - Service Bus: RBAC role (ServiceBusDataOwner)" -ForegroundColor Cyan
Write-Host "  - Storage: RBAC role (StorageBlobDataContributor)" -ForegroundColor Cyan
Write-Host "  - Container Registry: RBAC role (AcrPull)" -ForegroundColor Cyan
Write-Host "  - MySQL database auth mode: $mySqlAuthMode" -ForegroundColor Cyan
Write-Host ""
Write-Host "Application code should use DefaultAzureCredential for authentication." -ForegroundColor Yellow
Write-Host ""
Write-Host "Environment variables to enable optional post-provision steps:" -ForegroundColor Cyan
Write-Host "  BUILD_CONTAINER_IMAGES=true - Build and push Docker container images to ACR" -ForegroundColor DarkGray
Write-Host "  GENERATE_MI_SETTINGS=true   - Generate MI-only settings files for testing" -ForegroundColor DarkGray
