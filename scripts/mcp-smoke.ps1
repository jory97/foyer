# Smoke test for the agent layer (Docs/agent-design.md, phases 1, 2 and 4).
# Phase 4 parts: built-in assistant (mock LLM), external-program tools over the named pipe,
# overlay-app watchdog (PING.EXE stands in for a crashing app), system_diagnose. Presence is only reported, not asserted.
# Starts Foyer with a test policy, drives it over MCP, checks allow / deny / validation / audit, then restores config.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\mcp-smoke.ps1 [-Exe path\to\FoyerApp.exe]
param(
    [string]$Exe = (Join-Path $PSScriptRoot "..\bin\Debug\net8.0-windows10.0.19041.0\FoyerApp.exe"),
    [int]$Port = 8765,
    [int]$MockLlmPort = 11555
)
$ErrorActionPreference = "Stop"
$dir = Split-Path (Resolve-Path $Exe)
$cfg = Join-Path $dir "appsettings.json"
$backup = "$cfg.smoke-backup"
$url = "http://localhost:$Port/mcp"
$samplePage = (Resolve-Path (Join-Path $PSScriptRoot "..\samples\content-tools.html")).Path
$otherPage = (Resolve-Path (Join-Path $PSScriptRoot "..\Docs\README.txt")).Path
$mockLog = Join-Path $env:TEMP "foyer-mock-llm.log"
$appLog = Join-Path $env:TEMP "foyer-app-tool.log"
$started = Get-Date
$failed = 0

function Check($name, $cond) {
    if ($cond) { Write-Host "PASS $name" } else { Write-Host "FAIL $name" -ForegroundColor Red; $script:failed++ }
}
function Rpc($method, $params = @{}) {
    $body = @{ jsonrpc = "2.0"; id = 1; method = $method; params = $params } | ConvertTo-Json -Depth 10
    Invoke-RestMethod -Uri $url -Method Post -ContentType "application/json" -Body ([Text.Encoding]::UTF8.GetBytes($body))
}
function Call($tool, $toolArgs = @{}) { (Rpc "tools/call" @{ name = $tool; arguments = $toolArgs }).result }
function ToolNames { (Rpc "tools/list").result.tools.name }
function AsVisitor($tool, $toolArgs = @{}) { (Call "content_try_as_visitor" @{ name = $tool; args = $toolArgs }).content[0].text | ConvertFrom-Json }

