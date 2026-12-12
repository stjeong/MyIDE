using System;
using System.Collections.Generic;
using System.Diagnostics.SymbolStore;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace FxDebug
{
    // A place in the code of a method where a statement begins.
    internal struct SequencePoint
    {
        public uint Offset;
        public string File;
        public int Line;
        public bool Hidden => Line == 0xFEEFEE || Line <= 0;
    }

    // What is known of a loaded module from its file and its .pdb: the names in it, and which
    // line of which file each stretch of code comes from. Windows and portable .pdb files both.
    internal sealed class ModuleInfo
    {
        public readonly ICorDebugModule Module;
        public readonly string Path;
        public bool HasSymbols => windows != null || portable != null;

        private readonly PEReader image;
        private readonly MetadataReader metadata;
        private readonly ISymbolReader windows;
        private readonly MetadataReader portable;
        private readonly MetadataReaderProvider portableProvider;
        private readonly Dictionary<uint, SequencePoint[]> points = new Dictionary<uint, SequencePoint[]>();
        private Dictionary<string, List<uint>> methodsOfFile;

        private static readonly Guid MetaDataImport = new Guid("7DAC8207-D3AE-4c75-9B67-92801A497D44");

        public ModuleInfo(ICorDebugModule module, string path)
        {
            Module = module;
            Path = path;
            try
            {
                if (!File.Exists(path))
                    return;
                image = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
                if (!image.HasMetadata)
                    return;
                metadata = image.GetMetadataReader();
            }
            catch (Exception error) when (error is IOException || error is BadImageFormatException || error is UnauthorizedAccessException)
            {
                return;
            }

            var pdb = System.IO.Path.ChangeExtension(path, ".pdb");
            if (!File.Exists(pdb))
                return;
            try
            {
                var bytes = File.ReadAllBytes(pdb);
                if (bytes.Length > 4 && bytes[0] == 'B' && bytes[1] == 'S' && bytes[2] == 'J' && bytes[3] == 'B')
                {
                    portableProvider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(bytes));
                    portable = portableProvider.GetMetadataReader();
                    return;
                }
            }
            catch (Exception error) when (error is IOException || error is BadImageFormatException || error is UnauthorizedAccessException)
            {
                return;
            }

            // A Windows .pdb, which the reader of the framework knows.
            var unknown = IntPtr.Zero;
            var importer = IntPtr.Zero;
            try
            {
                var iid = MetaDataImport;
                module.GetMetaDataInterface(ref iid, out var import);
                unknown = Marshal.GetIUnknownForObject(import);
                if (Marshal.QueryInterface(unknown, ref iid, out importer) != 0)
                    return;
                windows = new SymBinder().GetReader(importer, path, System.IO.Path.GetDirectoryName(path));
            }
            catch (Exception)
            {
                // No symbols that match: the module is debugged as code without source.
                windows = null;
            }
            finally
            {
                if (importer != IntPtr.Zero)
                    Marshal.Release(importer);
                if (unknown != IntPtr.Zero)
                    Marshal.Release(unknown);
            }
        }

        // The statements of a method, by where they begin; empty without symbols.
        public SequencePoint[] PointsOf(uint token)
        {
            if (points.TryGetValue(token, out var known))
                return known;
            var list = new List<SequencePoint>();
            try
            {
                if (portable != null)
                {
                    var handle = MetadataTokens.MethodDebugInformationHandle((int)(token & 0xFFFFFF));
                    if ((int)(token & 0xFFFFFF) <= portable.MethodDebugInformation.Count)
                    {
                        foreach (var point in portable.GetMethodDebugInformation(handle).GetSequencePoints())
                        {
                            var file = point.Document.IsNil ? "" : portable.GetString(portable.GetDocument(point.Document).Name);
                            list.Add(new SequencePoint { Offset = (uint)point.Offset, File = file, Line = point.IsHidden ? 0xFEEFEE : point.StartLine });
                        }
                    }
                }
                else if (windows != null)
                {
                    var method = windows.GetMethod(new SymbolToken((int)token));
                    var count = method.SequencePointCount;
                    var offsets = new int[count];
                    var documents = new ISymbolDocument[count];
                    var lines = new int[count];
                    var columns = new int[count];
                    var endLines = new int[count];
                    var endColumns = new int[count];
                    method.GetSequencePoints(offsets, documents, lines, columns, endLines, endColumns);
                    for (var index = 0; index < count; index++)
                        list.Add(new SequencePoint { Offset = (uint)offsets[index], File = documents[index]?.URL ?? "", Line = lines[index] });
                }
            }
            catch (Exception)
            {
                // A method without symbols, such as one the compiler made.
            }
            var result = list.OrderBy(point => point.Offset).ToArray();
            points[token] = result;
            return result;
        }

        // The statement the offset is in, and where the next one begins.
        public bool Locate(uint token, uint offset, out SequencePoint point, out uint end)
        {
            var all = PointsOf(token);
            point = default(SequencePoint);
            end = uint.MaxValue;
            var found = -1;
            for (var index = 0; index < all.Length && all[index].Offset <= offset; index++)
                found = index;
            if (found < 0)
                return false;
            point = all[found];
            if (found + 1 < all.Length)
                end = all[found + 1].Offset;
            return true;
        }

        // Where a breakpoint of the line goes: the first statement at the line or, when none begins
        // there, at the nearest line after it in the same method.
        public bool Find(string file, int line, out uint token, out uint offset)
        {
            token = offset = 0;
            if (!HasSymbols || metadata == null)
                return false;
            if (methodsOfFile == null)
            {
                methodsOfFile = new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);
                foreach (var handle in metadata.MethodDefinitions)
                {
                    var method = (uint)MetadataTokens.GetToken(handle);
                    foreach (var name in PointsOf(method).Where(point => !point.Hidden).Select(point => Normal(point.File)).Distinct())
                    {
                        if (!methodsOfFile.TryGetValue(name, out var list))
                            methodsOfFile[name] = list = new List<uint>();
                        list.Add(method);
                    }
                }
            }
            if (!methodsOfFile.TryGetValue(Normal(file), out var methods))
                return false;
            var best = int.MaxValue;
            foreach (var method in methods)
            {
                var own = PointsOf(method).Where(point => !point.Hidden && Normal(point.File) == Normal(file)).ToArray();
                if (own.Length == 0 || line < own.Min(point => point.Line) || line > own.Max(point => point.Line))
                    continue;
                foreach (var point in own.Where(point => point.Line >= line).OrderBy(point => point.Line).ThenBy(point => point.Offset).Take(1))
                {
                    // The innermost method wins: a lambda inside the method that holds it.
                    if (point.Line < best)
                    {
                        best = point.Line;
                        token = method;
                        offset = point.Offset;
                    }
                }
            }
            return best != int.MaxValue;
        }

        private static string Normal(string file)
        {
            try
            {
                return System.IO.Path.GetFullPath(file).ToLowerInvariant();
            }
            catch (Exception)
            {
                return file.ToLowerInvariant();
            }
        }

        public string MethodName(uint token)
        {
            try
            {
                var method = metadata.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.Handle((int)token));
                return TypeName(method.GetDeclaringType()) + "." + metadata.GetString(method.Name);
            }
            catch (Exception)
            {
                return "0x" + token.ToString("X8");
            }
        }

        public string TypeName(uint token)
        {
            try
            {
                return TypeName((TypeDefinitionHandle)MetadataTokens.Handle((int)token));
            }
            catch (Exception)
            {
                return "0x" + token.ToString("X8");
            }
        }

        private string TypeName(TypeDefinitionHandle handle)
        {
            var type = metadata.GetTypeDefinition(handle);
            var name = metadata.GetString(type.Name);
            var outer = type.GetDeclaringType();
            if (!outer.IsNil)
                return TypeName(outer) + "." + name;
            var space = metadata.GetString(type.Namespace);
            return space.Length > 0 ? space + "." + name : name;
        }

        // The names of the arguments, the first being "this" where there is one.
        public List<string> ArgumentNames(uint token)
        {
            var names = new List<string>();
            try
            {
                var method = metadata.GetMethodDefinition((MethodDefinitionHandle)MetadataTokens.Handle((int)token));
                if ((method.Attributes & MethodAttributes.Static) == 0)
                    names.Add("this");
                var start = names.Count;
                foreach (var handle in method.GetParameters())
                {
                    var parameter = metadata.GetParameter(handle);
                    if (parameter.SequenceNumber == 0)
                        continue;
                    while (names.Count < start + parameter.SequenceNumber)
                        names.Add("arg" + (names.Count - start));
                    names[start + parameter.SequenceNumber - 1] = metadata.GetString(parameter.Name);
                }
            }
            catch (Exception)
            {
            }
            return names;
        }

        // The local variables that exist at the offset: the number of each and its name.
        public List<KeyValuePair<int, string>> Locals(uint token, uint offset)
        {
            var result = new List<KeyValuePair<int, string>>();
            try
            {
                if (portable != null)
                {
                    foreach (var handle in portable.GetLocalScopes((MethodDefinitionHandle)MetadataTokens.Handle((int)token)))
                    {
                        var scope = portable.GetLocalScope(handle);
                        if (offset < scope.StartOffset || offset >= scope.EndOffset)
                            continue;
                        foreach (var variable in scope.GetLocalVariables().Select(portable.GetLocalVariable))
                        {
                            if ((variable.Attributes & LocalVariableAttributes.DebuggerHidden) == 0)
                                result.Add(new KeyValuePair<int, string>(variable.Index, portable.GetString(variable.Name)));
                        }
                    }
                }
                else if (windows != null)
                {
                    Collect(windows.GetMethod(new SymbolToken((int)token)).RootScope, offset, result);
                }
            }
            catch (Exception)
            {
            }
            return result.Where(pair => !pair.Value.StartsWith("CS$") && !pair.Value.StartsWith("<")).OrderBy(pair => pair.Key).ToList();
        }

        private static void Collect(ISymbolScope scope, uint offset, List<KeyValuePair<int, string>> result)
        {
            if (scope == null)
                return;
            foreach (var variable in scope.GetLocals())
                result.Add(new KeyValuePair<int, string>(variable.AddressField1, variable.Name));
            foreach (var child in scope.GetChildren())
            {
                if (offset >= (uint)child.StartOffset && offset <= (uint)child.EndOffset)
                    Collect(child, offset, result);
            }
        }

        // The fields each object of the type has, by token: not the static ones. What the compiler
        // keeps a property in, <Name>k__BackingField, goes by the name of the property.
        public List<KeyValuePair<uint, string>> InstanceFields(uint typeToken)
        {
            var result = new List<KeyValuePair<uint, string>>();
            if (metadata == null)
                return result;
            try
            {
                var type = metadata.GetTypeDefinition((TypeDefinitionHandle)MetadataTokens.Handle((int)typeToken));
                foreach (var handle in type.GetFields())
                {
                    var field = metadata.GetFieldDefinition(handle);
                    if ((field.Attributes & FieldAttributes.Static) != 0)
                        continue;
                    var name = metadata.GetString(field.Name);
                    if (name.StartsWith("<", StringComparison.Ordinal) && name.EndsWith(">k__BackingField", StringComparison.Ordinal))
                        name = name.Substring(1, name.Length - 17);
                    result.Add(new KeyValuePair<uint, string>((uint)MetadataTokens.GetToken(handle), name));
                }
            }
            catch (Exception)
            {
            }
            return result;
        }

        // The full name of the class the type derives from; its token too when it is in this
        // module, else 0. null when there is none or it cannot be told.
        public string BaseOf(uint typeToken, out uint baseToken)
        {
            baseToken = 0;
            if (metadata == null)
                return null;
            try
            {
                var parent = metadata.GetTypeDefinition((TypeDefinitionHandle)MetadataTokens.Handle((int)typeToken)).BaseType;
                if (parent.IsNil)
                    return null;
                // Of List<int> the class is List`1, whose fields are what is looked for.
                if (parent.Kind == HandleKind.TypeSpecification)
                {
                    var reader = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                    if (reader.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                        return null;
                    reader.ReadSignatureTypeCode();
                    parent = reader.ReadTypeHandle();
                }
                if (parent.Kind == HandleKind.TypeDefinition)
                {
                    baseToken = (uint)MetadataTokens.GetToken(parent);
                    return TypeName((TypeDefinitionHandle)parent);
                }
                if (parent.Kind != HandleKind.TypeReference)
                    return null;
                var reference = metadata.GetTypeReference((TypeReferenceHandle)parent);
                var name = metadata.GetString(reference.Name);
                if (reference.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    var outer = metadata.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope);
                    var outerSpace = metadata.GetString(outer.Namespace);
                    return (outerSpace.Length > 0 ? outerSpace + "." : "") + metadata.GetString(outer.Name) + "." + name;
                }
                var space = metadata.GetString(reference.Namespace);
                return space.Length > 0 ? space + "." + name : name;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private Dictionary<string, uint> typesByName;

        // The token of a type of this module by its full name.
        public bool FindType(string typeName, out uint typeToken)
        {
            typeToken = 0;
            if (metadata == null)
                return false;
            lock (points)
            {
                if (typesByName == null)
                {
                    typesByName = new Dictionary<string, uint>();
                    foreach (var handle in metadata.TypeDefinitions)
                    {
                        try
                        {
                            typesByName[TypeName(handle)] = (uint)MetadataTokens.GetToken(handle);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                return typesByName.TryGetValue(typeName, out typeToken);
            }
        }

        // The token of a type by its full name, and of a field of it: for the message of an exception.
        public bool FindField(string typeName, string fieldName, out uint typeToken, out uint fieldToken)
        {
            typeToken = fieldToken = 0;
            if (metadata == null)
                return false;
            foreach (var handle in metadata.TypeDefinitions)
            {
                if (TypeName(handle) != typeName)
                    continue;
                foreach (var field in metadata.GetTypeDefinition(handle).GetFields())
                {
                    if (metadata.GetString(metadata.GetFieldDefinition(field).Name) == fieldName)
                    {
                        typeToken = (uint)MetadataTokens.GetToken(handle);
                        fieldToken = (uint)MetadataTokens.GetToken(field);
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
