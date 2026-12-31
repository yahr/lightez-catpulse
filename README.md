# CatPulse

CPU 사용량에 맞춰 달리는 고양이가 Windows 작업표시줄에 삽니다. 바쁠수록 빨리 달려요.

![CatPulse 패널](screenshot.png)

## 기능

- 작업표시줄: CPU, 메모리, 온도, 배터리 남은 시간
- 패널(고양이 클릭): 바쁜 앱, C 드라이브, SSD 상태, 배터리 수명, 인터넷 속도, 재시작 필요 여부

배터리 남은 시간은 Windows의 예상치입니다. 계산 전이거나 충전 중이면 잔량(%)을 보여줍니다.

## 바로 쓰기

1. [CatPulse.exe 내려받기](https://github.com/yahr/lightez-catpulse/releases/latest/download/CatPulse.exe)
2. 계속 둘 폴더로 옮긴 뒤 더블클릭합니다.
3. 컴퓨터를 켤 때마다 실행하려면 고양이를 오른쪽 클릭해 "Windows 시작 시 실행"을 켭니다.

64비트 Windows에서 동작하며, Windows 11에서 확인했습니다.

### Windows가 실행을 막을 때

이 파일에는 코드 서명이 없어서, 스마트 앱 컨트롤(Smart App Control)이 켜진 PC에서는 실행이 막힐 수 있습니다. 앱 하나만 예외로 허용하는 방법은 없습니다. 쓰려면 Windows 보안 > 앱 및 브라우저 컨트롤 > 스마트 앱 컨트롤 설정에서 기능을 꺼야 합니다.

끄면 CatPulse뿐 아니라 그 PC의 모든 앱에 대한 이 보호가 사라집니다. 끄기 전에 [Microsoft 안내](https://support.microsoft.com/en-us/windows/smart-app-control-frequently-asked-questions-285ea03d-fa88-4d56-882e-6698afdb7003)를 읽고 직접 판단하세요. 회사나 학교 PC라면 관리자에게 먼저 물어보세요.

## 직접 빌드하기

Windows에 들어 있는 .NET Framework 컴파일러로 빌드하므로 따로 설치할 것은 없습니다. 직접 빌드한 파일도 서명이 없으므로 위와 같이 막힐 수 있습니다.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

`install.ps1`은 `%LOCALAPPDATA%\Programs\CatPulse`에 복사하고, Windows 시작 시 자동 실행을 등록한 뒤 바로 켭니다.

## 제거

고양이를 오른쪽 클릭해 "Windows 시작 시 실행"을 끄고 "종료"를 누른 다음, CatPulse.exe를 둔 폴더에서 파일을 지우세요.

## 라이선스

[MIT](LICENSE)
