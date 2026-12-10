import re, sys
src = open('cordebug.idl', encoding='utf-8', errors='replace').read()
src = re.sub(r'/\*.*?\*/', '', src, flags=re.S)
src = re.sub(r'//[^\n]*', '', src)
src = re.sub(r'cpp_quote\([^\n]*\)', '', src)
WANT = '''ICorDebug ICorDebugController ICorDebugProcess ICorDebugAppDomain ICorDebugAssembly ICorDebugModule ICorDebugModule2
ICorDebugFunction ICorDebugCode ICorDebugClass ICorDebugThread ICorDebugChain ICorDebugFrame ICorDebugILFrame ICorDebugStepper
ICorDebugStepper2 ICorDebugBreakpoint ICorDebugFunctionBreakpoint ICorDebugValue ICorDebugGenericValue ICorDebugReferenceValue
ICorDebugHeapValue ICorDebugObjectValue ICorDebugBoxValue ICorDebugStringValue ICorDebugArrayValue ICorDebugEnum ICorDebugChainEnum
ICorDebugFrameEnum ICorDebugValueEnum ICorDebugThreadEnum ICorDebugManagedCallback ICorDebugManagedCallback2'''.split()
blocks = {}
for m in re.finditer(r'\[([^\[\]]*?uuid\(([0-9A-Fa-f-]+)\)[^\[\]]*?)\]\s*interface\s+(\w+)\s*:\s*(\w+)\s*\{', src):
    name, base, guid = m.group(3), m.group(4), m.group(2)
    i = m.end(); depth = 1
    while depth:
        c = src[i]
        depth += c == '{'; depth -= c == '}'; i += 1
    blocks[name] = (base, guid, src[m.end():i-1])
def strip_typedefs(body):
    out = ''; i = 0
    while True:
        j = body.find('typedef', i)
        if j < 0: return out + body[i:]
        out += body[i:j]
        k = body.find('{', j); semi = body.find(';', j)
        if k < 0 or semi < k: i = semi + 1; continue
        depth = 1; k += 1
        while depth:
            depth += body[k] == '{'; depth -= body[k] == '}'; k += 1
        i = body.find(';', k) + 1
U32 = {'ULONG32','DWORD','ULONG','UINT32','mdToken','mdTypeDef','mdMethodDef','mdFieldDef','mdSignature','mdModule','mdAssembly','CONNID','UINT'}
U64 = {'ULONG64','CORDB_ADDRESS','UINT64','CORDB_REGISTER','TASKID','CORDB_CONTINUE_STATUS'}
def split_params(text):
    parts = []; depth = 0; cur = ''
    for c in text:
        if c in '[(': depth += 1
        if c in '])': depth -= 1
        if c == ',' and depth == 0: parts.append(cur); cur = ''
        else: cur += c
    if cur.strip(): parts.append(cur)
    return [p.strip() for p in parts if p.strip() and p.strip() != 'void']
def scalar(t):
    if t in U32: return 'uint'
    if t in U64: return 'ulong'
    if t in ('BOOL','LONG','HRESULT','int','long','INT32'): return 'int'
    if t in ('BYTE',): return 'byte'
    if t in ('WCHAR',): return 'char'
    if t in ('GUID','IID','CLSID'): return 'Guid'
    if t in ('SIZE_T',): return 'UIntPtr'
    if t.startswith('CorDebug') or t.startswith('Cor') or t in ('LoggingLevelEnum','LogSwitchCallReason'): return 'int'
    return None
