<#
.SYNOPSIS
    Verifies build-owned resource accessors without an IDE, databases, or Azure.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ("sbm-resource-test-" + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
Write-Host "Resource generation fixtures: $root"
$targets = Join-Path $PSScriptRoot '..\..\src\Directory.Build.targets'
$originalHash = (Get-FileHash -LiteralPath $targets).Hash
$commandNumber = 0

function Assert-True([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
}

function Invoke-DotNet([string[]] $CliArgs, [bool] $Success = $true) {
    $script:commandNumber++
    $log = Join-Path $root "dotnet-$script:commandNumber.log"
    & dotnet @CliArgs *> $log
    $code = $LASTEXITCODE
    if (($code -eq 0) -ne $Success) {
        throw "Unexpected exit ${code}: dotnet $($CliArgs -join ' ')`n$(Get-Content $log -Raw)"
    }
}

try {
    $src = Join-Path $PSScriptRoot '..\..\src'
    foreach ($directory in (Get-ChildItem -LiteralPath $src -Directory)) {
        $resx = Join-Path $directory.FullName 'Properties\Resources.resx'
        if (-not (Test-Path -LiteralPath $resx)) { continue }
        $projects = @(Get-ChildItem -LiteralPath $directory.FullName -Filter '*.csproj')
        Assert-True ($projects.Count -eq 1) "Expected one project for $resx."
        [xml]$projectXml = Get-Content -LiteralPath $projects[0].FullName -Raw
        $resource = $projectXml.SelectSingleNode("//EmbeddedResource[@Update='Properties\Resources.resx']")
        Assert-True ($null -ne $resource) "Missing resource generation metadata in $($projects[0].FullName)."
        Assert-True ($resource.Generator -eq 'MSBuild:Compile') "Resource accessors must use MSBuild: $resx."
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $directory.FullName 'Properties\Resources.Designer.cs'))) `
            "Source-tree resource designer remains in $($directory.FullName)."
    }
    Write-Host 'PASS: all repository resource projects use build-owned accessors'

    Copy-Item -LiteralPath $targets -Destination (Join-Path $root 'Directory.Build.targets')
    foreach ($public in @($true, $false)) {
        $fixture = Join-Path $root $(if ($public) { 'Public' } else { 'Internal' })
        $properties = Join-Path $fixture 'Properties'
        [void][IO.Directory]::CreateDirectory($properties)
        $project = Join-Path $fixture 'Fixture.csproj'
        [IO.File]::WriteAllText($project, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>net10.0</TargetFrameworks>
    <RootNamespace>Fixture</RootNamespace>
  </PropertyGroup>
  <ItemGroup>
    <EmbeddedResource Update="Properties\Resources.resx">
      <Generator>MSBuild:Compile</Generator>
      <PublicClass>$($public.ToString().ToLowerInvariant())</PublicClass>
    </EmbeddedResource>
  </ItemGroup>
</Project>
"@)
        [IO.File]::WriteAllText((Join-Path $fixture 'Program.cs'), @'
using System;
using System.Linq;
using Fixture.Properties;

if (Resources.Text != args[0]
    || !Resources.Bytes.SequenceEqual(new byte[] { 0, 127, 255 })
    || typeof(Resources).IsPublic != bool.Parse(args[1]))
    throw new Exception("Resource values, types, namespace, or accessibility changed.");
'@)
        $resx = Join-Path $properties 'Resources.resx'
        [IO.File]::WriteAllText($resx, @'
<root>
  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
  <resheader name="version"><value>2.0</value></resheader>
  <data name="Text" type="System.Resources.ResXFileRef, System.Windows.Forms">
    <value>text.sql;System.String, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089;utf-8</value>
  </data>
  <data name="Bytes" type="System.Resources.ResXFileRef, System.Windows.Forms">
    <value>bytes.bin;System.Byte[], mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value>
  </data>
</root>
'@)
        $text = Join-Path $properties 'text.sql'
        [IO.File]::WriteAllText($text, 'SELECT 1;')
        [IO.File]::WriteAllBytes((Join-Path $properties 'bytes.bin'), [byte[]]@(0, 127, 255))
        $buildArgs = @('build', $project, '--configuration', 'Release', '--nologo', '-v', 'quiet')
        $dll = Join-Path $fixture 'bin\Release\net10.0\Fixture.dll'
        $designer = Join-Path $fixture 'obj\Release\net10.0\Resources.Designer.cs'
        $sourceDesigner = Join-Path $properties 'Resources.Designer.cs'
        $resxHash = (Get-FileHash -LiteralPath $resx).Hash

        Push-Location $fixture
        try {
            Invoke-DotNet $buildArgs
            Invoke-DotNet @($dll, 'SELECT 1;', $public.ToString())
            Assert-True (Test-Path -LiteralPath $designer) 'Build did not generate accessors under obj.'
            Assert-True (-not (Test-Path -LiteralPath $sourceDesigner)) 'Build generated a source-tree designer.'
            $timestamp = [IO.File]::GetLastWriteTimeUtc($designer)
            Invoke-DotNet $buildArgs
            Assert-True ([IO.File]::GetLastWriteTimeUtc($designer) -eq $timestamp) 'Unchanged build rewrote accessors.'
            Write-Host "PASS: public=$public linked text/bytes, visibility, and unchanged build"

            if ($public) {
                Remove-Item -LiteralPath $designer
                Invoke-DotNet @('msbuild', $project, '-t:Compile', '-p:Configuration=Release',
                    '-p:TargetFramework=net10.0', '-p:DesignTimeBuild=true', '-p:SkipCompilerExecution=true', '-v:quiet')
                Assert-True (Test-Path -LiteralPath $designer) 'Design-time build did not recover missing accessors.'
                Assert-True ([IO.File]::ReadAllText($designer).Contains('static byte[] Bytes')) 'Design-time build lost byte accessors.'
                Write-Host 'PASS: design-time build recovers deleted generated output'

                [IO.File]::WriteAllText($text, 'SELECT 2;')
                Invoke-DotNet $buildArgs
                Invoke-DotNet @($dll, 'SELECT 2;', $public.ToString())
                Assert-True ((Get-FileHash -LiteralPath $resx).Hash -eq $resxHash) 'Linked-file test changed the resx.'
                Write-Host 'PASS: linked-file edit updates resources without changing resx'

                $xml = [IO.File]::ReadAllText($resx)
                $entry = '<data name="Added" xml:space="preserve"><value>new value</value></data>'
                [IO.File]::WriteAllText($resx, $xml.Replace('</root>', "$entry</root>"))
                Invoke-DotNet $buildArgs
                Assert-True ([IO.File]::ReadAllText($designer).Contains('static string Added')) 'New resource has no accessor.'
                [IO.File]::WriteAllText($resx, $xml)
                Invoke-DotNet $buildArgs
                Assert-True (-not [IO.File]::ReadAllText($designer).Contains('static string Added')) 'Removed resource retained an accessor.'
                Write-Host 'PASS: resx additions and removals update accessors'

                Remove-Item -LiteralPath (Join-Path $fixture 'obj') -Recurse -Force
                Invoke-DotNet $buildArgs
                Invoke-DotNet @($dll, 'SELECT 2;', $public.ToString())
                Assert-True (Test-Path -LiteralPath $designer) 'Build did not recover after obj deletion.'
                Remove-Item -LiteralPath $text
                Invoke-DotNet $buildArgs $false
                Write-Host 'PASS: clean-output recovery and explicit failure for a missing linked file'
            }
            else {
                [xml]$empty = Get-Content -LiteralPath $resx -Raw
                foreach ($entry in @($empty.SelectNodes('/root/data'))) {
                    [void]$entry.ParentNode.RemoveChild($entry)
                }
                $empty.Save($resx)
                [IO.File]::WriteAllText((Join-Path $fixture 'Program.cs'), @'
using System;
using System.Globalization;
using System.Reflection;
using Fixture.Properties;

Resources.Culture = CultureInfo.InvariantCulture;
if (typeof(Resources).IsPublic
    || Resources.ResourceManager.BaseName != "Fixture.Properties.Resources"
    || Resources.Culture != CultureInfo.InvariantCulture
    || typeof(Resources).GetProperties(BindingFlags.Static | BindingFlags.NonPublic).Length != 2)
    throw new Exception("Empty resource class contract changed.");
'@)
                Invoke-DotNet $buildArgs
                Invoke-DotNet @($dll)
                Write-Host 'PASS: empty resx retains namespace, internal class, ResourceManager, and Culture'
            }
            Assert-True (-not (Test-Path -LiteralPath $sourceDesigner)) 'Generation wrote to the source directory.'
        }
        finally { Pop-Location }
    }
    Write-Host 'All resource generation checks passed.'
}
finally {
    $unchanged = (Get-FileHash -LiteralPath $targets).Hash -eq $originalHash
    Remove-Item -LiteralPath $root -Recurse -Force
    Assert-True $unchanged 'Regression checks changed the original build targets.'
}
