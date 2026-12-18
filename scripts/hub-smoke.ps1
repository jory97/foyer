# End-to-end test for phase 3 (Docs/agent-design.md): FoyerHub + two kiosks.
# Starts the hub and two Foyer instances (the second from a temp copy), drives them as an operator agent
# over the hub's MCP endpoint, approves / rejects a high-risk call from the console API, then cleans up.
# Build first: dotnet build FoyerApp.csproj; dotnet build server\FoyerHub\FoyerHub.csproj
# Usage: powershell -ExecutionPolicy Bypass -File scripts\hub-smoke.ps1
param(
    [string]$KioskDir = (Join-Path $PSScriptRoot "..\bin\Debug\net8.0-windows10.0.19041.0"),
    [string]$HubDll = (Join-Path $PSScriptRoot "..\server\FoyerHub\bin\Debug\net8.0\FoyerHub.dll"),
    [int]$Port = 8080
)
$ErrorActionPreference = "Stop"
$KioskDir = (Resolve-Path $KioskDir).Path
$hub = "http://localhost:$Port"
$opToken = "smoke-operator-" + [guid]::NewGuid().ToString("N")
$consolePw = "smoke-" + [guid]::NewGuid().ToString("N").Substring(0, 12)
$basic = "Basic " + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("admin:$consolePw"))
$tokens = @{ "lobby-1" = [guid]::NewGuid().ToString("N"); "lobby-2" = [guid]::NewGuid().ToString("N") }
$copyDir = Join-Path $env:TEMP ("foyer-kiosk2-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
$failed = 0
$procs = @()

function Check($name, $cond) {
    if ($cond) { Write-Host "PASS $name" } else { Write-Host "FAIL $name" -ForegroundColor Red; $script:failed++ }
}
function McpBody($method, $params) { @{ jsonrpc = "2.0"; id = 1; method = $method; params = $params } | ConvertTo-Json -Depth 10 }
function Mcp($method, $params = @{}) {
    $body = [Text.Encoding]::UTF8.GetBytes((McpBody $method $params))
    Invoke-RestMethod -Uri "$hub/mcp" -Method Post -ContentType "application/json" -Headers @{ Authorization = "Bearer $opToken" } -Body $body
}
function Call($tool, $toolArgs) { (Mcp "tools/call" @{ name = $tool; arguments = $toolArgs }).result }
function State { Invoke-RestMethod -Uri "$hub/console/api/state" -Headers @{ Authorization = $basic } }
function StatusOf($block) { try { & $block | Out-Null; 200 } catch { [int]$_.Exception.Response.StatusCode } }
function WriteKioskConfig($dir, $id) {
    @{
        AppSettings = @{ DefaultUrl = "" }
        LaunchApp   = @{ Enabled = $false }
        Agent       = @{
            Policy = @{ operator = @{ allow = @("*"); confirm = @("risk:high") } }
            Remote = @{ Enabled = $true; ServerUrl = "ws://localhost:$Port/kiosk"; KioskId = $id; Token = $tokens[$id] }
        }
    } | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $dir "appsettings.json") -Encoding UTF8
}
# Runs a tools/call in a background job so the console can answer its confirmation meanwhile.
function StartCall($tool, $toolArgs) {
    $body = McpBody "tools/call" @{ name = $tool; arguments = $toolArgs }
    Start-Job -ArgumentList "$hub/mcp", $opToken, $body -ScriptBlock {
        param($u, $t, $b)
        Invoke-RestMethod -Uri $u -Method Post -ContentType "application/json" -Headers @{ Authorization = "Bearer $t" } -Body ([Text.Encoding]::UTF8.GetBytes($b)) -TimeoutSec 150
    }
}
function DecidePending($kioskId, $approve) {
    foreach ($i in 1..30) {
        $c = @((State).confirms | Where-Object { $_.kioskId -eq $kioskId })
        if ($c.Count) {
            Invoke-RestMethod -Uri "$hub/console/api/confirm/$($c[0].id)?approve=$approve" -Method Post -Headers @{ Authorization = $basic; "X-Foyer-Console" = "1" } | Out-Null
            return $c[0]
        }
        Start-Sleep -Milliseconds 500
    }
}

