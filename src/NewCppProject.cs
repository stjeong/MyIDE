using System.IO;
using System.Text;

namespace MyIDE;

internal enum CppPlatform { Windows, Linux }

internal enum CppProjectKind { Console, WindowsApp, Service, Dll, Daemon, Shared }

// A C++ standard a new project can be given: what is shown, and what the project file says for it
// on Windows (<LanguageStandard>) and on Linux (<CppLanguageStandard>, which make hands to -std).
internal sealed record CppStandardChoice(string Label, string Windows, string Linux)
{
    public override string ToString() => Label;
}

// Makes a new C++ project for Visual Studio's build (a .vcxproj) with the least source a project
// of its kind needs, and a solution beside it.
internal static class NewCppProject
{
    public static readonly CppStandardChoice[] Standards =
    [
        new("C++14", "stdcpp14", "c++14"), new("C++17", "stdcpp17", "c++17"), new("C++20", "stdcpp20", "c++20"),
        new("C++23", "stdcpp23", "c++23"), new("최신 (latest)", "stdcpplatest", "c++2b")
    ];

    public static IReadOnlyList<(CppProjectKind Kind, string Label)> KindsOf(CppPlatform platform) => platform == CppPlatform.Windows
        ? [(CppProjectKind.Console, "Console App"), (CppProjectKind.WindowsApp, "Windows App"), (CppProjectKind.Service, "NT Service"),
            (CppProjectKind.Dll, "DLL")]
        : [(CppProjectKind.Console, "Console App"), (CppProjectKind.Daemon, "Daemon"), (CppProjectKind.Shared, "Shared")];

