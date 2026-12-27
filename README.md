# MyIDE

C#·C++ 솔루션과 Python·Go 폴더 프로젝트를 다루는 가벼운 Windows용 IDE입니다. .NET 10 WPF로 만들었고, 편집기는 AvalonEdit, C# 분석은 Roslyn을 사용합니다.

## 요구 사항

- Windows, .NET 10 SDK
- C# 빌드: .NET SDK (`dotnet`). .NET Framework v2.0·v3.5·v4.0·v4.8 프로젝트는 Visual Studio의 `msbuild`
- C++ 프로젝트(`.vcxproj`): Visual Studio의 C++ 빌드 도구
- .NET MAUI(Android): `maui-android` 워크로드와 Android SDK
- Python 프로젝트: Python 인터프리터
- Go 프로젝트: Go (디버깅에는 Delve `dlv`)
- WSL·SSH 실행 환경: WSL 배포판 또는 `ssh`로 접속할 수 있는 리눅스/macOS 컴퓨터 (그쪽에 Go나 Python 설치)
- Git 기능: `git`

## 빌드와 실행

```
cd src
dotnet build MyIDE.csproj
```

실행 인자로 솔루션 파일이나 폴더를 줄 수 있습니다. 폴더는 종류를 함께 적습니다.

```
MyIDE.exe D:\work\App.sln
MyIDE.exe D:\work\scripts Python
MyIDE.exe D:\work\service Go
```

## 배포판

`v0.1.231` 같은 태그를 올리면 GitHub Actions(`.github/workflows/release.yml`)가 빌드해 Release에 두 파일을 올립니다. 둘 다 .NET 런타임을 포함하므로 따로 설치할 것이 없습니다.

- `MyIDE-<버전>-win-x64.zip`: 압축을 풀고 `MyIDE.exe`를 실행합니다.
- `MyIDE-<버전>-win-x64.msix`: 설치 패키지입니다. 저장소에 서명 인증서(`MSIX_CERTIFICATE_PFX`, `MSIX_CERTIFICATE_PASSWORD` 시크릿)가 없으면 그 빌드에서 만든 자체 서명 인증서로 서명하고, 인증서(`.cer`)를 함께 올립니다. 이 경우 `.cer`을 "로컬 컴퓨터 → 신뢰할 수 있는 사용자"에 먼저 설치해야 msix를 설치할 수 있습니다.

## 업데이트

실행 직후 한 번, 그 뒤로는 하루에 한 번 GitHub의 최신 릴리스를 확인합니다. 더 새 버전이 있으면 제목 표시줄에 `(새 버전 0.1.160 있음)`처럼 표시합니다. "도움말 → 최신 버전 업데이트"를 누르면 zip을 내려받아 설치 폴더의 파일을 바꾸고 다시 실행합니다. MSIX로 설치한 경우에는 릴리스 페이지를 엽니다.

## 프로젝트 열기

- **솔루션 방식**: `.sln`을 열어 프로젝트와 파일을 솔루션 탐색기에 보여 줍니다. C#(`.csproj`)과 C++(`.vcxproj`) 프로젝트를 다룹니다.
- 읽을 수 없는 프로젝트는 Error List에 표시하고, 필요한 .NET SDK가 없어서라면 설치를 제안합니다.
- "파일 → 새 프로젝트"의 탭에서 닷넷·C++ 프로젝트(솔루션 기반)와 파이썬·Go 프로젝트(폴더 기반)를 만들 수 있습니다.
- **폴더 방식**: 디렉터리를 Python 또는 Go 프로젝트로 엽니다. `.gitignore`에 걸리는 파일은 숨깁니다.
- 이미 열린 상태에서 다른 것을 열면 새 창으로 열지 묻습니다.
- 창 위치는 프로젝트별로 기억하고, "파일 → 종료"로 모든 창을 닫으면 다음 실행 때 각 창을 복원합니다.

## 솔루션 탐색기

