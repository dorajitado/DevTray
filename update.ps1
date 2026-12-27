# 새 버전을 빌드한 뒤 실행 중인 DevTray를 끄고 교체해서 다시 켠다.
# DevTray에서 켠 서버는 계속 실행되며, 저장하지 않은 환경 변수 변경은 사라진다.
param([string]$Target = "$PSScriptRoot\publish", [switch]$NoStart)
$ErrorActionPreference = 'Stop'
$stage = Join-Path $PSScriptRoot 'obj\stage'
& "$env:ProgramFiles\dotnet\dotnet.exe" publish "$PSScriptRoot\src\DevTray" -c Release -o $stage -v q --nologo
if ($LASTEXITCODE) { throw '빌드에 실패해 교체하지 않았습니다.' }

$exe = Join-Path $Target 'DevTray.exe'
$running = @(Get-Process DevTray -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
if ($running) { $running | Stop-Process -Force; $running | Wait-Process -Timeout 10 }
New-Item -ItemType Directory -Force $Target | Out-Null
# 앱이 끝난 직후에는 파일 잠금이 잠시 남을 수 있어 다시 시도한다.
for ($try = 1; ; $try++) {
    try { Copy-Item "$stage\*" $Target -Recurse -Force; break }
    catch [System.IO.IOException] { if ($try -ge 20) { throw }; Start-Sleep -Milliseconds 500 }
}
foreach ($f in Get-ChildItem $stage -File) {
    if ((Get-FileHash $f.FullName).Hash -ne (Get-FileHash (Join-Path $Target $f.Name)).Hash) { throw "$($f.Name) 파일이 교체되지 않았습니다." }
}
if (-not $NoStart) { Start-Process $exe }
Write-Host 'DevTray를 새 버전으로 교체했습니다.'
