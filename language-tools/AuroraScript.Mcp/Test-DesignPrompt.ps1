#Requires -Version 7.0
param([string] $Executable)

$ErrorActionPreference = 'Stop'
$start = [System.Diagnostics.ProcessStartInfo]::new()
$start.WorkingDirectory = [IO.Path]::GetTempPath()
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
$start.StandardOutputEncoding = [Text.Encoding]::UTF8
if ($Executable) {
    $start.FileName = (Resolve-Path -LiteralPath $Executable).Path
} else {
    $start.FileName = 'dotnet'
    $start.ArgumentList.Add((Resolve-Path "$PSScriptRoot/bin/Release/net10.0/AuroraScript.Mcp.dll").Path)
}

function Invoke-AuroraRequest($Method, $Parameters = @{}) {
    $script:requestId++
    $packet = @{ jsonrpc = '2.0'; id = $script:requestId; method = $Method; params = $Parameters }
    $server.StandardInput.WriteLine(($packet | ConvertTo-Json -Compress -Depth 12))
    $line = $server.StandardOutput.ReadLineAsync()
    if (!$line.Wait(15000)) { throw "Timeout waiting for $Method" }
    $reply = $line.Result | ConvertFrom-Json
    if ($reply.error -or $reply.id -ne $script:requestId) { throw "Invalid $Method response $($line.Result)" }
    return $reply.result
}

function Invoke-AuroraTool($Name, $Arguments) {
    $result = Invoke-AuroraRequest 'tools/call' @{ name = "aurora_$Name"; arguments = $Arguments }
    if ($result.isError) { throw $result.content[0].text }
    return $result.content[0].text
}

$script:requestId = 0
$server = [System.Diagnostics.Process]::Start($start)
try {
    $init = Invoke-AuroraRequest 'initialize'
    if (!$init.instructions -or $null -eq $init.capabilities.prompts) { throw 'Missing authoring instructions' }
    $server.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $prompts = Invoke-AuroraRequest 'prompts/list'
    if ($prompts.prompts.name -notcontains 'aurora_design_script') { throw 'Missing design prompt' }
    $invalid = Invoke-AuroraTool 'list_examples' @{ kind = 'invalid' } | ConvertFrom-Json
    foreach ($path in 'invalid/implicit-script-object.as', 'invalid/missing-script-field.as') {
        $example = $invalid.invalid | Where-Object path -eq $path
        $source = Invoke-AuroraTool 'get_example' @{ path = $path }
        $result = Invoke-AuroraTool 'check_script' @{ source = $source } | ConvertFrom-Json
        if (!$example -or $result.valid -or $result.diagnostics[0].code -ne $example.code) {
            throw "Unexpected diagnostic for $path. $result"
        }
    }
    $api = Invoke-AuroraTool 'get_host_api' @{ path = 'AuroraEngine.BuildAsync' } | ConvertFrom-Json
    if (!$api.definition.overloads) { throw 'Missing host overloads' }
    $api = Invoke-AuroraTool 'get_runtime_api' @{ path = 'Path.changeExt' } | ConvertFrom-Json
    if ($api.access -ne 'Path.changeExt' -or $api.alternatives[0].access -ne 'receiver.changeExt') {
        throw 'Missing Path access forms'
    }
    $manifest = Invoke-AuroraTool 'list_examples' @{ kind = 'valid' } | ConvertFrom-Json
    foreach ($pattern in 'jobs', 'packed') {
        $path = if ($pattern -eq 'jobs') { 'valid/typed-jobs.as' } else { 'valid/packed-scale.as' }
        $example = $manifest.valid | Where-Object path -eq $path
        $source = Invoke-AuroraTool 'get_example' @{ path = $path }
        $request = @{
            task = if ($pattern -eq 'jobs') { 'Double two job inputs and count completions' } else { 'Scale a packed batch twice' }
            deliverables = 'A runnable module and regression checks'
            acceptance = "Return $($example.expected | ConvertTo-Json -Compress)"
            constraints = 'Keep input unchanged'
            pattern = $pattern
        }
        $prompt = Invoke-AuroraRequest 'prompts/get' @{ name = 'aurora_design_script'; arguments = $request }
        $message = $prompt.messages[0].content.text
        foreach ($field in 'task', 'deliverables', 'acceptance', 'constraints') {
            if (!$message.Contains($request[$field])) { throw "Missing $field for $path" }
        }
        if (!$example -or !$message.Contains($source)) { throw "Missing reference for $path" }
        $params = @{ source = $source; moduleName = $example.moduleName; methodName = $example.entry }
        $run = Invoke-AuroraTool 'run_script' $params | ConvertFrom-Json
        if (!$run.success -or ($run.result | ConvertTo-Json -Compress) -ne ($example.expected | ConvertTo-Json -Compress)) {
            throw "Unexpected result for $path"
        }
        Write-Output "$path returned $($run.resultText)"
    }
} finally {
    $server.StandardInput.Close()
    if (!$server.WaitForExit(3000)) { $server.Kill() }
    $server.Dispose()
}