- 파일 이름으로 걸러 보는 검색 상자
- Git 상태 표시, F8로 변경된 파일 사이 이동
- 필터: 변경된 파일만, 열린 파일만, unloaded 프로젝트 제외(솔루션일 때)
- 프로젝트 Unload / Reload (Visual Studio의 `.suo` 설정을 처음 한 번 가져옴)
- C++ 프로젝트는 필터(`.vcxproj.filters`)와 External Dependencies를 표시
- C# 프로젝트는 Dependencies 아래에 참조한 프로젝트와 NuGet 패키지(Packages, `<PackageReference>`의 이름과 버전)를 표시
- 프로젝트 우클릭: 속성 창(디버그 페이지 포함), Restore NuGet Packages, Copy Full Path
- 실행 프로젝트와 라이브러리 프로젝트를 구분하는 아이콘, `go.mod`가 있는 디렉터리 표시
- Startup Project는 굵게 표시하고, 프로젝트 우클릭 메뉴의 "Set as Startup Project"로 지정
- 편집 중인 파일을 탐색기에서 따라가 선택 (Track Active Item)
- 제목 표시줄 우클릭으로 왼쪽·오른쪽 도킹 또는 별도 창 분리

## 편집기

- C#, C++, Python, Go 구문 강조와 C# 자동 완성
- 줄·열 등을 보여 주는 상태 표시줄
- 탭 분리(Float), 탭별 HEX 덤프 보기
- 찾기(Ctrl+F), 파일에서 찾기·바꾸기(Ctrl+Shift+F), F3로 다음 찾기
- **F12 정의로 이동**: C#은 의미 분석, C++·Python·Go는 이름 기준. 문서 주석의 `<see cref="…"/>`는 다른 색으로 표시하고, `cref` 값에서도 F12가 동작
- **마우스를 올리면 정보 표시(C#)**: 이름 위에 0.5초 머무르면 메서드 원형, 상수·enum 멤버의 값, 변수의 타입과 선언 위에 적힌 주석을 풍선 도움말로 표시
- **Shift+F12 참조 찾기**: C#은 같은 이름의 다른 멤버를 구분, Python과 Go는 이름 기준
- **참조 수 표시 (C#)**: 타입·메서드·생성자·속성 선언 위에 `N references`를 표시합니다. 클릭하면 참조 목록 팝업이 뜨고, "Dock Popup" 버튼으로 별도 창으로 유지할 수 있습니다. 계산은 백그라운드에서 하고 결과는 파일 해시와 함께 보관해 재사용합니다.

## 빌드

- Build / Rebuild / Clean / Publish (솔루션 또는 프로젝트 단위)
- 프로젝트별 병렬 빌드 (CPU 코어 수만큼), 진행 상황은 "빌드 출력 (12/24)"처럼 탭에 표시
- 바뀌지 않은 프로젝트는 건너뜀 (Rebuild는 전부 다시 빌드)
- Unloaded 프로젝트는 솔루션 빌드에서 제외
- 빌드 전에 편집 중인 파일을 저장
- Startup Project에 필요 없는 프로젝트의 빌드 오류는 실행을 막지 않음
- Ctrl+Shift+Q: 솔루션 빌드 / Go 프로젝트는 `go build` / Python 프로젝트는 지정된 인터프리터로 문법 검사

### Error List

- 오류·경고·실패한 프로젝트를 필터링, 탭에 `Error List (E: 3, W: 10)` 표시
- 열 제목이 있고 열 너비를 조절할 수 있음
- 여러 프로젝트에서 나온 같은 오류는 한 줄로 합침
- 더블 클릭 또는 Enter로 해당 위치 열기, 다중 선택 후 복사
- "해결" 버튼: `NETSDK1112`·`NETSDK1064`는 `dotnet restore`, `NETSDK1147`은 `dotnet workload restore`, `XA5300`은 Android SDK 설치. .NET SDK가 없을 때는 SDK 설치를 제안

## 실행과 디버그

| 대상 | Ctrl+F5 | F5 |
| --- | --- | --- |
| C# 솔루션 | Startup Project를 빌드 후 실행 | 디버그: .NET은 netcoredbg, .NET Framework는 내장 디버거(FxDebug) |
| C++ 프로젝트 | 빌드 후 실행 | FxDebug의 네이티브 디버거(dbgeng)로 디버그 |
| .NET MAUI (Android) | 고른 에뮬레이터나 기기에 설치 후 실행 | Mono 런타임(.NET 8~10)에 붙어 디버그 |
| Python 프로젝트 | Run/Debug Configuration으로 실행 | 디버그 |
| Go 프로젝트 | `go build` 후 실행 | Delve로 디버그 |

### 디버거

- F5로 디버그한 콘솔 프로그램(C++, .NET Framework)이 끝나면 콘솔 창이 종료 코드를 보여 주고 ENTER를 기다립니다. 디버그를 중지하면 창도 닫힙니다.
- 중단점(F9), 단계 실행(F10, F11, Shift+F11), 호출 스택, 멈춘 줄의 화살표. 멈추면 MyIDE 창이 앞으로 나옵니다.
- **Variables**: "+"로 멤버를 펼쳐 보는 트리. F2 또는 더블 클릭으로 값을 바꿀 수 있습니다(디버거에 따라 바꿀 수 있는 형식이 다르고, MAUI 디버거에서는 바꿀 수 없습니다).
- **Watch**: 식을 등록해 값을 봅니다. 편집기에서 Shift+F9로 추가하고, 목록은 프로젝트별로 저장합니다.
- **Breakpoints** 창(Ctrl+Alt+B). 조건부 중단점은 Python과 Go에서 지원합니다.
- 처리되지 않은 예외로 멈추면 예외 형식과 메시지를 상태 표시줄에 보여 줍니다.
- C# 디버깅에 쓰는 netcoredbg가 없으면 물어본 뒤 GitHub에서 내려받아 `%LOCALAPPDATA%\MyIDE\netcoredbg`에 설치합니다. 디버그 중 프로그램의 표준 출력은 "빌드 출력"에 표시됩니다.
- IIS Express처럼 .NET 프로그램이 아닌 호스트를 실행하도록 설정한 경우에는 호스트를 시작한 뒤 .NET 런타임을 올린 프로세스에 붙습니다.
- .NET Framework 프로그램과 C++ 프로그램은 MyIDE에 포함된 FxDebug(`fxdebug` 폴더)로 디버그합니다. .NET Framework는 런타임의 ICorDebug 인터페이스를, C++는 dbgeng를 직접 사용합니다. 64비트와 32비트 프로그램을 지원합니다.
- 실행 가능한 프로젝트가 없는 솔루션은 Startup Project를 고르고, 실행할 프로그램·인자·작업 디렉터리·환경 변수를 프로젝트 속성의 디버그 페이지에서 지정합니다.
- MAUI 프로젝트가 Startup Project이면 툴바에 에뮬레이터와 연결된 기기 목록이 나옵니다.

### Python·Go: Run/Debug Configuration과 실행 환경

- **Run/Debug Configuration**: 대상(파일 또는 Go 패키지), 인자, 작업 디렉터리, 환경 변수를 지정합니다. Python은 인터프리터를, Go는 "Go tool arguments"(빌드 인자)를 함께 지정합니다.
- **실행 환경**: 툴바의 "실행 환경"에서 프로그램을 어디에서 실행할지 고릅니다. "+"로 추가하고, 이름을 눌러 선택·편집·삭제합니다. 설정은 `.myide\environments.json`에 저장합니다.

| 타입 | 입력 항목 | 실행 | 디버그 |
| --- | --- | --- | --- |
| This computer | Go 실행 파일 또는 Python 인터프리터 | 지원 | 지원 |
| WSL | Distribution, WSL 안의 실행 파일 경로 | 지원 | 지원 (Go는 WSL 안에 Delve 필요) |
| SSH | Host, Port, User, Key file, Remote directory, 원격 실행 파일 경로 | 지원 | 미지원 |

- 실행 환경이 없으면 This computer로 동작합니다. 실행 파일을 비워 두면 그 환경의 PATH에서 찾습니다.
- WSL에서는 선택한 배포판의 PATH에서 go(또는 python)를 찾아 "▾" 목록으로 보여 줍니다. Delve가 없으면 F5를 누를 때 뜨는 창의 "설치" 버튼으로 `go install github.com/go-delve/delve/cmd/dlv@latest`를 그 배포판에서 실행할 수 있습니다.
- WSL로 실행할 때, 인자 중 Windows에 실제로 있는 절대 경로는 `/mnt/c/...` 형식으로 바꿔 넘깁니다(`C:\temp` → `/mnt/c/temp`). 작업 디렉터리도 같은 방식으로 바꿉니다.
- SSH로 실행할 때는 프로젝트를 `tar`와 `ssh`로 Remote directory에 복사한 뒤 거기에서 실행합니다(`.git`, `.myide` 제외).
- 인자는 Windows, WSL, SSH용을 따로 적을 수 있습니다. WSL 것이 비어 있으면 SSH 것을, SSH 것이 비어 있으면 WSL 것을 쓰고, 둘 다 비어 있으면 Windows 것을 씁니다.
- This computer에 Go가 없으면 실행 환경 창의 "▾" 목록에서 최신 버전을 내려받아 원하는 디렉터리에 설치할 수 있습니다.
- 빌드(Ctrl+Shift+Q)와 Python 문법 검사는 실행 환경과 관계없이 이 컴퓨터의 도구로 합니다.

## Git

- Git Changes 창: Stage / Unstage / Undo, 커밋과 Push·Sync, 다중 선택
- 변경 내용 비교(diff), F11로 diff 전체 화면
- 파일과 저장소의 커밋 이력, Squash, 특정 커밋까지 Push
- `.gitignore`에 추가
- "도구 → file-diff": 임의의 두 파일 비교

## 확장

편집기 명령을 .NET DLL로 추가할 수 있습니다.

- `MyIDE.exe` 옆의 `MyIDE.Extensibility.dll`을 참조하는 클래스 라이브러리를 만들고, `IExtension`을 구현한 public 클래스의 `Initialize`에서 `host.AddCommand(이름, 키, 동작)`으로 명령을 등록합니다.
- 키는 `"Ctrl+Shift+H"`처럼 한 번 누르는 것과 `"Ctrl+M, 3"`처럼 차례로 두 번 누르는 것을 쓸 수 있습니다.
- 빌드한 DLL을 `%LOCALAPPDATA%\MyIDE\extensions\<이름>\<이름>.dll`에 두면 MyIDE가 시작할 때 로드합니다. 실행 중에는 "도구 > 확장 > 확장 다시 로드"로 다시 읽습니다.
- "도구 > 확장 > 확장 관리…"에서 설치된 확장의 이름·버전·경로를 보고, "추가…"로 DLL을 골라 설치하거나 "삭제"로 지웁니다. 이름을 누르면 설치된 폴더가 열립니다.
- 등록된 명령은 "도구 > 확장"에 키와 함께 나옵니다.

```csharp
public sealed class MyExtension : IExtension
{
    public void Initialize(IExtensionHost host) =>
        host.AddCommand("Upper", "Ctrl+M, U", editor => editor.ReplaceSelection(editor.SelectedText.ToUpperInvariant()));
}
```

클래스에 `[ExtensionFiles("txt", "md")]`를 붙이면 그 확장자의 파일을 편집할 때만 명령이 활성화되고 키가 동작합니다. `"*"`이거나 붙이지 않으면 모든 파일에서 동작합니다.

확장은 MyIDE와 같은 권한으로 실행되는 코드이므로, 믿을 수 있는 DLL만 확장 폴더에 두세요.

## 설정

"도구 → 설정"에서 언어별(C#, C/C++, JSON, Python, Go, Plain Text) 탭 크기·공백 삽입·Word wrap("편집" 탭), 글꼴과 색, 마지막 프로젝트 자동 열기, MSBuild 서버 사용 여부, Windows 시작 시 실행(Run at startup) 등을 바꿉니다. "보기"에서 다크 테마를 켜고 끕니다.

프로젝트별 상태는 프로젝트 디렉터리의 `.myide` 폴더에, 프로그램 전체 설정은 `%LOCALAPPDATA%\MyIDE`에 저장합니다.

## 단축키

| 키 | 동작 |
| --- | --- |
| Ctrl+O | 솔루션 열기 |
| Ctrl+S | 저장 |
| Ctrl+F4 | 편집 탭 닫기 |
| Ctrl+F / Ctrl+Shift+F | 찾기 / 파일에서 찾기 |
| F3 / Shift+F3 | 다음 / 이전 찾기 |
| F12 / Shift+F12 | 정의로 이동 / 참조 찾기 |
| F5 / Ctrl+F5 | 디버그 / 실행 |
| Shift+F5, F10, F11, Shift+F11 | 디버그 중지, 단계 실행 |
| F9 / Shift+F9 | 중단점 켜고 끄기 / Watch에 추가 |
| Ctrl+Alt+B | Breakpoints 창 |
| F2 | (Variables·Watch) 값 바꾸기 |
| Ctrl+Shift+Q | 빌드 (Python은 문법 검사) |
| F8 | 다음 Git 변경 파일 |
| F11 | diff 전체 화면 |
