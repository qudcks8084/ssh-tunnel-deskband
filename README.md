# SSH Tunnel Deskband

Windows 11 작업 표시줄에서 OpenSSH 터널의 연결 상태를 확인하고 연결하거나 해제하는 데스크톱 앱입니다. 연결이 끊기면 앱이 재시도하고, 사용자가 연결을 해제하거나 앱을 종료하면 재시도도 끝납니다.

## 기술 구성

- **C# / .NET 10 / WPF(XAML)**로 화면과 세션 관리 로직을 구현합니다.
- **[Deskband11Lib.Wpf 1.6.1](https://www.nuget.org/packages/Deskband11Lib.Wpf/1.6.1)**이 작업 표시줄에 상태 버튼을 배치합니다.
- **Windows OpenSSH**의 `ssh.exe`가 SSH 인증과 포트 포워딩을 담당합니다. 앱은 별칭의 유효 설정을 조회하고 SSH 프로세스의 시작, 종료, 재연결을 관리합니다.

## 저장소 구조

```text
.
├── TunnelDeskband.slnx
├── README.md
├── .gitignore
└── src/
    ├── TunnelDeskband/       # WPF 화면, 작업 표시줄 위젯, 앱 수명주기
    └── TunnelDeskband.Core/  # SSH 설정에서 프로필 탐색, 터널 프로세스 관리
```

## 실행 및 빌드

대상 환경은 **Windows 11 24H2(빌드 26100) 이상**입니다. 실행할 PC에 [Windows OpenSSH 클라이언트](https://learn.microsoft.com/windows-server/administration/openssh/openssh_install_firstuse)를 설치합니다. 소스에서 실행하거나 빌드하려면 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)도 필요합니다.

저장소 루트에서 PowerShell로 실행합니다.

```powershell
dotnet build TunnelDeskband.slnx -c Release
dotnet run --project .\src\TunnelDeskband\TunnelDeskband.csproj
```

실행할 PC에 .NET을 별도로 설치하지 않아도 되도록 런타임을 포함한 배포 폴더를 만들 수 있습니다.

```powershell
dotnet publish .\src\TunnelDeskband\TunnelDeskband.csproj -c Release -r win-x64 --self-contained true -o .\artifacts\win-x64
```

ARM64용은 명령의 `win-x64`를 모두 `win-arm64`로 바꿉니다. 배포할 때는 해당 출력 폴더 전체를 ZIP으로 묶고, 실행할 때는 압축을 모두 푼 뒤 `TunnelDeskband.exe`를 엽니다. GitHub에 배포본을 제공하려면 ZIP을 Releases에 첨부할 수 있습니다.

## SSH 설정

앱은 `%USERPROFILE%\.ssh\config`와 `Include`로 지정한 파일에서 명시적인 `Host` 별칭을 찾습니다. `ssh -G`로 유효 설정을 확인한 뒤, `LocalForward`, `RemoteForward`, `DynamicForward` 중 하나 이상이 적용되는 별칭을 보여줍니다.

```sshconfig
Host reports-vm
    HostName vm.example.com
    User ubuntu
    IdentityFile ~/.ssh/id_ed25519
    LocalForward 127.0.0.1:15432 127.0.0.1:5432
```

예시의 주소, 사용자, 키 경로를 실제 값으로 바꿉니다. 앱은 SSH를 비대화형으로 실행하므로 첫 연결 전에 서버 지문을 확인하고 호스트 키를 `known_hosts`에 등록해야 합니다. 암호가 설정된 키는 Windows `ssh-agent`에 등록합니다. `ProxyJump` 등 연결 옵션은 OpenSSH 설정 파일에 둘 수 있습니다. OpenSSH는 유효 설정을 조회할 때도 설정에 있는 `Match exec`를 실행할 수 있으므로 신뢰하는 설정 파일을 사용합니다. [OpenSSH 설정 매뉴얼](https://man.openbsd.org/ssh_config)

## 사용 방법

1. 작업 표시줄의 SSH 상태 버튼을 눌러 관리 창을 엽니다.
2. 별칭을 선택하고 **연결**을 누릅니다. 연결이 끊기면 앱이 간격을 늘려 재시도합니다.
3. **연결 해제**를 누르면 해당 세션과 재시도가 종료됩니다. SSH 설정을 변경했다면 **별칭 새로 고침**을 누릅니다.
4. **앱 종료**를 누르면 앱이 시작한 터널을 정리합니다. 앱을 다시 열면 연결할 별칭을 다시 선택합니다.

**실행 중**은 SSH 프로세스가 시작 대기 시간을 넘겨 유지된 상태를 뜻합니다. 원격 서비스의 응답 여부는 포워딩된 주소로 접속해 확인할 수 있습니다.

## 검증 상태

macOS에서 Windows x64와 ARM64 대상 빌드를 확인했습니다. 합성 SSH 설정과 모의 프로세스로 프로필 탐색, 재연결, 중복 실행 방지 및 종료 시 정리를 확인했습니다. Windows 11에서의 Explorer 작업 표시줄 연동과 실제 VM 포워딩은 실기기 검증이 남아 있습니다.
