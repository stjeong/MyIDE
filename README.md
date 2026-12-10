# MyIDE

C# 솔루션과 Python·Go 폴더 프로젝트를 다루는 가벼운 Windows용 IDE입니다. .NET 10 WPF로 만들었고, 편집기는 AvalonEdit, C# 분석은 Roslyn을 사용합니다.

## 요구 사항

- Windows, .NET 10 SDK
- C# 빌드: .NET SDK (`dotnet`). .NET Framework v2.0·v3.5·v4.0·v4.8 프로젝트는 Visual Studio의 `msbuild`
- Python 프로젝트: Python 인터프리터
- Go 프로젝트: Go (디버깅에는 Delve `dlv`)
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

`v0.1.155` 같은 태그를 올리면 GitHub Actions(`.github/workflows/release.yml`)가 빌드해 Release에 두 파일을 올립니다. 둘 다 .NET 런타임을 포함하므로 따로 설치할 것이 없습니다.

- `MyIDE-<버전>-win-x64.zip`: 압축을 풀고 `MyIDE.exe`를 실행합니다.
- `MyIDE-<버전>-win-x64.msix`: 설치 패키지입니다. 저장소에 서명 인증서(`MSIX_CERTIFICATE_PFX`, `MSIX_CERTIFICATE_PASSWORD` 시크릿)가 없으면 그 빌드에서 만든 자체 서명 인증서로 서명하고, 인증서(`.cer`)를 함께 올립니다. 이 경우 `.cer`을 "로컬 컴퓨터 → 신뢰할 수 있는 사용자"에 먼저 설치해야 msix를 설치할 수 있습니다.

## 업데이트

실행 직후 한 번, 그 뒤로는 하루에 한 번 GitHub의 최신 릴리스를 확인합니다. 더 새 버전이 있으면 제목 표시줄에 `(새 버전 0.1.160 있음)`처럼 표시합니다. "도움말 → 최신 버전 업데이트"를 누르면 zip을 내려받아 설치 폴더의 파일을 바꾸고 다시 실행합니다. MSIX로 설치한 경우에는 릴리스 페이지를 엽니다.

## 프로젝트 열기

- **솔루션 방식**: `.sln`을 열어 프로젝트와 파일을 솔루션 탐색기에 보여 줍니다.
- **폴더 방식**: 디렉터리를 Python 또는 Go 프로젝트로 엽니다. `.gitignore`에 걸리는 파일은 숨깁니다.
- 이미 열린 상태에서 다른 것을 열면 새 창으로 열지 묻습니다.
- 창 위치는 프로젝트별로 기억하고, "파일 → 종료"로 모든 창을 닫으면 다음 실행 때 각 창을 복원합니다.

## 솔루션 탐색기

- 파일 이름으로 걸러 보는 검색 상자
- Git 상태 표시, F8로 변경된 파일 사이 이동
- 프로젝트 Unload / Reload (Visual Studio의 `.suo` 설정을 처음 한 번 가져옴)
- 실행 프로젝트와 라이브러리 프로젝트를 구분하는 아이콘, `go.mod`가 있는 디렉터리 표시
- Startup Project는 굵게 표시하고, 프로젝트 우클릭 메뉴의 "Set as Startup Project"로 지정
- 편집 중인 파일을 탐색기에서 따라가 선택 (Track Active Item)
- 제목 표시줄 우클릭으로 왼쪽·오른쪽 도킹 또는 별도 창 분리

## 편집기

