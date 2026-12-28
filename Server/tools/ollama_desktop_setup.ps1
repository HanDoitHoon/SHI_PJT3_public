# HoloClassroom: Ollama on the desktop (the PC with the GPU), used by the server on the laptop.
#
# Run this ON THE DESKTOP, in PowerShell **as administrator** (firewall rule needs it):
#     powershell -ExecutionPolicy Bypass -File .\ollama_desktop_setup.ps1
#     powershell -ExecutionPolicy Bypass -File .\ollama_desktop_setup.ps1 -Model exaone3.5:2.4b
#
# What it does (each step is skipped if already done):
#   1. installs Ollama with winget (official package Ollama.Ollama)
#   2. OLLAMA_HOST=0.0.0.0:11434  -> listen on the LAN, not only on this PC
#      OLLAMA_KEEP_ALIVE=30m      -> the model stays in VRAM between questions
#   3. firewall: allow TCP 11434 on Private networks only (not on public Wi-Fi)
#   4. restarts Ollama so it picks the settings up
#   5. ollama pull <model>, then a Korean test answer
#   6. prints this PC's IP and the line to run on the laptop
#
# Undo: Remove-NetFirewallRule -DisplayName "Ollama (HoloClassroom)"
#       [Environment]::SetEnvironmentVariable("OLLAMA_HOST", $null, "User")
param(
    [string]$Model = "exaone3.5:7.8b",   # LG, Korean, ~4.8 GB, VRAM 8 GB+. Less VRAM: exaone3.5:2.4b
    [int]$Port = 11434
)
$ErrorActionPreference = "Stop"
function Step($t) { Write-Host "`n== $t" -ForegroundColor Cyan }
function Ok($t)   { Write-Host "   OK  $t" -ForegroundColor Green }
function Warn($t) { Write-Host "   !!  $t" -ForegroundColor Yellow }

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { Warn "not running as administrator: the firewall step will be skipped" }

# ---- 0. GPU (just to know what to expect)
Step "GPU"
$gpu = Get-CimInstance Win32_VideoController | Select-Object -ExpandProperty Name
$gpu | ForEach-Object { Ok $_ }
if (Get-Command nvidia-smi -ErrorAction SilentlyContinue) {
    nvidia-smi --query-gpu=name,memory.total --format=csv,noheader | ForEach-Object { Ok "VRAM: $_" }
} else {
    Warn "nvidia-smi not found: no NVIDIA GPU/driver? Ollama will run on CPU (slow, use exaone3.5:2.4b)"
}

# ---- 1. install
Step "1. Ollama"
$exe = (Get-Command ollama -ErrorAction SilentlyContinue).Source
if (-not $exe) { $exe = Join-Path $env:LOCALAPPDATA "Programs\Ollama\ollama.exe" }
if (Test-Path $exe) {
    Ok "installed: $exe"
} else {
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        throw "winget missing: install Ollama by hand from https://ollama.com/download, then run this again"
    }
    winget install --id Ollama.Ollama -e --accept-source-agreements --accept-package-agreements
    $exe = Join-Path $env:LOCALAPPDATA "Programs\Ollama\ollama.exe"
    if (-not (Test-Path $exe)) { throw "Ollama did not install to ${exe}: install from https://ollama.com/download" }
    Ok "installed"
}

# ---- 2. listen on the LAN
Step "2. settings (user environment)"
[Environment]::SetEnvironmentVariable("OLLAMA_HOST", "0.0.0.0:$Port", "User")
[Environment]::SetEnvironmentVariable("OLLAMA_KEEP_ALIVE", "30m", "User")
$env:OLLAMA_HOST = "0.0.0.0:$Port"; $env:OLLAMA_KEEP_ALIVE = "30m"
Ok "OLLAMA_HOST=0.0.0.0:$Port, OLLAMA_KEEP_ALIVE=30m"

# ---- 3. firewall
Step "3. firewall"
$rule = "Ollama (HoloClassroom)"
if (-not $admin) {
    Warn "skipped (run as administrator). The laptop will not reach Ollama until this rule exists."
} elseif (Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue) {
    Ok "rule exists"
} else {
    New-NetFirewallRule -DisplayName $rule -Direction Inbound -Protocol TCP -LocalPort $Port `
        -Action Allow -Profile Private | Out-Null
    Ok "TCP $Port allowed on Private networks"
}
$prof = (Get-NetConnectionProfile | Select-Object -First 1).NetworkCategory
if ($prof -ne "Private" -and $prof -ne "DomainAuthenticated") {
    Warn "this network is '$prof': the rule only applies to Private networks."
    Warn "Settings > Network > (your network) > Private network, if this is your own LAN."
}

# ---- 4. restart so the new environment applies
Step "4. restart Ollama"
Get-Process "ollama*" -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 1
$app = Join-Path (Split-Path $exe) "ollama app.exe"
if (Test-Path $app) { Start-Process $app } else { Start-Process $exe "serve" -WindowStyle Hidden }
$up = $false
foreach ($i in 1..30) {
    try { Invoke-RestMethod "http://127.0.0.1:$Port/api/version" -TimeoutSec 2 | Out-Null; $up = $true; break }
    catch { Start-Sleep 1 }
}
if (-not $up) { throw "Ollama did not start: open 'Ollama' from the Start menu and run this again" }
$listen = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty LocalAddress -Unique
Ok "running, listening on: $($listen -join ', ')"
if ($listen -notcontains "0.0.0.0" -and $listen -notcontains "::") {
    Warn "only on localhost: quit Ollama from the tray icon and start it again (it reads OLLAMA_HOST at start)"
}

# ---- 5. model
Step "5. model $Model (first time downloads several GB)"
& $exe pull $Model
if ($LASTEXITCODE -ne 0) { throw "pull failed" }
$t = Measure-Command {
    $body = @{ model = $Model; stream = $false; keep_alive = "30m"
               messages = @(@{ role = "user"; content = "한 문장으로 자기소개해줘" }) } | ConvertTo-Json -Depth 4
    $r = Invoke-RestMethod "http://127.0.0.1:$Port/api/chat" -Method Post -ContentType "application/json; charset=utf-8" `
        -Body ([Text.Encoding]::UTF8.GetBytes($body)) -TimeoutSec 300
}
Ok ("answer: " + $r.message.content.Trim())
Ok ("{0:N1}s including the first load" -f $t.TotalSeconds)
& $exe ps

# ---- 6. what to run on the laptop
Step "6. on the laptop"
$ips = Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.IPAddress -notlike "127.*" -and $_.IPAddress -notlike "169.254.*" -and $_.PrefixOrigin -ne "WellKnown" } |
    Select-Object -ExpandProperty IPAddress
$ip = $ips | Select-Object -First 1
Ok "this PC: $($ips -join ', ')"
Write-Host @"

   In Server\ on the laptop (same Wi-Fi/LAN):

     .venv\Scripts\python -m tools.check_llm --url http://${ip}:$Port --model $Model
     .venv\Scripts\python -m server.app --llm ollama:$Model --llm-url http://${ip}:$Port

"@
