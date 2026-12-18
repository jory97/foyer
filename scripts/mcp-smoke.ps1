# Smoke test for the agent layer (Docs/agent-design.md, phases 1-2).
# Starts Foyer with a test policy, drives it over MCP, checks allow / deny / validation / audit, then restores config.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\mcp-smoke.ps1 [-Exe path\to\FoyerApp.exe]
param(
    [string]$Exe = (Join-Path $PSScriptRoot "..\bin\Debug\net8.0-windows10.0.19041.0\FoyerApp.exe"),
    [int]$Port = 8765
)
$ErrorActionPreference = "Stop"
$dir = Split-Path (Resolve-Path $Exe)
$cfg = Join-Path $dir "appsettings.json"
$backup = "$cfg.smoke-backup"
$url = "http://localhost:$Port/mcp"
$samplePage = (Resolve-Path (Join-Path $PSScriptRoot "..\samples\content-tools.html")).Path
$otherPage = (Resolve-Path (Join-Path $PSScriptRoot "..\Docs\README.txt")).Path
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
        LaunchApp   = @{ Enabled = $false }
        Agent       = @{
            Policy  = @{
                "local-admin" = @{ allow = @("system_*", "audio_*", "web_*", "content_*"); confirm = @("risk:high") }
                visitor       = @{
                    allow = @("content_*", "audio_set_volume")
                    limits = @{ audio_set_volume = @{ volume = @{ max = 70 } } }
                    rateLimitPerMinute = 10
                }
            }
            Content = @{ AllowRegisterFrom = @("file:///*") }
            Mcp     = @{ Enabled = $true; Port = $Port }
        }
    } | ConvertTo-Json -Depth 10 | Set-Content $cfg -Encoding UTF8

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

    $limited = $false
    foreach ($i in 1..12) { if ((AsVisitor "content_echo").error -like "*rate limit*") { $limited = $true; break } }
    Check "visitor rate limit enforced" $limited

    Call "web_navigate" @{ url = $otherPage } | Out-Null
    foreach ($i in 1..10) { if (-not ((ToolNames) -contains "content_echo")) { break }; Start-Sleep -Milliseconds 500 }
    Check "content tools dropped after navigation" (-not ((ToolNames) -contains "content_echo"))

    $audit = Get-Content (Join-Path $dir ("logs\agent-audit-{0:yyyyMMdd}.jsonl" -f (Get-Date))) | ForEach-Object { $_ | ConvertFrom-Json }
    Check "denied call audited" (@($audit | Where-Object { $_.tool -eq "camera_list" -and $_.decision -eq "denied" }).Count -gt 0)
}
finally {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
    Move-Item $backup $cfg -Force
}
if ($failed) { Write-Host "$failed check(s) failed" -ForegroundColor Red; exit 1 } else { Write-Host "all checks passed" }
