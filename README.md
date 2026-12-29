# DevTray

개발 서버, 사용 중인 포트, GPU, 디스크 용량, 환경 변수를 관리하는 Windows 트레이 앱입니다. (C#, WPF, .NET 10)

## 실행과 개발

```powershell
powershell -ExecutionPolicy Bypass -File update.ps1   # 빌드 후 publish/DevTray.exe 교체, 재실행
dotnet publish src/DevTray -p:PublishProfile=portable   # dist/DevTray.exe (다른 PC용 단일 파일, .NET 포함)
dotnet run --project tests/DevTray.Tests           # 테스트
```

`v0.1.0` 같은 태그를 올리면 GitHub Actions가 exe를 빌드해 Releases에 올립니다. 설명은 `release/notes.md`에서 가져옵니다.

- `src/DevTray.Core`: 서버 실행과 로그, 포트 조회, 프로세스 종료, PATH 진단, 저장과 백업
- `src/DevTray`: 화면과 트레이 메뉴
- `tests/DevTray.Tests`: 외부 패키지가 없는 콘솔 테스트. 실제 환경 변수는 건드리지 않습니다.

## 알아둘 점

- 설정과 백업은 `%LOCALAPPDATA%\DevTray`에 저장됩니다. 백업에는 변경 전 값이 **암호화 없이** 들어갑니다.
- 시스템 변수를 저장하거나 복원할 때만 관리자 권한을 요청합니다.
- 바뀐 환경 변수는 새로 여는 프로그램부터 적용됩니다.
- TCP 수신 포트만 표시합니다. 네트워크 경로는 존재 여부를 확인하지 않습니다.
- Debug 빌드는 `DEVTRAY_TEST_REGISTRY`(HKCU 아래 키)를 지정하면 실제 환경 변수 대신 그 키를 씁니다. `DEVTRAY_DATA_DIR`로 데이터 폴더를 바꿀 수 있습니다.
- 서버 목록은 `servers.json`, 로그는 `logs` 폴더에 있습니다(데이터 폴더 기준). 로그는 서버를 시작할 때마다 새로 씁니다.
- 서버는 `cmd`로 실행하고, 중지할 때는 자식까지 강제 종료합니다. DevTray를 끝낸 뒤에도 켜 둔 서버는 다음 실행 때 다시 연결됩니다.
- 원격 리눅스 서버는 SSH.NET으로 접속합니다. 비밀번호는 `hosts.json`이 아니라 Windows 자격 증명 관리자(`DevTray/ssh/...`)에 저장하며, 저장을 끄면 메모리에만 둡니다. 처음 보는 서버는 지문을 확인받고, 지문이 바뀌면 접속하지 않습니다.
- 원격의 `명령 하나`는 systemd 사용자 서비스(`devtray-<id>`)로 실행하고 로그는 원격의 `~/.cache/devtray`에 씁니다. 연결이 끊겨도 계속 돌게 하려면 linger가 켜져 있어야 합니다.
- `명령 하나`로 켠 스크립트가 서버를 백그라운드로 띄우고 끝나도 계속 묶어 관리합니다. DevTray 밖에서 켠 원격 서버는 포트를 쓰는 프로세스의 폴더로 알아보고 로그 파일도 찾아 보여줍니다. 다른 계정(root, Docker)의 프로세스는 볼 수 없습니다.
- `용량`은 AI 모델, Python 가상환경, node_modules(잠금 파일이 있을 때만), Unity Library, 패키지 캐시 중 50MB가 넘는 것을 찾습니다. 고른 것만 휴지통으로 보내고, Ollama 모델은 `ollama rm`으로 바로 지웁니다. 쓰고 있는 폴더는 건너뜁니다.
- `확인할 포트`는 서버가 켜졌는지 볼 때만 씁니다. 여러 개를 적으면 일부만 열렸을 때 따로 표시합니다.
- `로그 위치`는 한 줄에 하나씩 `이름 = 위치`로 적습니다. 절대 경로, 등록한 폴더 기준 경로, `*`가 든 이름(가장 최근 파일)을 쓸 수 있고, 원격에서는 `docker logs --tail 300 app` 같은 명령도 됩니다.
- `실행 계정`을 적으면 시작, 중지, 상태 확인을 `sudo -u 계정`으로 실행합니다. 로그는 그 계정을 비밀번호 없이 쓸 수 있을 때만 그 계정으로 읽습니다.
- sudo는 먼저 비밀번호 없이(`sudo -n`) 시도하고, 필요할 때만 표준 입력으로 비밀번호를 보냅니다.
- 원격 스크립트 테스트는 Git Bash와 흉내 낸 `sudo`, `systemctl`로 실행합니다. 실제 우분투에 SSH로 접속하는 시험은 GitHub Actions(`linux.yml`)에서 돌며, 통과해야 릴리스됩니다. `DevTray.Tests.exe only remote`로 일부만 돌릴 수 있습니다.
- NVIDIA는 NVML로, Intel과 AMD는 Windows 성능 카운터로 읽습니다. Intel과 AMD는 온도와 전력을 표시하지 않으며, 내장 GPU는 공유 메모리를 보여줍니다. 프로세스별 VRAM은 Windows 성능 카운터 값이라 합계가 전체 사용량과 조금 다를 수 있습니다.
- VRAM 알림을 끄고 GPU 탭을 보지 않으면 GPU 상태를 읽지 않습니다.
- 서버에 포트를 등록해 두면 DevTray 밖에서 켠 서버도 `실행 중 (밖에서 켬)`으로 표시합니다. 그 포트를 쓰는 프로세스의 현재 폴더나 명령줄이 등록한 폴더와 맞는지로 판단합니다.
- GPU 위젯은 독점 전체 화면 게임 위에는 나오지 않습니다. 클릭 통과를 켜면 GPU 탭이나 트레이 메뉴에서만 끌 수 있습니다.
