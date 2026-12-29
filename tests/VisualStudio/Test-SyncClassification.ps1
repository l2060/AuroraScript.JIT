# Run with Windows PowerShell after building the Release VSIX. The in-process VS
# tagger is independent of TextMate and the language server's semantic tokens.
param([string]$ExtensionDirectory = "$PSScriptRoot\..\..\language-tools\AuroraScript.VisualStudio\bin\Release\net472")

$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -prerelease -requires Microsoft.VisualStudio.Component.CoreEditor -property installationPath
if (!$vs) { throw 'Visual Studio editor assemblies required.' }
$editor = "$vs\Common7\IDE\CommonExtensions\Microsoft\Editor"
# VS 2026 provides newer versions of the editor assemblies referenced by the VSIX.
$editorAssemblies = @{}
foreach ($name in 'CoreUtility', 'Text.Data', 'Text.Logic', 'Text.UI', 'Text.UI.Wpf') {
    $editorAssemblies["Microsoft.VisualStudio.$name"] = [Reflection.Assembly]::LoadFrom("$editor\Microsoft.VisualStudio.$name.dll")
}
foreach ($name in 'System.Buffers', 'System.Memory', 'System.Numerics.Vectors', 'System.Runtime.CompilerServices.Unsafe') {
    $editorAssemblies[$name] = [Reflection.Assembly]::LoadFrom("$vs\Common7\IDE\PublicAssemblies\$name.dll")
}

function Test-TokenColor([string]$source, [string]$word, [char]$previous, [string]$expected, [string]$priorName = '') {
    $symbols = $collect.Invoke($null, @($source, $empty))
    $start = $source.LastIndexOf($word, [StringComparison]::Ordinal)
    $actual = $classify.Invoke($null, @($source, $start, ($start + $word.Length), $word, $enums, $symbols, $priorName, $previous))
    if ($actual -cne "AuroraScript.$expected") {
        throw "Expected $word to be $expected in '$source', got '$actual'."
    }
}

$resolve = [ResolveEventHandler]{ param($sender, $e) $editorAssemblies[$e.Name.Split(',')[0]] }
[AppDomain]::CurrentDomain.add_AssemblyResolve($resolve)
try {
    $assembly = [Reflection.Assembly]::LoadFrom("$ExtensionDirectory\AuroraScript.VisualStudio.dll")
    $tagger = $assembly.GetType('AuroraScript.VisualStudio.Language.AuroraSyntaxTagger', $true)
    $flags = [Reflection.BindingFlags]'NonPublic, Static'
    $empty = $tagger.GetField('EmptyAmbientDeclarations', $flags).GetValue($null)
    $collect = $tagger.GetMethod('CollectSymbolIndex', $flags)
    $classify = $tagger.GetMethod('GetIdentifierClassification', $flags)
    $enums = [Collections.Generic.Dictionary[string,bool]]::new()

    $source = 'export native func take() Boolean { sync (gate, 0) { return true; } failed { return false; } }'
    Test-TokenColor $source 'failed' '}' ControlFlow
    Test-TokenColor $source 'sync' '{' ControlFlow
    Test-TokenColor 'sync (gate) { return stock; }' 'sync' ([char]0) ControlFlow
    Test-TokenColor 'if (ready) sync (pick(a, b), 100) /* wait */ {}' 'sync' ')' ControlFlow
    Test-TokenColor "sync (gate, 1) {} /* busy */ failed`n{" 'failed' '}' ControlFlow
    Test-TokenColor 'func run() { sync(gate); }' 'sync' '{' FunctionCall
    Test-TokenColor 'sync (gate) {} failed();' 'failed' '}' FunctionCall
    Test-TokenColor 'state.failed' 'failed' '.' Property 'state'
    Test-TokenColor 'var state = { failed: false };' 'failed' '{' MapKey
    Test-TokenColor 'switch (n) { case 0: break; }' 'switch' ([char]0) ControlFlow
    Write-Output 'Visual Studio sync classification passed.'
} finally {
    [AppDomain]::CurrentDomain.remove_AssemblyResolve($resolve)
}
