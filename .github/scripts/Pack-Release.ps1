[CmdletBinding(DefaultParameterSetName = 'Manual')]
param(
    [Parameter(ParameterSetName = 'Manual', Mandatory)]
    [ValidateSet('engine', 'mcp', 'nuget', 'vsix', 'all')]
    [string] $Target,
    [Parameter(ParameterSetName = 'Manual')] [string] $EngineVersion,
    [Parameter(ParameterSetName = 'Manual')] [string] $McpVersion,
    [Parameter(ParameterSetName = 'Manual')] [string] $VsixVersion,
    [Parameter(ParameterSetName = 'Tag', Mandatory)] [string] $Tag
)

$ErrorActionPreference = 'Stop'
$engine = 'src/AuroraScript.csproj'
$mcp = 'language-tools/AuroraScript.Mcp/AuroraScript.Mcp.csproj'
$extension = 'language-tools/AuroraScript.VisualStudio'
$manifest = "$extension/source.extension.vsixmanifest"

if ($Tag) {
    if ($Tag -cnotmatch '\A(jit|mcp|nuget|vs)-v(.+)\z') { throw 'Invalid release tag.' }
    $version = $Matches[2]
    switch ($Matches[1]) {
        'jit'   { $Target = 'engine'; $EngineVersion = $version }
        'mcp'   { $Target = 'mcp'; $McpVersion = $version }
        'nuget' { $Target = 'nuget'; $EngineVersion = $McpVersion = $version }
        'vs'    { $Target = 'vsix'; $VsixVersion = $version }
    }
}

$buildEngine = $Target -in 'engine', 'nuget', 'all'
$buildMcp = $Target -in 'mcp', 'nuget', 'all'
$buildVsix = $Target -in 'vsix', 'all'

function Get-PackageVersion([string] $Project, [string] $Version) {
    if (!$Version) {
        $Version = ([xml](Get-Content $Project -Raw)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    }
    if ($Version -cnotmatch '\A(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z') {
        throw "Invalid NuGet version for $Project."
    }
    return $Version
}

function Invoke-Pack([string] $Project, [string] $Version) {
    dotnet pack $Project -c Release -o artifacts/nuget -p:GeneratePackageOnBuild=false -p:AuroraSkipPackToolAfterBuild=true "-p:Version=$Version" "-p:PackageVersion=$Version"
    if ($LASTEXITCODE) { throw "Pack failed for $Project." }
}

function Read-ArchiveXml([string] $Path, [string] $Entry, [string[]] $RequiredFiles) {
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $Path).Path)
    try {
        foreach ($file in $RequiredFiles) {
            if (!$archive.GetEntry($file).Length) { throw "Missing $file in $Path." }
        }
        $document = [xml]::new()
        $document.Load($archive.GetEntry($Entry).Open())
        return $document
    } finally {
        $archive.Dispose()
    }
}

function Get-VerifiedPackage([string] $Id, [string] $Version, [string[]] $RequiredFiles) {
    $file = "$Id.$Version.nupkg"
    $spec = Read-ArchiveXml "artifacts/nuget/$file" "$Id.nuspec" $RequiredFiles
    if ($spec.package.metadata.id -cne $Id -or $spec.package.metadata.version -cne $Version) {
        throw "Package identity mismatch in $file."
    }
    return $file
}

if ($buildEngine) { $EngineVersion = Get-PackageVersion $engine $EngineVersion }
if ($buildMcp) { $McpVersion = Get-PackageVersion $mcp $McpVersion }
if ($buildVsix) {
    $listing = Get-Content '.github/marketplace/vs-publish.json' -Raw | ConvertFrom-Json
    if ($listing.publisher -cne 'AuroraScript' -or $listing.identity.internalName -cne 'AuroraScript') {
        throw 'Expected the existing Marketplace listing AuroraScript.AuroraScript.'
    }
    $source = [xml](Get-Content $manifest -Raw)
    if (!$VsixVersion) { $VsixVersion = $source.PackageManifest.Metadata.Identity.Version }
    if ($VsixVersion -cnotmatch '\A(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2,3}\z') {
        throw 'VSIX requires three or four numeric version components.'
    }
}

