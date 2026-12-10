// Generated from src/coreclr/inc/cordebug.idl of dotnet/runtime (MIT license, .NET Foundation), by fxdebug/gen.py.
// The order of the methods is the layout the runtime calls through; do not edit by hand.
using System;
using System.Runtime.InteropServices;

namespace FxDebug
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct COR_DEBUG_STEP_RANGE { public uint startOffset, endOffset; }

    [ComImport, Guid("3D6F5F61-7538-11D3-8D5B-00104B35E7EF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebug
    {
        void Initialize();
        [PreserveSig] int Terminate();
        void SetManagedHandler([In, MarshalAs(UnmanagedType.Interface)] ICorDebugManagedCallback pCallback);
        void SetUnmanagedHandler(IntPtr pCallback);
        void CreateProcess([In, MarshalAs(UnmanagedType.LPWStr)] string lpApplicationName, [In, MarshalAs(UnmanagedType.LPWStr)] string lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, int bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, [In, MarshalAs(UnmanagedType.LPWStr)] string lpCurrentDirectory, IntPtr lpStartupInfo, IntPtr lpProcessInformation, int debuggingFlags, [MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
        void DebugActiveProcess(uint id, int win32Attach, [MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
        void EnumerateProcesses(out IntPtr ppProcess);
        void GetProcess(uint dwProcessId, [MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
        void CanLaunchOrAttach(uint dwProcessId, int win32DebuggingEnabled);
    }

    [ComImport, Guid("3D6F5F62-7538-11D3-8D5B-00104B35E7EF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugController
    {
        [PreserveSig] int Stop(uint dwTimeoutIgnored);
        [PreserveSig] int Continue(int fIsOutOfBand);
        void IsRunning(out int pbRunning);
        void HasQueuedCallbacks([In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, out int pbQueued);
        void EnumerateThreads([MarshalAs(UnmanagedType.Interface)] out ICorDebugThreadEnum ppThreads);
        void SetAllThreadsDebugState(int state, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pExceptThisThread);
        [PreserveSig] int Detach();
        [PreserveSig] int Terminate(uint exitCode);
        void CanCommitChanges(uint cSnapshots, IntPtr pSnapshots, out IntPtr pError);
        void CommitChanges(uint cSnapshots, IntPtr pSnapshots, out IntPtr pError);
    }

    [ComImport, Guid("3D6F5F64-7538-11D3-8D5B-00104B35E7EF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugProcess : ICorDebugController
    {
        [PreserveSig] new int Stop(uint dwTimeoutIgnored);
        [PreserveSig] new int Continue(int fIsOutOfBand);
        new void IsRunning(out int pbRunning);
        new void HasQueuedCallbacks([In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, out int pbQueued);
        new void EnumerateThreads([MarshalAs(UnmanagedType.Interface)] out ICorDebugThreadEnum ppThreads);
        new void SetAllThreadsDebugState(int state, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pExceptThisThread);
        [PreserveSig] new int Detach();
        [PreserveSig] new int Terminate(uint exitCode);
        new void CanCommitChanges(uint cSnapshots, IntPtr pSnapshots, out IntPtr pError);
        new void CommitChanges(uint cSnapshots, IntPtr pSnapshots, out IntPtr pError);
        void GetID(out uint pdwProcessId);
        void GetHandle(IntPtr phProcessHandle);
        void GetThread(uint dwThreadId, [MarshalAs(UnmanagedType.Interface)] out ICorDebugThread ppThread);
        void EnumerateObjects(out IntPtr ppObjects);
        void IsTransitionStub(ulong address, out int pbTransitionStub);
        void IsOSSuspended(uint threadID, out int pbSuspended);
        void GetThreadContext(uint threadID, uint contextSize, IntPtr context);
        void SetThreadContext(uint threadID, uint contextSize, IntPtr context);
        void ReadMemory(ulong address, uint size, IntPtr buffer, out UIntPtr read);
        void WriteMemory(ulong address, uint size, IntPtr buffer, out UIntPtr written);
        void ClearCurrentException(uint threadID);
        void EnableLogMessages(int fOnOff);
        void ModifyLogSwitch(IntPtr pLogSwitchName, int lLevel);
        void EnumerateAppDomains(out IntPtr ppAppDomains);
        void GetObject([MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppObject);
        void ThreadForFiberCookie(uint fiberCookie, [MarshalAs(UnmanagedType.Interface)] out ICorDebugThread ppThread);
        void GetHelperThreadID(out uint pThreadID);
    }

    [ComImport, Guid("3D6F5F63-7538-11D3-8D5B-00104B35E7EF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugAppDomain : ICorDebugController
    {
        [PreserveSig] new int Stop(uint dwTimeoutIgnored);
        [PreserveSig] new int Continue(int fIsOutOfBand);
        new void IsRunning(out int pbRunning);
        new void HasQueuedCallbacks([In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, out int pbQueued);
        new void EnumerateThreads([MarshalAs(UnmanagedType.Interface)] out ICorDebugThreadEnum ppThreads);
        new void SetAllThreadsDebugState(int state, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pExceptThisThread);
        [PreserveSig] new int Detach();
        [PreserveSig] new int Terminate(uint exitCode);
        new void CanCommitChanges(uint cSnapshots, IntPtr pSnapshots, out IntPtr pError);
        new void CommitChanges(uint cSnapshots, IntPtr pSnapshots, out IntPtr pError);
        void GetProcess([MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
        void EnumerateAssemblies(out IntPtr ppAssemblies);
        void GetModuleFromMetaDataInterface([In, MarshalAs(UnmanagedType.IUnknown)] object pIMetaData, [MarshalAs(UnmanagedType.Interface)] out ICorDebugModule ppModule);
        void EnumerateBreakpoints(out IntPtr ppBreakpoints);
        void EnumerateSteppers(out IntPtr ppSteppers);
        void IsAttached(out int pbAttached);
        void GetName(uint cchName, out uint pcchName, [Out, MarshalAs(UnmanagedType.LPArray)] char[] szName);
        void GetObject([MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppObject);
        void Attach();
        void GetID(out uint pId);
    }

    [ComImport, Guid("DF59507C-D47A-459E-BCE2-6427EAC8FD06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugAssembly
    {
        void GetProcess([MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
        void GetAppDomain([MarshalAs(UnmanagedType.Interface)] out ICorDebugAppDomain ppAppDomain);
        void EnumerateModules(out IntPtr ppModules);
        void GetCodeBase(uint cchName, out uint pcchName, [Out, MarshalAs(UnmanagedType.LPArray)] char[] szName);
        void GetName(uint cchName, out uint pcchName, [Out, MarshalAs(UnmanagedType.LPArray)] char[] szName);
    }

    [ComImport, Guid("DBA2D8C1-E5C5-4069-8C13-10A7C6ABF43D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugModule
    {
        void GetProcess([MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
        void GetBaseAddress(out ulong pAddress);
        void GetAssembly([MarshalAs(UnmanagedType.Interface)] out ICorDebugAssembly ppAssembly);
        void GetName(uint cchName, out uint pcchName, [Out, MarshalAs(UnmanagedType.LPArray)] char[] szName);
        void EnableJITDebugging(int bTrackJITInfo, int bAllowJitOpts);
        void EnableClassLoadCallbacks(int bClassLoadCallbacks);
        [PreserveSig] int GetFunctionFromToken(uint methodDef, [MarshalAs(UnmanagedType.Interface)] out ICorDebugFunction ppFunction);
        void GetFunctionFromRVA(ulong rva, [MarshalAs(UnmanagedType.Interface)] out ICorDebugFunction ppFunction);
        void GetClassFromToken(uint typeDef, [MarshalAs(UnmanagedType.Interface)] out ICorDebugClass ppClass);
        [PreserveSig] int CreateBreakpoint(out IntPtr ppBreakpoint);
        void GetEditAndContinueSnapshot(out IntPtr ppEditAndContinueSnapshot);
        void GetMetaDataInterface([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppObj);
        void GetToken(out uint pToken);
        void IsDynamic(out int pDynamic);
        void GetGlobalVariableValue(uint fieldDef, [MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
        void GetSize(out uint pcBytes);
        void IsInMemory(out int pInMemory);
    }

    [ComImport, Guid("7FCC5FB5-49C0-41DE-9938-3B88B5B9ADD7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugModule2
    {
        [PreserveSig] int SetJMCStatus(int bIsJustMyCode, uint cTokens, IntPtr pTokens);
        void ApplyChanges(uint cbMetadata, IntPtr pbMetadata, uint cbIL, IntPtr pbIL);
        void SetJITCompilerFlags(uint dwFlags);
        void GetJITCompilerFlags(out uint pdwFlags);
        void ResolveAssembly(uint tkAssemblyRef, [MarshalAs(UnmanagedType.Interface)] out ICorDebugAssembly ppAssembly);
    }

    [ComImport, Guid("CC7BCAF3-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugFunction
    {
        void GetModule([MarshalAs(UnmanagedType.Interface)] out ICorDebugModule ppModule);
        void GetClass([MarshalAs(UnmanagedType.Interface)] out ICorDebugClass ppClass);
        void GetToken(out uint pMethodDef);
        [PreserveSig] int GetILCode([MarshalAs(UnmanagedType.Interface)] out ICorDebugCode ppCode);
        void GetNativeCode([MarshalAs(UnmanagedType.Interface)] out ICorDebugCode ppCode);
        [PreserveSig] int CreateBreakpoint([MarshalAs(UnmanagedType.Interface)] out ICorDebugFunctionBreakpoint ppBreakpoint);
        void GetLocalVarSigToken(out uint pmdSig);
        void GetCurrentVersionNumber(out uint pnCurrentVersion);
    }

    [ComImport, Guid("CC7BCAF4-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugCode
    {
        void IsIL(out int pbIL);
        void GetFunction([MarshalAs(UnmanagedType.Interface)] out ICorDebugFunction ppFunction);
        void GetAddress(out ulong pStart);
        void GetSize(out uint pcBytes);
        [PreserveSig] int CreateBreakpoint(uint offset, [MarshalAs(UnmanagedType.Interface)] out ICorDebugFunctionBreakpoint ppBreakpoint);
        void GetCode(uint startOffset, uint endOffset, uint cBufferAlloc, IntPtr buffer, out uint pcBufferSize);
        void GetVersionNumber(out uint nVersion);
        void GetILToNativeMapping(uint cMap, out uint pcMap, IntPtr map);
        void GetEnCRemapSequencePoints(uint cMap, out uint pcMap, IntPtr offsets);
    }

    [ComImport, Guid("CC7BCAF5-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugClass
    {
        void GetModule([MarshalAs(UnmanagedType.Interface)] out ICorDebugModule pModule);
        void GetToken(out uint pTypeDef);
        void GetStaticFieldValue(uint fieldDef, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugFrame pFrame, [MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
    }

    [ComImport, Guid("938C6D66-7FB6-4F69-B389-425B8987329B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugThread
    {
        void GetProcess([MarshalAs(UnmanagedType.Interface)] out ICorDebugProcess ppProcess);
        void GetID(out uint pdwThreadId);
        void GetHandle(IntPtr phThreadHandle);
        void GetAppDomain([MarshalAs(UnmanagedType.Interface)] out ICorDebugAppDomain ppAppDomain);
        void SetDebugState(int state);
        void GetDebugState(out int pState);
        void GetUserState(out int pState);
        [PreserveSig] int GetCurrentException([MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppExceptionObject);
        void ClearCurrentException();
        [PreserveSig] int CreateStepper([MarshalAs(UnmanagedType.Interface)] out ICorDebugStepper ppStepper);
        void EnumerateChains([MarshalAs(UnmanagedType.Interface)] out ICorDebugChainEnum ppChains);
        void GetActiveChain([MarshalAs(UnmanagedType.Interface)] out ICorDebugChain ppChain);
        [PreserveSig] int GetActiveFrame([MarshalAs(UnmanagedType.Interface)] out ICorDebugFrame ppFrame);
        void GetRegisterSet(out IntPtr ppRegisters);
        void CreateEval(out IntPtr ppEval);
        void GetObject([MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppObject);
    }

    [ComImport, Guid("CC7BCAEE-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugChain
    {
        void GetThread([MarshalAs(UnmanagedType.Interface)] out ICorDebugThread ppThread);
        void GetStackRange(out ulong pStart, out ulong pEnd);
        void GetContext(out IntPtr ppContext);
        [PreserveSig] int GetCaller([MarshalAs(UnmanagedType.Interface)] out ICorDebugChain ppChain);
        void GetCallee([MarshalAs(UnmanagedType.Interface)] out ICorDebugChain ppChain);
        void GetPrevious([MarshalAs(UnmanagedType.Interface)] out ICorDebugChain ppChain);
        void GetNext([MarshalAs(UnmanagedType.Interface)] out ICorDebugChain ppChain);
        void IsManaged(out int pManaged);
        void EnumerateFrames([MarshalAs(UnmanagedType.Interface)] out ICorDebugFrameEnum ppFrames);
        [PreserveSig] int GetActiveFrame([MarshalAs(UnmanagedType.Interface)] out ICorDebugFrame ppFrame);
        void GetRegisterSet(out IntPtr ppRegisters);
        void GetReason(out int pReason);
    }

    [ComImport, Guid("CC7BCAEF-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugFrame
    {
        void GetChain([MarshalAs(UnmanagedType.Interface)] out ICorDebugChain ppChain);
        void GetCode([MarshalAs(UnmanagedType.Interface)] out ICorDebugCode ppCode);
        void GetFunction([MarshalAs(UnmanagedType.Interface)] out ICorDebugFunction ppFunction);
        void GetFunctionToken(out uint pToken);
        void GetStackRange(out ulong pStart, out ulong pEnd);
        [PreserveSig] int GetCaller([MarshalAs(UnmanagedType.Interface)] out ICorDebugFrame ppFrame);
        void GetCallee([MarshalAs(UnmanagedType.Interface)] out ICorDebugFrame ppFrame);
        [PreserveSig] int CreateStepper([MarshalAs(UnmanagedType.Interface)] out ICorDebugStepper ppStepper);
    }

    [ComImport, Guid("03E26311-4F76-11D3-88C6-006097945418"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugILFrame : ICorDebugFrame
    {
        new void GetChain([MarshalAs(UnmanagedType.Interface)] out ICorDebugChain ppChain);
        new void GetCode([MarshalAs(UnmanagedType.Interface)] out ICorDebugCode ppCode);
        new void GetFunction([MarshalAs(UnmanagedType.Interface)] out ICorDebugFunction ppFunction);
        new void GetFunctionToken(out uint pToken);
        new void GetStackRange(out ulong pStart, out ulong pEnd);
        [PreserveSig] new int GetCaller([MarshalAs(UnmanagedType.Interface)] out ICorDebugFrame ppFrame);
        new void GetCallee([MarshalAs(UnmanagedType.Interface)] out ICorDebugFrame ppFrame);
        [PreserveSig] new int CreateStepper([MarshalAs(UnmanagedType.Interface)] out ICorDebugStepper ppStepper);
        [PreserveSig] int GetIP(out uint pnOffset, out int pMappingResult);
        void SetIP(uint nOffset);
        void EnumerateLocalVariables([MarshalAs(UnmanagedType.Interface)] out ICorDebugValueEnum ppValueEnum);
        [PreserveSig] int GetLocalVariable(uint dwIndex, [MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
        void EnumerateArguments([MarshalAs(UnmanagedType.Interface)] out ICorDebugValueEnum ppValueEnum);
        [PreserveSig] int GetArgument(uint dwIndex, [MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
        void GetStackDepth(out uint pDepth);
        void GetStackValue(uint dwIndex, [MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
        void CanSetIP(uint nOffset);
    }

    [ComImport, Guid("CC7BCAEC-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugStepper
    {
        void IsActive(out int pbActive);
        void Deactivate();
        void SetInterceptMask(int mask);
        void SetUnmappedStopMask(int mask);
        void Step(int bStepIn);
        void StepRange(int bStepIn, [In, MarshalAs(UnmanagedType.LPArray)] COR_DEBUG_STEP_RANGE[] ranges, uint cRangeCount);
        void StepOut();
        void SetRangeIL(int bIL);
    }

    [ComImport, Guid("C5B6E9C3-E7D1-4A8E-873B-7F047F0706F7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugStepper2
    {
        [PreserveSig] int SetJMC(int fIsJMCStepper);
    }

    [ComImport, Guid("CC7BCAE8-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugBreakpoint
    {
        [PreserveSig] int Activate(int bActive);
        void IsActive(out int pbActive);
    }

    [ComImport, Guid("CC7BCAE9-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugFunctionBreakpoint : ICorDebugBreakpoint
    {
        [PreserveSig] new int Activate(int bActive);
        new void IsActive(out int pbActive);
        void GetFunction([MarshalAs(UnmanagedType.Interface)] out ICorDebugFunction ppFunction);
        void GetOffset(out uint pnOffset);
    }

    [ComImport, Guid("CC7BCAF7-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugValue
    {
        void GetType(out int pType);
        void GetSize(out uint pSize);
        void GetAddress(out ulong pAddress);
        [PreserveSig] int CreateBreakpoint(out IntPtr ppBreakpoint);
    }

    [ComImport, Guid("CC7BCAF8-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugGenericValue : ICorDebugValue
    {
        new void GetType(out int pType);
        new void GetSize(out uint pSize);
        new void GetAddress(out ulong pAddress);
        [PreserveSig] new int CreateBreakpoint(out IntPtr ppBreakpoint);
        void GetValue(IntPtr pTo);
        void SetValue(IntPtr pFrom);
    }

    [ComImport, Guid("CC7BCAF9-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugReferenceValue : ICorDebugValue
    {
        new void GetType(out int pType);
        new void GetSize(out uint pSize);
        new void GetAddress(out ulong pAddress);
        [PreserveSig] new int CreateBreakpoint(out IntPtr ppBreakpoint);
        [PreserveSig] int IsNull(out int pbNull);
        void GetValue(out ulong pValue);
        void SetValue(ulong value);
        [PreserveSig] int Dereference([MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
        void DereferenceStrong([MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
    }

    [ComImport, Guid("CC7BCAFA-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugHeapValue : ICorDebugValue
    {
        new void GetType(out int pType);
        new void GetSize(out uint pSize);
        new void GetAddress(out ulong pAddress);
        [PreserveSig] new int CreateBreakpoint(out IntPtr ppBreakpoint);
        void IsValid(out int pbValid);
        void CreateRelocBreakpoint(out IntPtr ppBreakpoint);
    }

    [ComImport, Guid("18AD3D6E-B7D2-11D2-BD04-0000F80849BD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugObjectValue : ICorDebugValue
    {
        new void GetType(out int pType);
        new void GetSize(out uint pSize);
        new void GetAddress(out ulong pAddress);
        [PreserveSig] new int CreateBreakpoint(out IntPtr ppBreakpoint);
        void GetClass([MarshalAs(UnmanagedType.Interface)] out ICorDebugClass ppClass);
        [PreserveSig] int GetFieldValue([In, MarshalAs(UnmanagedType.Interface)] ICorDebugClass pClass, uint fieldDef, [MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
        void GetVirtualMethod(IntPtr memberRef, [MarshalAs(UnmanagedType.Interface)] out ICorDebugFunction ppFunction);
        void GetContext(out IntPtr ppContext);
        void IsValueClass(out int pbIsValueClass);
        void GetManagedCopy([MarshalAs(UnmanagedType.IUnknown)] out object ppObject);
        void SetFromManagedCopy([In, MarshalAs(UnmanagedType.IUnknown)] object pObject);
    }

    [ComImport, Guid("CC7BCAFC-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugBoxValue : ICorDebugHeapValue
    {
        new void GetType(out int pType);
        new void GetSize(out uint pSize);
        new void GetAddress(out ulong pAddress);
        [PreserveSig] new int CreateBreakpoint(out IntPtr ppBreakpoint);
        new void IsValid(out int pbValid);
        new void CreateRelocBreakpoint(out IntPtr ppBreakpoint);
        void GetObject([MarshalAs(UnmanagedType.Interface)] out ICorDebugObjectValue ppObject);
    }

    [ComImport, Guid("CC7BCAFD-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugStringValue : ICorDebugHeapValue
    {
        new void GetType(out int pType);
        new void GetSize(out uint pSize);
        new void GetAddress(out ulong pAddress);
        [PreserveSig] new int CreateBreakpoint(out IntPtr ppBreakpoint);
        new void IsValid(out int pbValid);
        new void CreateRelocBreakpoint(out IntPtr ppBreakpoint);
        void GetLength(out uint pcchString);
        void GetString(uint cchString, out uint pcchString, [Out, MarshalAs(UnmanagedType.LPArray)] char[] szString);
    }

    [ComImport, Guid("0405B0DF-A660-11D2-BD02-0000F80849BD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugArrayValue : ICorDebugHeapValue
    {
        new void GetType(out int pType);
        new void GetSize(out uint pSize);
        new void GetAddress(out ulong pAddress);
        [PreserveSig] new int CreateBreakpoint(out IntPtr ppBreakpoint);
        new void IsValid(out int pbValid);
        new void CreateRelocBreakpoint(out IntPtr ppBreakpoint);
        void GetElementType(out int pType);
        void GetRank(out uint pnRank);
        void GetCount(out uint pnCount);
        void GetDimensions(uint cdim, IntPtr dims);
        void HasBaseIndicies(out int pbHasBaseIndicies);
        void GetBaseIndicies(uint cdim, IntPtr indices);
        void GetElement(uint cdim, IntPtr indices, [MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
        void GetElementAtPosition(uint nPosition, [MarshalAs(UnmanagedType.Interface)] out ICorDebugValue ppValue);
    }

    [ComImport, Guid("CC7BCB01-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugEnum
    {
        void Skip(uint celt);
        void Reset();
        void Clone([MarshalAs(UnmanagedType.Interface)] out ICorDebugEnum ppEnum);
        void GetCount(out uint pcelt);
    }

    [ComImport, Guid("CC7BCB08-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugChainEnum : ICorDebugEnum
    {
        new void Skip(uint celt);
        new void Reset();
        new void Clone([MarshalAs(UnmanagedType.Interface)] out ICorDebugEnum ppEnum);
        new void GetCount(out uint pcelt);
        [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray)] ICorDebugChain[] chains, out uint pceltFetched);
    }

    [ComImport, Guid("CC7BCB07-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugFrameEnum : ICorDebugEnum
    {
        new void Skip(uint celt);
        new void Reset();
        new void Clone([MarshalAs(UnmanagedType.Interface)] out ICorDebugEnum ppEnum);
        new void GetCount(out uint pcelt);
        [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray)] ICorDebugFrame[] frames, out uint pceltFetched);
    }

    [ComImport, Guid("CC7BCB0A-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugValueEnum : ICorDebugEnum
    {
        new void Skip(uint celt);
        new void Reset();
        new void Clone([MarshalAs(UnmanagedType.Interface)] out ICorDebugEnum ppEnum);
        new void GetCount(out uint pcelt);
        [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray)] ICorDebugValue[] values, out uint pceltFetched);
    }

    [ComImport, Guid("CC7BCB06-8A68-11D2-983C-0000F808342D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugThreadEnum : ICorDebugEnum
    {
        new void Skip(uint celt);
        new void Reset();
        new void Clone([MarshalAs(UnmanagedType.Interface)] out ICorDebugEnum ppEnum);
        new void GetCount(out uint pcelt);
        [PreserveSig] int Next(uint celt, [Out, MarshalAs(UnmanagedType.LPArray)] ICorDebugThread[] threads, out uint pceltFetched);
    }

    [ComImport, Guid("3D6F5F60-7538-11D3-8D5B-00104B35E7EF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugManagedCallback
    {
        void Breakpoint([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugBreakpoint pBreakpoint);
        void StepComplete([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugStepper pStepper, int reason);
        void Break([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread thread);
        void Exception([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, int unhandled);
        void EvalComplete([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, IntPtr pEval);
        void EvalException([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, IntPtr pEval);
        void CreateProcess([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess);
        void ExitProcess([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess);
        void CreateThread([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread thread);
        void ExitThread([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread thread);
        void LoadModule([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugModule pModule);
        void UnloadModule([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugModule pModule);
        void LoadClass([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugClass c);
        void UnloadClass([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugClass c);
        void DebuggerError([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess, int errorHR, uint errorCode);
        void LogMessage([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, int lLevel, IntPtr pLogSwitchName, IntPtr pMessage);
        void LogSwitch([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, int lLevel, uint ulReason, IntPtr pLogSwitchName, IntPtr pParentName);
        void CreateAppDomain([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain);
        void ExitAppDomain([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain);
        void LoadAssembly([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugAssembly pAssembly);
        void UnloadAssembly([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugAssembly pAssembly);
        void ControlCTrap([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess);
        void NameChange([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread);
        void UpdateModuleSymbols([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugModule pModule, IntPtr pSymbolStream);
        void EditAndContinueRemap([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugFunction pFunction, int fAccurate);
        void BreakpointSetError([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugBreakpoint pBreakpoint, uint dwError);
    }

    [ComImport, Guid("250E5EEA-DB5C-4C76-B6F3-8C46F12E3203"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICorDebugManagedCallback2
    {
        void FunctionRemapOpportunity([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugFunction pOldFunction, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugFunction pNewFunction, uint oldILOffset);
        void CreateConnection([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess, uint dwConnectionId, IntPtr pConnName);
        void ChangeConnection([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess, uint dwConnectionId);
        void DestroyConnection([In, MarshalAs(UnmanagedType.Interface)] ICorDebugProcess pProcess, uint dwConnectionId);
        void Exception([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugFrame pFrame, uint nOffset, int dwEventType, uint dwFlags);
        void ExceptionUnwind([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, int dwEventType, uint dwFlags);
        void FunctionRemapComplete([In, MarshalAs(UnmanagedType.Interface)] ICorDebugAppDomain pAppDomain, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugFunction pFunction);
        void MDANotification([In, MarshalAs(UnmanagedType.Interface)] ICorDebugController pController, [In, MarshalAs(UnmanagedType.Interface)] ICorDebugThread pThread, IntPtr pMDA);
    }

}
