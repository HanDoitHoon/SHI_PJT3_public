# HoloClassroom: run once per PC after cloning (CONTRIBUTING.md 0장).
#     powershell -ExecutionPolicy Bypass -File Tools\setup_git.ps1
#
#  1. Unity scene/prefab merge tool (UnityYAMLMerge) for the merge=unityyamlmerge lines in .gitattributes
#  2. commit check: .githooks/pre-commit (blocks the font, the signing key, DBs, secrets, missing .meta)
#  3. tells you if the Unity version the project needs is not installed
$ErrorActionPreference = "Stop"
$root = (git rev-parse --show-toplevel).Trim()
Set-Location $root
function Ok($t)   { Write-Host "  OK  $t" -ForegroundColor Green }
function Warn($t) { Write-Host "  !!  $t" -ForegroundColor Yellow }

$version = ((Get-Content ProjectSettings\ProjectVersion.txt | Select-String "m_EditorVersion:") -split ":\s*")[1].Trim()
Write-Host "HoloClassroom git setup (Unity $version)`n"

# ---- 1. UnityYAMLMerge
$candidates = @(
    "C:\Program Files\Unity\Hub\Editor\$version\Editor\Data\Tools\UnityYAMLMerge.exe",
    "D:\Program Files\Unity\Hub\Editor\$version\Editor\Data\Tools\UnityYAMLMerge.exe"
)
$hubPath = Join-Path $env:APPDATA "UnityHub\secondaryInstallPath.json"
if (Test-Path $hubPath) {
    $custom = (Get-Content $hubPath -Raw).Trim('"', ' ', "`r", "`n")
    if ($custom) { $candidates += Join-Path $custom "$version\Editor\Data\Tools\UnityYAMLMerge.exe" }
}
$yaml = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($yaml) {
    $p = $yaml -replace '\\', '/'
    git config merge.unityyamlmerge.name "Unity SmartMerge"
    git config merge.unityyamlmerge.driver "'$p' merge -h -p --force %O %B %A %A"
    git config merge.unityyamlmerge.recursive binary
    Ok "Unity 씬/프리팹 병합 도구: $yaml"
} else {
    Warn "Unity $version 이 설치돼 있지 않음: Unity Hub > Installs > Install Editor > $version"
    Warn "설치 후 이 스크립트를 다시 실행 (씬 병합 도구 연결)"
}

# ---- 2. commit check
git config core.hooksPath .githooks
Ok "커밋 검사 켬 (.githooks/pre-commit)"

# ---- 3. sensible defaults for this repo
git config pull.rebase false          # merge, not rebase: rebasing Unity scenes replays every conflict
git config core.longpaths true        # MRTK/Library paths go past 260 characters
Ok "pull = merge, 긴 경로 허용"

$name = git config user.name
if (-not $name) { Warn "git 이름이 없음: git config --global user.name ""이름""" } else { Ok "커밋 작성자: $name" }
Write-Host "`n규칙: CONTRIBUTING.md"