$cfgBackup = "$KioskDir\appsettings.json.smoke-backup"
Copy-Item "$KioskDir\appsettings.json" $cfgBackup -Force
try {
    $hubArgs = @("`"$HubDll`"", "--Urls=$hub", "--OperatorToken=$opToken", "--Console:Password=$consolePw",
        "--Kiosks:lobby-1=$($tokens['lobby-1'])", "--Kiosks:lobby-2=$($tokens['lobby-2'])")
    $procs += Start-Process dotnet -ArgumentList $hubArgs -PassThru -WindowStyle Hidden
    $hubUp = $false
    foreach ($i in 1..20) {
        if ($procs[0].HasExited) { break }
        if ((StatusOf { Invoke-RestMethod -Uri "$hub/console/api/state" -TimeoutSec 2 }) -eq 401) { $hubUp = $true; break }
        Start-Sleep 1
    }
    if (-not $hubUp) { throw "FoyerHub did not start; run: dotnet `"$HubDll`" --OperatorToken=... to see why" }

    WriteKioskConfig $KioskDir "lobby-1"
    robocopy $KioskDir $copyDir /E /NFL /NDL /NJH /NJS /XD logs "FoyerApp.exe.WebView2" | Out-Null
    WriteKioskConfig $copyDir "lobby-2"
    $procs += Start-Process (Join-Path $KioskDir "FoyerApp.exe") -PassThru
    $procs += Start-Process (Join-Path $copyDir "FoyerApp.exe") -PassThru

    $online = @()
    foreach ($i in 1..90) {
        try { $online = @(((Call "list_kiosks" @{}).content[0].text | ConvertFrom-Json) | Where-Object online).kioskId } catch { }
        if ($online.Count -eq 2) { break }
        Start-Sleep 1
    }
    Check "both kiosks connected" ($online.Count -eq 2)

    Check "MCP without operator token refused" ((StatusOf { Invoke-RestMethod -Uri "$hub/mcp" -Method Post -ContentType "application/json" -Body (McpBody "ping" @{}) }) -eq 401)
    Check "console without login refused" ((StatusOf { Invoke-RestMethod -Uri "$hub/console/api/state" }) -eq 401)
    Check "console POST without X-Foyer-Console refused" ((StatusOf { Invoke-RestMethod -Uri "$hub/console/api/confirm/x?approve=true" -Method Post -Headers @{ Authorization = $basic } }) -eq 403)

    $ws = New-Object System.Net.WebSockets.ClientWebSocket
    $ws.Options.SetRequestHeader("Authorization", "Bearer wrong-token")
    $ws.Options.SetRequestHeader("X-Kiosk-Id", "lobby-1")
    $badTokenRejected = $false
    try { $ws.ConnectAsync([Uri]"ws://localhost:$Port/kiosk", [Threading.CancellationToken]::None).Wait() } catch { $badTokenRejected = $true }
    Check "kiosk with wrong token refused" $badTokenRejected

    foreach ($id in "lobby-1", "lobby-2") {
        $r = Call "system_status" @{ kioskId = $id }
        Check "system_status on $id" (-not $r.isError -and $r.content[0].text -like '*"webViewReady"*')
    }

    $shot = (Mcp "tools/list").result.tools | Where-Object name -eq "system_screenshot"
    Check "high-risk tool listed with kioskId once an operator console exists" ($shot -and $shot.inputSchema.required -contains "kioskId")

    $job = StartCall "system_screenshot" @{ kioskId = "lobby-1" }
    $asked = DecidePending "lobby-1" "true"
    $r = (Receive-Job $job -Wait -AutoRemoveJob).result
    Check "confirmation shown in console" ($asked.request.tool -eq "system_screenshot")
    Check "approved call runs" (-not $r.isError -and $r.content[0].type -eq "image")

    $job = StartCall "system_screenshot" @{ kioskId = "lobby-2" }
    DecidePending "lobby-2" "false" | Out-Null
    $r = (Receive-Job $job -Wait -AutoRemoveJob).result
    Check "rejected call refused" ($r.isError -and $r.content[0].text -like "*not approved*")

    Start-Sleep 1
    $audit = (State).audit
    Check "audit synced from both kiosks" ((@($audit.kioskId | Sort-Object -Unique) -join ",") -eq "lobby-1,lobby-2")
    Check "audit records the decisions" ((@($audit | Where-Object decision -eq "confirmed").Count -gt 0) -and (@($audit | Where-Object decision -eq "rejected").Count -gt 0))
}
finally {
    foreach ($p in $procs) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
    Move-Item $cfgBackup "$KioskDir\appsettings.json" -Force
    Start-Sleep 1
    if (Test-Path $copyDir) { Remove-Item $copyDir -Recurse -Force -ErrorAction SilentlyContinue }
}
if ($failed) { Write-Host "$failed check(s) failed" -ForegroundColor Red; exit 1 } else { Write-Host "all checks passed" }