def param(p, idx):
    attrs = ''
    while p.startswith('['):
        e = p.index(']'); attrs += p[1:e] + ','; p = p[e+1:].strip()
    array = p.endswith(']')
    p = re.sub(r'\[[^\]]*\]$', '', p).strip()
    p = p.replace('const ', '').replace('*', ' * ')
    toks = p.split()
    name = toks[-1] if toks[-1] != '*' else f'p{idx}'
    if toks[-1] != '*': toks = toks[:-1]
    stars = toks.count('*'); t = [x for x in toks if x != '*'][0]
    if name in ('object','string','params','ref','out','in','event','this','base','lock','checked','fixed'): name = '@' + name
    isout = 'out' in attrs and 'in,' not in attrs.replace(' ', '')
    sized = 'size_is' in attrs or 'length_is' in attrs or array
    if t in ('REFIID','REFGUID','REFCLSID'): return f'[In] ref Guid {name}'
    if t in ('LPCWSTR','LPWSTR') and stars == 0: return f'[In, MarshalAs(UnmanagedType.LPWStr)] string {name}'
    if t == 'WCHAR' and stars == 1 and not sized and not isout: return f'IntPtr {name}'
    if t == 'WCHAR' and (sized or stars == 1): return f'[Out, MarshalAs(UnmanagedType.LPArray)] char[] {name}'
    if t == 'COR_DEBUG_STEP_RANGE': return f'[In, MarshalAs(UnmanagedType.LPArray)] COR_DEBUG_STEP_RANGE[] {name}'
    if t in WANT or t == 'IUnknown' or t.startswith('I') and t[1:2].isupper() and scalar(t) is None and t not in ('INT32',):
        known = t in WANT
        if sized and isout and known and stars + array >= 2: return f'[Out, MarshalAs(UnmanagedType.LPArray)] {t}[] {name}'
        if stars + array == 1: return (f'[In, MarshalAs(UnmanagedType.Interface)] {t} {name}' if known else
                                        (f'[In, MarshalAs(UnmanagedType.IUnknown)] object {name}' if t == 'IUnknown' else f'IntPtr {name}'))
        if stars == 2 and not sized:
            return (f'[MarshalAs(UnmanagedType.Interface)] out {t} {name}' if known else
                    (f'[MarshalAs(UnmanagedType.IUnknown)] out object {name}' if t == 'IUnknown' else f'out IntPtr {name}'))
        return f'IntPtr {name}'
    s = scalar(t)
    if s and stars == 0 and not array: return f'{s} {name}'
    if s and stars == 1 and not sized and isout: return f'out {s} {name}'
    return f'IntPtr {name}'
def methods(name):
    base, guid, body = blocks[name]
    own = []
    for m in re.finditer(r'HRESULT\s+(\w+)\s*\((.*?)\)\s*;', strip_typedefs(body), flags=re.S):
        ps = [param(p, i) for i, p in enumerate(split_params(m.group(2)))]
        own.append((m.group(1), ps))
    inherited = methods(base)[0] if base != 'IUnknown' else []
    return inherited + own, len(inherited)
out = ['// Generated from src/coreclr/inc/cordebug.idl of dotnet/runtime (MIT license, .NET Foundation), by fxdebug/gen.py.',
       '// The order of the methods is the layout the runtime calls through; do not edit by hand.',
       'using System;', 'using System.Runtime.InteropServices;', '', 'namespace FxDebug', '{',
       '    [StructLayout(LayoutKind.Sequential)]', '    internal struct COR_DEBUG_STEP_RANGE { public uint startOffset, endOffset; }', '']
for name in WANT:
    base, guid, _ = blocks[name]
    ms, n = methods(name)
    out.append(f'    [ComImport, Guid("{guid.upper()}"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]')
    out.append(f'    internal interface {name}' + (f' : {base}' if base != 'IUnknown' else ''))
    out.append('    {')
    seen = {}
    for i, (m, ps) in enumerate(ms):
        pre = '[PreserveSig] int' if m in ('Next', 'IsNull', 'GetFunctionFromToken', 'GetActiveFrame', 'GetCurrentException', 'GetIP', 'CreateStepper', 'GetCaller', 'GetILCode', 'Stop', 'Terminate', 'Continue', 'GetFieldValue', 'GetLocalVariable', 'GetArgument', 'Dereference', 'CreateBreakpoint', 'Activate', 'SetJMCStatus', 'SetJMC', 'Detach') else 'void'
        new = "new " if i < n else ""
        pre = f'[PreserveSig] {new}int' if pre != 'void' else f'{new}void'
        out.append(f'        {pre} {m}({", ".join(ps)});')
    out.append('    }')
    out.append('')
out.append('}')
open(sys.argv[1], 'w', encoding='utf-8', newline='\n').write('\n'.join(out) + '\n')
print(len(out), 'lines;', {k: len(methods(k)[0]) for k in ('ICorDebug','ICorDebugProcess','ICorDebugManagedCallback','ICorDebugManagedCallback2','ICorDebugILFrame','ICorDebugThread','ICorDebugModule','ICorDebugObjectValue')})