    // The toolset of the newest Visual Studio with the C++ tools; v143 when none is found.
    private static async Task<string> ToolsetAsync()
    {
        try
        {
            var build = await NativeProject.FindMsBuildAsync(null, CancellationToken.None);
            return build.Contains(@"\18\", StringComparison.Ordinal) ? "v145"
                : build.Contains(@"\2019\", StringComparison.Ordinal) ? "v142"
                : build.Contains(@"\2017\", StringComparison.Ordinal) ? "v141" : "v143";
        }
        catch (FileNotFoundException)
        {
            return "v143";
        }
    }

    // Gives the path of the solution made.
    public static async Task<string> CreateAsync(CppPlatform platform, CppProjectKind kind, CppStandardChoice standard, string name,
        string directory, bool withSolution = true)
    {
        name = name.Trim();
        if (name.Length == 0 || name is "." or ".." || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("유효한 프로젝트 이름을 입력하세요.");
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("프로젝트 폴더의 전체 경로를 입력하세요.");
        directory = Path.GetFullPath(directory);
        // With a solution: the solution file is in the folder chosen and the project in a folder
        // of its own name below it. Without one the project is in the folder chosen itself.
        var solution = Path.Combine(directory, name + ".sln");
        if (withSolution)
        {
            if (File.Exists(solution))
                throw new IOException($"같은 이름의 솔루션 파일이 이미 있습니다.\n{solution}");
            directory = Path.Combine(directory, name);
        }
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException(withSolution ? $"프로젝트를 만들 폴더가 비어 있지 않습니다.\n{directory}" : "새 폴더나 비어 있는 폴더를 선택하세요.");

        // What a name in the code can be: MY_LIB for "My-Lib".
        var symbol = new string([.. name.Select(letter => char.IsAsciiLetterOrDigit(letter) ? letter : '_')]);
        if (symbol.Length == 0 || char.IsDigit(symbol[0]))
            symbol = "_" + symbol;
        var files = platform == CppPlatform.Windows ? WindowsSources(kind, name, symbol) : LinuxSources(kind, name, symbol, standard);
        var toolset = platform == CppPlatform.Windows ? await ToolsetAsync()
            : File.Exists(Path.Combine(Environment.SystemDirectory, "wsl.exe")) ? "WSL2_1_0" : "Remote_GCC_1_0";
        var project = platform == CppPlatform.Windows
            ? WindowsProject(kind, name, symbol, standard, toolset, files)
            : LinuxProject(kind, name, standard, toolset, files);

        Directory.CreateDirectory(directory);
        var projectPath = Path.Combine(directory, name + ".vcxproj");
        var withMark = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await File.WriteAllTextAsync(projectPath, project.Replace("\n", "\r\n"), withMark);
        foreach (var (file, text) in files)
        {
            // A source for Linux has the line ends and the encoding of Linux; a Makefile must.
            var linux = platform == CppPlatform.Linux;
            await File.WriteAllTextAsync(Path.Combine(directory, file), linux ? text : text.Replace("\n", "\r\n"),
                linux ? new UTF8Encoding(false) : withMark);
        }
        // For a solution that is open: the project alone, which that solution is then given.
        if (!withSolution)
            return projectPath;
        ProjectSolution.Write(solution, projectPath);
        return solution;
    }

    private static bool IsHeader(string file) => file.EndsWith(".h", StringComparison.OrdinalIgnoreCase);

    private static bool IsSource(string file) => file.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase);

    private static string Items(List<(string File, string Text)> files)
    {
        var text = new StringBuilder();
        void Group(string item, Func<string, bool> belongs)
        {
            var names = files.Select(file => file.File).Where(belongs).ToList();
            if (names.Count == 0)
                return;
            text.Append("  <ItemGroup>\n");
            foreach (var file in names)
                text.Append($"    <{item} Include=\"{file}\" />\n");
            text.Append("  </ItemGroup>\n");
        }
        Group("ClCompile", IsSource);
        Group("ClInclude", IsHeader);
        Group("None", file => !IsSource(file) && !IsHeader(file));
        return text.ToString();
    }

    private static string WindowsProject(CppProjectKind kind, string name, string symbol, CppStandardChoice standard, string toolset,
        List<(string File, string Text)> files)
    {
        var library = kind == CppProjectKind.Dll;
        var type = library ? "DynamicLibrary" : "Application";
        var subsystem = kind == CppProjectKind.WindowsApp ? "Windows" : "Console";
        var role = kind == CppProjectKind.WindowsApp ? "_WINDOWS" : library ? $"{symbol.ToUpperInvariant()}_EXPORTS;_WINDOWS;_USRDLL" : "_CONSOLE";
        var text = new StringBuilder();
        text.Append("""
            <?xml version="1.0" encoding="utf-8"?>
            <Project DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemGroup Label="ProjectConfigurations">

            """);
        string[] platforms = ["x64", "Win32"];
        string[] configurations = ["Debug", "Release"];
        foreach (var configuration in configurations)
        {
            foreach (var platform in platforms)
                text.Append($"""
                        <ProjectConfiguration Include="{configuration}|{platform}">
                          <Configuration>{configuration}</Configuration>
                          <Platform>{platform}</Platform>
                        </ProjectConfiguration>

                    """);
        }
        text.Append($$"""
              </ItemGroup>
              <PropertyGroup Label="Globals">
                <VCProjectVersion>17.0</VCProjectVersion>
                <Keyword>Win32Proj</Keyword>
                <ProjectGuid>{{{Guid.NewGuid().ToString("D").ToUpperInvariant()}}}</ProjectGuid>
                <RootNamespace>{{symbol}}</RootNamespace>
                <WindowsTargetPlatformVersion>10.0</WindowsTargetPlatformVersion>
              </PropertyGroup>
              <Import Project="$(VCTargetsPath)\Microsoft.Cpp.Default.props" />

            """);
        foreach (var configuration in configurations)
        {
            var debug = configuration == "Debug";
            text.Append($"""
                  <PropertyGroup Condition="'$(Configuration)'=='{configuration}'" Label="Configuration">
                    <ConfigurationType>{type}</ConfigurationType>
                    <UseDebugLibraries>{(debug ? "true" : "false")}</UseDebugLibraries>
                    <PlatformToolset>{toolset}</PlatformToolset>
                    <CharacterSet>Unicode</CharacterSet>{(debug ? "" : "\n    <WholeProgramOptimization>true</WholeProgramOptimization>")}
                  </PropertyGroup>

                """);
        }
        text.Append("""
              <Import Project="$(VCTargetsPath)\Microsoft.Cpp.props" />
              <ImportGroup Label="ExtensionSettings" />
              <ImportGroup Label="Shared" />
              <ImportGroup Label="PropertySheets">
                <Import Project="$(UserRootDir)\Microsoft.Cpp.$(Platform).user.props" Condition="exists('$(UserRootDir)\Microsoft.Cpp.$(Platform).user.props')" Label="LocalAppDataPlatform" />
              </ImportGroup>
              <PropertyGroup Label="UserMacros" />

            """);
        foreach (var configuration in configurations)
        {
            var debug = configuration == "Debug";
            text.Append($"""
                  <ItemDefinitionGroup Condition="'$(Configuration)'=='{configuration}'">
                    <ClCompile>
                      <WarningLevel>Level3</WarningLevel>
                      <SDLCheck>true</SDLCheck>
                      <ConformanceMode>true</ConformanceMode>
                      <LanguageStandard>{standard.Windows}</LanguageStandard>
                      <PreprocessorDefinitions>{(debug ? "_DEBUG" : "NDEBUG")};{role};%(PreprocessorDefinitions)</PreprocessorDefinitions>{(debug ? "" : "\n      <FunctionLevelLinking>true</FunctionLevelLinking>\n      <IntrinsicFunctions>true</IntrinsicFunctions>")}
                    </ClCompile>
                    <Link>
                      <SubSystem>{subsystem}</SubSystem>
                      <GenerateDebugInformation>true</GenerateDebugInformation>{(debug ? "" : "\n      <EnableCOMDATFolding>true</EnableCOMDATFolding>\n      <OptimizeReferences>true</OptimizeReferences>")}
                    </Link>
                  </ItemDefinitionGroup>

                """);
        }
        text.Append(Items(files));
        text.Append("""
              <Import Project="$(VCTargetsPath)\Microsoft.Cpp.targets" />
              <ImportGroup Label="ExtensionTargets" />
            </Project>

            """);
        return text.ToString();
    }

    private static string LinuxProject(CppProjectKind kind, string name, CppStandardChoice standard, string toolset,
        List<(string File, string Text)> files)
    {
        var type = kind == CppProjectKind.Shared ? "DynamicLibrary" : "Application";
        var text = new StringBuilder();
        text.Append("""
            <?xml version="1.0" encoding="utf-8"?>
            <Project DefaultTargets="Build" ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemGroup Label="ProjectConfigurations">
                <ProjectConfiguration Include="Debug|x64">
                  <Configuration>Debug</Configuration>
                  <Platform>x64</Platform>
                </ProjectConfiguration>
                <ProjectConfiguration Include="Release|x64">
                  <Configuration>Release</Configuration>
                  <Platform>x64</Platform>
                </ProjectConfiguration>
              </ItemGroup>

            """);
        text.Append($$"""
              <PropertyGroup Label="Globals">
                <ProjectGuid>{{{Guid.NewGuid().ToString("D").ToUpperInvariant()}}}</ProjectGuid>
                <Keyword>Linux</Keyword>
                <RootNamespace>{{name}}</RootNamespace>
                <MinimumVisualStudioVersion>15.0</MinimumVisualStudioVersion>
                <ApplicationType>Linux</ApplicationType>
                <ApplicationTypeRevision>1.0</ApplicationTypeRevision>
                <TargetLinuxPlatform>Generic</TargetLinuxPlatform>
                <LinuxProjectType>{D51BCBC9-82E9-4017-911E-C93873C4EA2B}</LinuxProjectType>
              </PropertyGroup>
              <Import Project="$(VCTargetsPath)\Microsoft.Cpp.Default.props" />
              <PropertyGroup Condition="'$(Configuration)'=='Debug'" Label="Configuration">
                <UseDebugLibraries>true</UseDebugLibraries>
                <ConfigurationType>{{type}}</ConfigurationType>
                <PlatformToolset>{{toolset}}</PlatformToolset>
              </PropertyGroup>
              <PropertyGroup Condition="'$(Configuration)'=='Release'" Label="Configuration">
                <UseDebugLibraries>false</UseDebugLibraries>
                <ConfigurationType>{{type}}</ConfigurationType>
                <PlatformToolset>{{toolset}}</PlatformToolset>
              </PropertyGroup>
              <Import Project="$(VCTargetsPath)\Microsoft.Cpp.props" />
              <ImportGroup Label="ExtensionSettings" />
              <ImportGroup Label="Shared" />
              <ImportGroup Label="PropertySheets" />
              <PropertyGroup Label="UserMacros" />
              <ItemDefinitionGroup>
                <ClCompile>
                  <CppLanguageStandard>{{standard.Linux}}</CppLanguageStandard>
                </ClCompile>
              </ItemDefinitionGroup>

            """);
        text.Append(Items(files));
        text.Append("""
              <Import Project="$(VCTargetsPath)\Microsoft.Cpp.targets" />
              <ImportGroup Label="ExtensionTargets" />
            </Project>

            """);
        return text.ToString();
    }

    private static List<(string File, string Text)> WindowsSources(CppProjectKind kind, string name, string symbol)
    {
        switch (kind)
        {
            case CppProjectKind.WindowsApp:
                return [("main.cpp", $$"""
                    #include <windows.h>

                    static const wchar_t WindowClass[] = L"{{symbol}}Window";

                    static LRESULT CALLBACK WindowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
                    {
                        switch (message)
                        {
                        case WM_PAINT:
                        {
                            PAINTSTRUCT paint;
                            HDC dc = BeginPaint(window, &paint);
                            RECT area;
                            GetClientRect(window, &area);
                            DrawTextW(dc, L"Hello, Windows!", -1, &area, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
                            EndPaint(window, &paint);
                            return 0;
                        }
                        case WM_DESTROY:
                            PostQuitMessage(0);
                            return 0;
                        }
                        return DefWindowProcW(window, message, wParam, lParam);
                    }

                    int APIENTRY wWinMain(_In_ HINSTANCE instance, _In_opt_ HINSTANCE, _In_ LPWSTR, _In_ int show)
                    {
                        WNDCLASSEXW windowClass = { sizeof(windowClass) };
                        windowClass.style = CS_HREDRAW | CS_VREDRAW;
                        windowClass.lpfnWndProc = WindowProc;
                        windowClass.hInstance = instance;
                        windowClass.hCursor = LoadCursorW(nullptr, IDC_ARROW);
                        windowClass.hbrBackground = reinterpret_cast<HBRUSH>(COLOR_WINDOW + 1);
                        windowClass.lpszClassName = WindowClass;
                        if (!RegisterClassExW(&windowClass))
                            return 1;

                        HWND window = CreateWindowExW(0, WindowClass, L"{{name}}", WS_OVERLAPPEDWINDOW,
                            CW_USEDEFAULT, CW_USEDEFAULT, 800, 600, nullptr, nullptr, instance, nullptr);
                        if (!window)
                            return 1;
                        ShowWindow(window, show);
                        UpdateWindow(window);

                        MSG message;
                        while (GetMessageW(&message, nullptr, 0, 0) > 0)
                        {
                            TranslateMessage(&message);
                            DispatchMessageW(&message);
                        }
                        return static_cast<int>(message.wParam);
                    }

                    """)];
            case CppProjectKind.Service:
                return [("main.cpp", $$"""
                    // {{name}}: a Windows service.
                    //   {{name}}.exe install     registers the service (run as administrator)
                    //   {{name}}.exe uninstall   removes it
                    //   {{name}}.exe console     runs the work in the console, to debug it
                    #include <windows.h>
                    #include <cstdio>
                    #include <cwchar>

                    static wchar_t ServiceName[] = L"{{name}}";
                    static SERVICE_STATUS_HANDLE StatusHandle;
                    static SERVICE_STATUS Status;
                    static HANDLE StopEvent;

                    // What the service does until it is told to stop.
                    static void Run()
                    {
                        while (WaitForSingleObject(StopEvent, 1000) == WAIT_TIMEOUT)
                        {
                            // TODO: the work of the service.
                        }
                    }

                    static void Report(DWORD state, DWORD exitCode = NO_ERROR, DWORD waitHint = 0)
                    {
                        Status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
                        Status.dwCurrentState = state;
                        Status.dwWin32ExitCode = exitCode;
                        Status.dwWaitHint = waitHint;
                        Status.dwControlsAccepted = state == SERVICE_START_PENDING ? 0 : SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN;
                        SetServiceStatus(StatusHandle, &Status);
                    }

                    static DWORD WINAPI Control(DWORD control, DWORD, void*, void*)
                    {
                        if (control == SERVICE_CONTROL_STOP || control == SERVICE_CONTROL_SHUTDOWN)
                        {
                            Report(SERVICE_STOP_PENDING, NO_ERROR, 3000);
                            SetEvent(StopEvent);
                        }
                        return NO_ERROR;
                    }

                    static void WINAPI ServiceMain(DWORD, wchar_t**)
                    {
                        StatusHandle = RegisterServiceCtrlHandlerExW(ServiceName, Control, nullptr);
                        if (!StatusHandle)
                            return;
                        Report(SERVICE_START_PENDING, NO_ERROR, 3000);
                        StopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
                        if (!StopEvent)
                        {
                            Report(SERVICE_STOPPED, GetLastError());
                            return;
                        }
                        Report(SERVICE_RUNNING);
                        Run();
                        CloseHandle(StopEvent);
                        Report(SERVICE_STOPPED);
                    }

                    static int Install()
                    {
                        wchar_t path[MAX_PATH];
                        GetModuleFileNameW(nullptr, path, MAX_PATH);
                        SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CREATE_SERVICE);
                        if (!manager)
                        {
                            wprintf(L"OpenSCManager failed: %lu\n", GetLastError());
                            return 1;
                        }
                        SC_HANDLE service = CreateServiceW(manager, ServiceName, ServiceName, SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS,
                            SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL, path, nullptr, nullptr, nullptr, nullptr, nullptr);
                        if (!service)
                            wprintf(L"CreateService failed: %lu\n", GetLastError());
                        else
                            wprintf(L"%ls installed.\n", ServiceName);
                        if (service)
                            CloseServiceHandle(service);
                        CloseServiceHandle(manager);
                        return service ? 0 : 1;
                    }

                    static int Uninstall()
                    {
                        SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
                        SC_HANDLE service = manager ? OpenServiceW(manager, ServiceName, DELETE) : nullptr;
                        bool removed = service && DeleteService(service);
                        if (removed)
                            wprintf(L"%ls uninstalled.\n", ServiceName);
                        else
                            wprintf(L"Could not uninstall: %lu\n", GetLastError());
                        if (service)
                            CloseServiceHandle(service);
                        if (manager)
                            CloseServiceHandle(manager);
                        return removed ? 0 : 1;
                    }

                    static BOOL WINAPI ConsoleControl(DWORD)
                    {
                        SetEvent(StopEvent);
                        return TRUE;
                    }

                    int wmain(int argc, wchar_t** argv)
                    {
                        if (argc > 1 && wcscmp(argv[1], L"install") == 0)
                            return Install();
                        if (argc > 1 && wcscmp(argv[1], L"uninstall") == 0)
                            return Uninstall();
                        if (argc > 1 && wcscmp(argv[1], L"console") == 0)
                        {
                            StopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
                            SetConsoleCtrlHandler(ConsoleControl, TRUE);
                            wprintf(L"Running in the console. Ctrl+C stops.\n");
                            Run();
                            return 0;
                        }

                        SERVICE_TABLE_ENTRYW table[] = { { ServiceName, ServiceMain }, { nullptr, nullptr } };
                        if (!StartServiceCtrlDispatcherW(table))
                        {
                            // Not started by the service control manager.
                            wprintf(L"Usage: %ls install | uninstall | console\n", ServiceName);
                            return 1;
                        }
                        return 0;
                    }

                    """)];
            case CppProjectKind.Dll:
            {
                var macro = symbol.ToUpperInvariant();
                return
                [
                    ($"{name}.h", $$"""
                        #pragma once

                        // {{macro}}_EXPORTS is defined when the DLL itself is built: what it exports, others import.
                        #ifdef {{macro}}_EXPORTS
                        #define {{macro}}_API __declspec(dllexport)
                        #else
                        #define {{macro}}_API __declspec(dllimport)
                        #endif

                        extern "C" {{macro}}_API int {{symbol}}Add(int left, int right);

                        """),
                    ($"{name}.cpp", $$"""
                        #include "{{name}}.h"

                        int {{symbol}}Add(int left, int right)
                        {
                            return left + right;
                        }

                        """),
                    ("dllmain.cpp", """
                        #include <windows.h>

                        BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID reserved)
                        {
                            switch (reason)
                            {
                            case DLL_PROCESS_ATTACH:
                                DisableThreadLibraryCalls(module);
                                break;
                            case DLL_PROCESS_DETACH:
                                break;
                            }
                            return TRUE;
                        }

                        """)
                ];
            }
            default:
                return [("main.cpp", """
                    #include <iostream>

                    int main()
                    {
                        std::cout << "Hello, World!" << std::endl;
                        return 0;
                    }

                    """)];
        }
    }

    // With a Makefile, so the project is also built on Linux itself: make, make CONFIG=Release.
    private static List<(string File, string Text)> LinuxSources(CppProjectKind kind, string name, string symbol, CppStandardChoice standard)
    {
        var shared = kind == CppProjectKind.Shared;
        var target = shared ? $"lib{name}.so" : name;
        var makefile = $$"""
            # Builds {{target}}: make, make CONFIG=Release, make clean.
            CONFIG ?= Debug
            CXX ?= g++
            CXXFLAGS += -std={{standard.Linux}} -Wall -Wextra{{(shared ? " -fPIC" : "")}}
            ifeq ($(CONFIG),Release)
            CXXFLAGS += -O2 -DNDEBUG
            else
            CXXFLAGS += -g -O0
            endif

            OUT := bin/$(CONFIG)
            OBJ := obj/$(CONFIG)
            SOURCES := $(wildcard *.cpp)
            OBJECTS := $(SOURCES:%.cpp=$(OBJ)/%.o)
            TARGET := $(OUT)/{{target}}

            all: $(TARGET)

            $(TARGET): $(OBJECTS)
            	@mkdir -p $(OUT)
            	$(CXX) {{(shared ? "-shared " : "")}}$(LDFLAGS) -o $@ $^ $(LDLIBS)

            $(OBJ)/%.o: %.cpp
            	@mkdir -p $(OBJ)
            	$(CXX) $(CXXFLAGS) -MMD -MP -c $< -o $@

            clean:
            	rm -rf bin obj

            -include $(OBJECTS:.o=.d)
            .PHONY: all clean

            """;
        switch (kind)
        {
            case CppProjectKind.Daemon:
                return [("main.cpp", $$"""
                    // {{name}}: a daemon. Without arguments it leaves the terminal and works in the
                    // background, writing to the system log; with -f it stays in the foreground.
                    #include <csignal>
                    #include <cstdlib>
                    #include <cstring>
                    #include <fcntl.h>
                    #include <sys/stat.h>
                    #include <sys/types.h>
                    #include <syslog.h>
                    #include <unistd.h>

                    static volatile std::sig_atomic_t Stopping = 0;

                    static void HandleSignal(int)
                    {
                        Stopping = 1;
                    }

                    // The usual two forks: no terminal, no session to lead, nothing inherited.
                    static void Daemonize()
                    {
                        pid_t child = fork();
                        if (child < 0)
                            std::exit(EXIT_FAILURE);
                        if (child > 0)
                            std::exit(EXIT_SUCCESS);
                        if (setsid() < 0)
                            std::exit(EXIT_FAILURE);
                        child = fork();
                        if (child < 0)
                            std::exit(EXIT_FAILURE);
                        if (child > 0)
                            std::exit(EXIT_SUCCESS);

                        umask(0);
                        if (chdir("/") != 0)
                            std::exit(EXIT_FAILURE);
                        int null = open("/dev/null", O_RDWR);
                        if (null >= 0)
                        {
                            dup2(null, STDIN_FILENO);
                            dup2(null, STDOUT_FILENO);
                            dup2(null, STDERR_FILENO);
                            if (null > STDERR_FILENO)
                                close(null);
                        }
                    }

                    int main(int argc, char** argv)
                    {
                        bool foreground = argc > 1 && std::strcmp(argv[1], "-f") == 0;
                        if (!foreground)
                            Daemonize();

                        openlog("{{name}}", LOG_PID | (foreground ? LOG_PERROR : 0), LOG_DAEMON);
                        std::signal(SIGTERM, HandleSignal);
                        std::signal(SIGINT, HandleSignal);
                        syslog(LOG_INFO, "started");

                        while (!Stopping)
                        {
                            // TODO: the work of the daemon.
                            sleep(1);
                        }

                        syslog(LOG_INFO, "stopped");
                        closelog();
                        return EXIT_SUCCESS;
                    }

                    """), ("Makefile", makefile)];
            case CppProjectKind.Shared:
            {
                var macro = symbol.ToUpperInvariant();
                return
                [
                    ($"{name}.h", $$"""
                        #pragma once

                        // Only what is marked is seen from outside the library.
                        #define {{macro}}_API __attribute__((visibility("default")))

                        extern "C" {{macro}}_API int {{symbol}}Add(int left, int right);

                        """),
                    ($"{name}.cpp", $$"""
                        #include "{{name}}.h"

                        int {{symbol}}Add(int left, int right)
                        {
                            return left + right;
                        }

                        """),
                    ("Makefile", makefile)
                ];
            }
            default:
                return [("main.cpp", """
                    #include <iostream>

                    int main()
                    {
                        std::cout << "Hello, World!" << std::endl;
                        return 0;
                    }

                    """), ("Makefile", makefile)];
        }
    }
}
