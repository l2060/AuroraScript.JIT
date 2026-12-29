# Run from the repository root with PowerShell 7.3 or later.
$ErrorActionPreference = 'Stop'
$base = [IO.Directory]::CreateTempSubdirectory('AuroraScript.Declarations-')
$project = Join-Path $base.FullName '独立 host'
$feed = Join-Path $base.FullName 'packages'
$originalPackages = $env:NUGET_PACKAGES

function Invoke-HostBuild {
    param([string[]]$Arguments, [string]$ExpectedError)
    $output = & dotnet @Arguments 2>&1 | Out-String
    if ($ExpectedError) {
        if (!$LASTEXITCODE -or !$output.Contains($ExpectedError)) { throw "Expected $ExpectedError. $output" }
    } elseif ($LASTEXITCODE) { throw $output }
    return $output
}

try {
    dotnet pack src/AuroraScript.csproj -c Release -p:GeneratePackageOnBuild=false -p:PackageVersion=5.0.0-integration -o $feed
    if ($LASTEXITCODE) { throw 'Engine pack failed.' }
    # No repository imports, prebuilt host DLL, or global package cache.
    $env:NUGET_PACKAGES = Join-Path $base.FullName 'cache'
    New-Item -ItemType Directory "$project/Assets/Scripts/lib" | Out-Null
    Copy-Item "$PSScriptRoot/Host.csproj","$PSScriptRoot/Types.cs" -Destination $project
    Push-Location $project
    try {
        $file = 'Assets/Scripts/native.global.as'
        '@global();' | Set-Content Assets/Scripts/global.as
        '// local' | Set-Content Assets/Scripts/private.as
        '// copied' | Set-Content Assets/Scripts/lib/main.as
        $build = @('build','-c','Release','--no-restore','-p:AuroraAutoGenerate=true')
        $manual = @('msbuild','-t:AuroraGenerateNativeDeclarations','-p:Configuration=Release')
        $null = Invoke-HostBuild @('restore','--source',$feed)
        $null = Invoke-HostBuild @('build','-c','Release','--no-restore')
        if (Test-Path $file) { throw 'Generation should be opt-in.' }
        $first = Invoke-HostBuild $build
        if ([regex]::Matches($first, 'AuroraScript: 2 native types').Count -ne 1) { throw $first }
        $text = Get-Content $file -Raw
        foreach ($expected in 'declare type Boss', '/// Test actor.', 'declare type Hero', 'constructor(int32 hp)',
            '/// @param step Step', '/// @returns New value', 'func heal(float64 step = 1.5) float64;',
            'static const float64 PI = 3.141592653589793;', 'static const int32 max;') {
            if (!$text.Contains($expected)) { throw "Missing $expected in $text" }
        }
        if ([regex]::Matches($text, 'var int32 hp;').Count -ne 2 -or $text.Contains('Modern')) { throw $text }
        foreach ($framework in 'net10.0','net11.0') {
            $out = "bin/Release/$framework/Assets/Scripts"
            foreach ($name in 'native.global.as','global.as','lib/main.as') {
                if ((Get-FileHash "$out/$name").Hash -ne (Get-FileHash "Assets/Scripts/$name").Hash) {
                    throw "Invalid first-build copy of $name for $framework."
                }
            }
            if (Test-Path "$out/private.as") { throw 'Ignored CopyToOutputDirectory=Never.' }
        }

        $stamp = (Get-Item $file).LastWriteTimeUtc
        $second = Invoke-HostBuild $build
        if ($second.Contains(' native types -> ') -or (Get-Item $file).LastWriteTimeUtc -ne $stamp) { throw $second }

        $null = Invoke-HostBuild ($manual + '-p:AuroraNativeTargetFramework=net11.0' + '-p:AuroraNativeDeclarationDirectory=Manual')
        if (!(Get-Content 'Manual/native.global.as' -Raw).Contains('declare type Modern')) { throw 'Wrong manual framework.' }

        '// manual edit' | Add-Content $file
        $null = Invoke-HostBuild $build 'AURORADECL002'
        if (!(Get-Content $file -Raw).Contains('// manual edit')) { throw 'Edited declarations overwritten.' }
        $null = Invoke-HostBuild ($manual + '-p:AuroraOverwrite=true')
        if ((Get-Content $file -Raw) -cne $text) { throw 'Manual regeneration failed.' }

        '[NativeType("Hero")] public partial class Duplicate { }' | Add-Content Types.cs
        $null = Invoke-HostBuild $manual 'Duplicate native type'
        if ((Get-Content $file -Raw) -cne $text) { throw 'Failed generation replaced the last valid file.' }
        if ((Get-Content Assets/Scripts/global.as -Raw).Trim() -cne '@global();') { throw 'Handwritten globals modified.' }
    } finally { Pop-Location }
} finally {
    $env:NUGET_PACKAGES = $originalPackages
    $target = Get-Item -LiteralPath $base.FullName
    if ($target.Parent.FullName -eq (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\','/') -and
        $target.Name.StartsWith('AuroraScript.Declarations-') -and !$target.LinkType) {
        Remove-Item -LiteralPath $target.FullName -Recurse
    }
}

Write-Host 'Native declaration package integration checks passed.'
# GitHub Actions propagates the last native exit code, which belongs to the expected duplicate-type failure.
exit 0