Copy-Item $cfg $backup -Force
$proc = $null
try {
    @{
        AppSettings = @{ DefaultUrl = $samplePage }
        # Stand-in overlay app that "crashes" after ~2 s. Note: closing Foyer ends every PING.EXE of this user.
        LaunchApp   = @{ Enabled = $true; ExePath = "$env:WINDIR\System32\PING.EXE"; Arguments = "-n 3 127.0.0.1"; AutoRestart = $true }
        Agent       = @{
            Policy  = @{
                "local-admin" = @{ allow = @("system_*", "audio_*", "web_*", "content_*", "app_avatar_*"); confirm = @("risk:high") }
                visitor       = @{
                    allow = @("content_*", "audio_set_volume")
                    limits = @{ audio_set_volume = @{ volume = @{ max = 70 } } }
                    rateLimitPerMinute = 10
                }
            }
            Content   = @{ AllowRegisterFrom = @("file:///*") }
            Mcp       = @{ Enabled = $true; Port = $Port }
            AppTools  = @{ Enabled = $true }
            Presence  = @{ Enabled = $true }
            Assistant = @{ Enabled = $true; LlmUrl = "http://localhost:$MockLlmPort/v1"; Model = "mock"; Speak = $false }
        }
    } | ConvertTo-Json -Depth 10 | Set-Content $cfg -Encoding UTF8

    # Mock local LLM (OpenAI-compatible): first asks for a tool call, then answers once it sees the tool result.
    Remove-Item $mockLog -ErrorAction SilentlyContinue
    $mock = Start-Job -ArgumentList $MockLlmPort, $mockLog -ScriptBlock {
        param($port, $log)
        $l = New-Object System.Net.HttpListener
        $l.Prefixes.Add("http://localhost:$port/")
        $l.Start()
        while ($true) {
            $ctx = $l.GetContext()
            $body = (New-Object IO.StreamReader($ctx.Request.InputStream, [Text.Encoding]::UTF8)).ReadToEnd()
            Add-Content $log $body -Encoding UTF8
            if ($body -match '"role":"tool"') { $reply = '{"choices":[{"message":{"role":"assistant","content":"message shown"}}]}' }
            else { $reply = '{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"content_show_message","arguments":"{\"text\":\"hello\"}"}}]}}]}' }
            $bytes = [Text.Encoding]::UTF8.GetBytes($reply)
            $ctx.Response.ContentType = "application/json"
            $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
            $ctx.Response.Close()
        }
    }

    # External program: registers app_avatar_wave over \\.\pipe\foyer-tools and answers calls.
    Remove-Item $appLog -ErrorAction SilentlyContinue
    $appJob = Start-Job -ArgumentList $appLog -ScriptBlock {
        param($log)
        $pipe = New-Object IO.Pipes.NamedPipeClientStream(".", "foyer-tools", [IO.Pipes.PipeDirection]::InOut)
        $pipe.Connect(90000)
        $utf8 = New-Object Text.UTF8Encoding($false)
        $reader = New-Object IO.StreamReader($pipe, $utf8)
        $writer = New-Object IO.StreamWriter($pipe, $utf8)
        $writer.AutoFlush = $true
        function Send($o) { $writer.WriteLine(($o | ConvertTo-Json -Depth 10 -Compress)) }
        Send @{ jsonrpc = "2.0"; id = 1; method = "tools/register"; params = @{ app = "sync"; tools = @(@{ name = "window" }) } }
        Add-Content $log ("clash " + $reader.ReadLine())
        Send @{ jsonrpc = "2.0"; id = 2; method = "tools/register"; params = @{ app = "avatar"; tools = @(@{
            name = "wave"; description = "Wave at the visitor."; risk = "low"
            inputSchema = @{ type = "object"; properties = @{ gesture = @{ type = "string" } } } }) } }
        Add-Content $log ("register " + $reader.ReadLine())
        # Answer one call, then disconnect (exiting on its own; Stop-Job would hang on the blocking read).
        while ($null -ne ($line = $reader.ReadLine())) {
            $m = $line | ConvertFrom-Json
            if ($m.method -eq "tools/call") { Send @{ jsonrpc = "2.0"; id = $m.id; result = @{ waved = $m.params.arguments.gesture } }; break }
        }
        $pipe.Dispose()
    }

    $proc = Start-Process $Exe -PassThru
    $init = $null
    foreach ($i in 1..60) {
        try { $init = Rpc "initialize" @{ protocolVersion = "2025-06-18" }; break } catch { Start-Sleep 1 }
    }
    Check "initialize" ($init.result.serverInfo.name -eq "foyer")

    $names = (Rpc "tools/list").result.tools.name
    Check "tools/list shows allowed tool" ($names -contains "system_status")
    Check "tools/list hides tool outside allow" (-not ($names -contains "camera_list"))
    Check "tools/list hides tool needing confirmation" (-not ($names -contains "system_screenshot"))

    $r = Call "system_status"
    Check "allowed call succeeds" (-not $r.isError -and $r.content[0].text -like '*"webViewReady"*')

    $r = Call "audio_set_volume" @{ volume = 150 }
    Check "out-of-range argument rejected" ($r.isError -and $r.content[0].text -like "*0-100*")

    $r = Call "camera_list"
    Check "tool outside allow denied" ($r.isError -and $r.content[0].text -like "*not allowed*")

    $r = Call "system_screenshot"
    Check "high-risk tool needs confirmation" ($r.isError -and $r.content[0].text -like "*confirmation*")

    $status = 0
    try {
        Invoke-WebRequest -Uri $url -Method Post -ContentType "application/json" -Headers @{ Origin = "https://evil.example" } -Body '{"jsonrpc":"2.0","id":1,"method":"ping"}' -UseBasicParsing | Out-Null
    } catch { $status = [int]$_.Exception.Response.StatusCode }
    Check "foreign Origin refused" ($status -eq 403)

    # --- phase 2: content tools and the visitor policy ---
    foreach ($i in 1..30) { if ((ToolNames) -contains "content_echo") { break }; Start-Sleep 1 }
    Check "page registered content tools" ((ToolNames) -contains "content_echo")

    $r = Call "content_echo" @{ hello = "foyer" }
    Check "content tool answered by page" (-not $r.isError -and ($r.content[0].text | ConvertFrom-Json).hello -eq "foyer")

    $v = AsVisitor "system_status"
    Check "visitor denied tool outside its allow" (-not $v.ok -and $v.error -like "*not allowed*")

    $v = AsVisitor "audio_set_volume" @{ volume = 90 }
    Check "visitor limit enforced" (-not $v.ok -and $v.error -like "*limit*")

    $v = AsVisitor "content_echo" @{ a = 1 }
    Check "visitor allowed call succeeds" ($v.ok -and $v.result.a -eq 1)

    # --- phase 4: built-in assistant against the mock LLM ---
    $a = (Call "content_ask_assistant" @{ text = "please greet the visitor" }).content[0].text | ConvertFrom-Json
    Check "assistant answers after a tool round" ($a.ok -and $a.reply -eq "message shown")
    # The first logged request is the startup warm-up; pick the visitor's turn.
    $first = Get-Content $mockLog -Encoding UTF8 | Where-Object { $_ -like "*please greet*" } | Select-Object -First 1 | ConvertFrom-Json
    $offered = @($first.tools.function.name)
    Check "assistant offers only visitor tools" (($offered -contains "content_show_message") -and -not ($offered -contains "system_status"))
    Check "assistant sends the user text" (@($first.messages | Where-Object role -eq "user").content -eq "please greet the visitor")

    # --- phase 4: external-program tools ---
    foreach ($i in 1..30) { if ((ToolNames) -contains "app_avatar_wave") { break }; Start-Sleep 1 }
    Check "external program registered a tool" ((ToolNames) -contains "app_avatar_wave")
    Check "app name clashing with core tools refused" ((Get-Content $appLog -ErrorAction SilentlyContinue) -match "^clash .*clashes with built-in tools")
    $r = Call "app_avatar_wave" @{ gesture = "hello" }
    Check "external program answers a call" (-not $r.isError -and $r.content[0].text -like '*"waved":"hello"*')
    Wait-Job $appJob -Timeout 15 | Out-Null
    foreach ($i in 1..10) { if (-not ((ToolNames) -contains "app_avatar_wave")) { break }; Start-Sleep -Milliseconds 500 }
    Check "external tools dropped when the program disconnects" (-not ((ToolNames) -contains "app_avatar_wave"))

    # --- phase 4: self-diagnostics ---
    $d = (Call "system_diagnose").content[0].text | ConvertFrom-Json
    Check "system_diagnose reports checks" ((@($d.checks | Where-Object { $_.name -eq "webview" -and $_.ok }).Count -eq 1) -and (@($d.checks.name) -contains "disk"))

    $limited = $false
    foreach ($i in 1..12) { if ((AsVisitor "content_echo").error -like "*rate limit*") { $limited = $true; break } }
    Check "visitor rate limit enforced" $limited

    Call "web_navigate" @{ url = $otherPage } | Out-Null
    foreach ($i in 1..10) { if (-not ((ToolNames) -contains "content_echo")) { break }; Start-Sleep -Milliseconds 500 }
    Check "content tools dropped after navigation" (-not ((ToolNames) -contains "content_echo"))

    # --- phase 4: overlay-app watchdog (PING exits after ~2 s, restart after 3 s, give up after 3 restarts) ---
    $auditFile = Join-Path $dir ("logs\agent-audit-{0:yyyyMMdd}.jsonl" -f (Get-Date))
    function Events { Get-Content $auditFile -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $_.decision -eq "event" -and [datetime]$_.time -ge $started } }
    foreach ($i in 1..60) { if (@(Events | Where-Object tool -eq "app.restart_gave_up").Count) { break }; Start-Sleep 1 }
    $ev = @(Events)
    Check "app.exited raised when the overlay app dies" (@($ev | Where-Object tool -eq "app.exited").Count -ge 1)
    Check "overlay app restarted automatically" (@($ev | Where-Object tool -eq "app.restarted").Count -eq 3)
    Check "watchdog gives up after 3 restarts" (@($ev | Where-Object tool -eq "app.restart_gave_up").Count -eq 1)
    $seen = @($ev | Where-Object tool -eq "presence.changed")
    Write-Host ("INFO presence events during the run: {0} ({1})" -f $seen.Count, (($seen | ForEach-Object { $_.args.present }) -join ","))

    $audit = Get-Content $auditFile -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json }
    Check "denied call audited" (@($audit | Where-Object { $_.tool -eq "camera_list" -and $_.decision -eq "denied" }).Count -gt 0)
    Check "assistant tool call audited as visitor" (@($audit | Where-Object { $_.tool -eq "content_show_message" -and $_.principal -eq "visitor" -and $_.ok }).Count -gt 0)
}
finally {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
    if ($mock) { Stop-Job $mock; Remove-Job $mock -Force }
    if ($appJob) { Remove-Job $appJob -Force }
    Move-Item $backup $cfg -Force
}
if ($failed) { Write-Host "$failed check(s) failed" -ForegroundColor Red; exit 1 } else { Write-Host "all checks passed" }
