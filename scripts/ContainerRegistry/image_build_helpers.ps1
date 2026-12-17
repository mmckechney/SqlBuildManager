function Invoke-AzdCachedImageBuild {
    param(
        [Parameter(Mandatory=$true)][string] $envName,
        [Parameter(Mandatory=$true)][string] $repoRoot,
        [Parameter(Mandatory=$true)][string] $image,
        [Parameter(Mandatory=$true)][string] $commitVariable,
        [Parameter(Mandatory=$true)][scriptblock] $build
    )

    $commit = git -C $repoRoot rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($commit)) {
        throw "Unable to determine the Git commit for '$image'."
    }
    $commit = $commit.Trim()

    $values = @(azd env get-values --environment $envName 2>$null)
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to read image build state from azd environment '$envName'."
    }
    $prefix = "$commitVariable="
    $entry = $values | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) } | Select-Object -First 1
    $previousCommit = if ($null -ne $entry) { $entry.Substring($prefix.Length).Trim('"') } else { '' }
    if ($previousCommit -eq $commit) {
        Write-Host "Skipping image build for '$image'; commit '$commit' is already recorded in $commitVariable." -ForegroundColor DarkGreen
        return
    }

    Write-Host "Building '$image' from Git commit '$commit'..." -ForegroundColor Cyan
    & $build
    if ($LASTEXITCODE -ne 0) {
        throw "Image build for '$image' failed with exit code '$LASTEXITCODE'; no commit was recorded."
    }

    azd env set $commitVariable $commit --environment $envName
    if ($LASTEXITCODE -ne 0) {
        throw "Image '$image' was built, but its commit could not be saved to '$commitVariable' in azd environment '$envName'."
    }
}