- C#, Python, Go 구문 강조와 C# 자동 완성
- 탭 분리(Float), 탭별 HEX 덤프 보기
- 찾기(Ctrl+F), 파일에서 찾기·바꾸기(Ctrl+Shift+F), F3로 다음 찾기
- **F12 정의로 이동**: C#은 의미 분석, Python과 Go는 이름 기준
- **Shift+F12 참조 찾기**: C#은 같은 이름의 다른 멤버를 구분, Python과 Go는 이름 기준
- **참조 수 표시 (C#)**: 타입·메서드·생성자·속성 선언 위에 `N references`를 표시합니다. 클릭하면 참조 목록 팝업이 뜨고, "Dock Popup" 버튼으로 별도 창으로 유지할 수 있습니다. 계산은 백그라운드에서 하고 결과는 파일 해시와 함께 보관해 재사용합니다.

## 빌드

- Build / Rebuild / Clean / Publish (솔루션 또는 프로젝트 단위)
- 프로젝트별 병렬 빌드 (CPU 코어 수만큼), 진행 상황은 "빌드 출력 (12/24)"처럼 탭에 표시
- 바뀌지 않은 프로젝트는 건너뜀 (Rebuild는 전부 다시 빌드)
- Unloaded 프로젝트는 솔루션 빌드에서 제외
- Ctrl+Shift+Q: 솔루션 빌드 / Go 프로젝트는 `go build` / Python 프로젝트는 지정된 인터프리터로 문법 검사

### Error List

- 오류·경고·실패한 프로젝트를 필터링, 탭에 `Error List (E: 3, W: 10)` 표시
- 여러 프로젝트에서 나온 같은 오류는 한 줄로 합침
- 더블 클릭 또는 Enter로 해당 위치 열기, 다중 선택 후 복사
- `NETSDK1112`, `NETSDK1064` 오류에는 `dotnet restore`를 실행하는 "해결" 버튼 제공

## 실행과 디버그

| 대상 | Ctrl+F5 | F5 |
| --- | --- | --- |
| C# 솔루션 | Startup Project를 빌드 후 실행 | 디버그: .NET은 netcoredbg, .NET Framework는 내장 디버거(FxDebug) |
| Python 프로젝트 | Run/Debug Configuration으로 실행 | 디버그 (중단점, 단계 실행, 호출 스택) |
| Go 프로젝트 | `go build` 후 실행 | Delve로 디버그 |

- Run/Debug Configuration에서 인터프리터(또는 Go 실행 파일), 대상, 인자, 작업 디렉터리, 환경 변수를 지정합니다. Go는 "Go tool arguments"로 빌드 인자를 따로 줄 수 있습니다.
- C# 디버깅에 쓰는 netcoredbg가 없으면 물어본 뒤 GitHub에서 내려받아 `%LOCALAPPDATA%\MyIDE\netcoredbg`에 설치합니다. 디버그 중 프로그램의 표준 출력은 "빌드 출력"에 표시됩니다.
- .NET Framework 프로그램은 MyIDE에 포함된 FxDebug(`fxdebug` 폴더, 런타임의 ICorDebug 인터페이스를 직접 사용)로 디버그합니다. 64비트와 32비트 프로그램, Windows PDB와 portable PDB를 지원합니다. 조건부 중단점, 변수 펼쳐 보기, 식 계산은 아직 없습니다.
- Go가 설치돼 있지 않으면 대화상자에서 최신 버전을 내려받아 원하는 디렉터리에 설치할 수 있습니다.
- 실행 가능한 프로젝트가 없는 솔루션은 Startup Project를 고르고, 실행할 프로그램·인자·작업 디렉터리·환경 변수를 "디버그 설정"으로 지정합니다.

## Git

- Git Changes 창: Stage / Unstage / Undo, 커밋과 Push·Sync, 다중 선택
- 변경 내용 비교(diff), F11로 diff 전체 화면
- 파일과 저장소의 커밋 이력, Squash, 특정 커밋까지 Push
- `.gitignore`에 추가
- "도구 → file-diff": 임의의 두 파일 비교

## 설정

"도구 → 설정"에서 탭 크기, 글꼴과 색, 마지막 프로젝트 자동 열기, MSBuild 서버 사용 여부 등을 바꿉니다. "보기"에서 다크 테마를 켜고 끕니다.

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
| Ctrl+Shift+Q | 빌드 (Python은 문법 검사) |
| F8 | 다음 Git 변경 파일 |
| F11 | diff 전체 화면 |