$packages = @()
if ($buildEngine) {
    Invoke-Pack $engine $EngineVersion
    $files = @('analyzers/dotnet/cs/AuroraScript.Hosting.Generators.dll',
               'build/AuroraScript.JIT.targets', 'buildMultiTargeting/AuroraScript.JIT.targets',
               'tools/aurora/AuroraScript.NativeDeclarations.dll')
    $frameworks = ([xml](Get-Content $engine -Raw)).SelectSingleNode('/Project/PropertyGroup/TargetFrameworks').InnerText
    foreach ($tfm in $frameworks.Split(';')) { $files += "lib/$tfm/AuroraScript.dll" }
    $packages += Get-VerifiedPackage 'AuroraScript.JIT' $EngineVersion $files
    if (!(Test-Path "artifacts/nuget/AuroraScript.JIT.$EngineVersion.snupkg")) { throw 'Missing engine symbols.' }
}
if ($buildMcp) {
    Invoke-Pack $mcp $McpVersion
    # Validate all RID packages before making the pointer package available.
    $rids = ([xml](Get-Content $mcp -Raw)).Project.PropertyGroup.ToolPackageRuntimeIdentifiers
    foreach ($rid in $rids.Split(';')) {
        $binary = if ($rid.StartsWith('win-')) { 'AuroraScript.Mcp.exe' } else { 'AuroraScript.Mcp' }
        $packages += Get-VerifiedPackage "AuroraScript.Mcp.$rid" $McpVersion "tools/any/$rid/$binary"
    }
    $packages += Get-VerifiedPackage 'AuroraScript.Mcp' $McpVersion 'tools/any/any/DotnetToolSettings.xml'
}

if ($buildVsix) {
    # The VSIX project publishes the language server via MSBuild outside its project references.
    dotnet restore language-tools/AuroraScript.LanguageServer/AuroraScript.LanguageServer.csproj -r win-x64 -p:SelfContained=true
    if ($LASTEXITCODE) { throw 'Language server restore failed.' }
    $original = [IO.File]::ReadAllBytes((Resolve-Path $manifest).Path)
    try {
        $source.PackageManifest.Metadata.Identity.Version = $VsixVersion
        $source.Save((Resolve-Path $manifest).Path)
        msbuild.exe "$extension/AuroraScript.VisualStudio.csproj" -restore -m -p:Configuration=Release -p:AuroraSkipVsixVersionBump=true -p:DeployExtension=false -p:GeneratePackageOnBuild=false
        if ($LASTEXITCODE) { throw 'VSIX build failed.' }
    } finally {
        [IO.File]::WriteAllBytes((Resolve-Path $manifest).Path, $original)
    }
    $vsix = "$extension/bin/Release/net472/AuroraScript.VisualStudio.vsix"
    $xml = Read-ArchiveXml $vsix 'extension.vsixmanifest' @('AuroraScript.VisualStudio.dll', 'AuroraScript.VisualStudio.pkgdef', 'Server/AuroraScript.LanguageServer.exe')
    $identity = $xml.PackageManifest.Metadata.Identity
    if ($identity.Id -cne 'AuroraScript.VisualStudio' -or $identity.Publisher -cne $listing.publisher -or $identity.Version -ne $VsixVersion) {
        throw 'Unexpected VSIX identity or version.'
    }
    New-Item -ItemType Directory -Path artifacts/vsix -Force | Out-Null
    Copy-Item $vsix, '.github/marketplace/vs-publish.json', ".github/marketplace/$($listing.overview)" -Destination artifacts/vsix
}

if ($env:GITHUB_OUTPUT) {
    if ($packages.Count) { "packages=$(ConvertTo-Json -InputObject $packages -Compress)" >> $env:GITHUB_OUTPUT }
    if ($buildVsix) { 'vsix=true' >> $env:GITHUB_OUTPUT }
}
if ($env:GITHUB_STEP_SUMMARY) {
    '### Verified artifacts' >> $env:GITHUB_STEP_SUMMARY
    foreach ($file in $packages) { "- $file" >> $env:GITHUB_STEP_SUMMARY }
    if ($buildVsix) { "- [AuroraScript for Visual Studio](https://marketplace.visualstudio.com/items?itemName=AuroraScript.AuroraScript) $VsixVersion" >> $env:GITHUB_STEP_SUMMARY }
}
