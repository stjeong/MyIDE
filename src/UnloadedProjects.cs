using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace MyIDE;

// The projects of a solution that are unloaded: .myide\unloaded_projects.json beside the solution,
// one list for each solution file of the directory.
internal static class UnloadedProjects
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static string SettingsPath(string solutionPath) =>
        Path.Combine(Path.GetDirectoryName(solutionPath)!, ".myide", "unloaded_projects.json");

    // null: nothing is saved for the solution yet.
    public static HashSet<Guid>? Read(string solutionPath)
    {
        try
        {
            return ReadFile(SettingsPath(solutionPath)).TryGetValue(Path.GetFileName(solutionPath), out var ids)
                ? ids.Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty)
                    .Where(id => id != Guid.Empty).ToHashSet()
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read the unloaded projects: {0}", error.Message);
            return null;
        }
    }

    public static bool Save(string solutionPath, IEnumerable<Guid> projects)
    {
        var path = SettingsPath(solutionPath);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Dictionary<string, string[]> all;
            try { all = ReadFile(path); }
            catch (JsonException) { all = new(StringComparer.OrdinalIgnoreCase); }
            all[Path.GetFileName(solutionPath)] = projects.Select(id => id.ToString("D")).Order().ToArray();
            all[NativeKey(solutionPath)] = [];
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(all, Json));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save the unloaded projects: {0}", error.Message);
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    private static string NativeKey(string solutionPath) => Path.GetFileName(solutionPath) + "|native";

    // Whether what is saved for the solution was saved when its C++ projects were part of the tree.
    // Before that they were not, so what Visual Studio has unloaded of them was never taken over.
    public static bool KnowsNative(string solutionPath)
    {
        try
        {
            return ReadFile(SettingsPath(solutionPath)).ContainsKey(NativeKey(solutionPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    private static Dictionary<string, string[]> ReadFile(string path)
    {
        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path)) is { } entries)
        {
            foreach (var (solution, ids) in entries)
                result[solution] = ids ?? [];
        }
        return result;
    }

    // What Visual Studio keeps unloaded for the solution: the "ProjectId=<GUID>" records of the stream
    // UnloadedProjectsOne in .vs\<solution name>\v<version>\.suo, of the version written last.
    // Empty when Visual Studio has nothing; null when its file could not be read, to try again later.
    public static HashSet<Guid>? ReadVisualStudio(string solutionPath)
    {
        try
        {
            var settings = Path.Combine(Path.GetDirectoryName(solutionPath)!, ".vs", Path.GetFileNameWithoutExtension(solutionPath));
            if (!Directory.Exists(settings))
                return [];
            var file = Directory.EnumerateDirectories(settings, "v*")
                .Select(directory => new FileInfo(Path.Combine(directory, ".suo")))
                .Where(candidate => candidate.Exists)
                .OrderByDescending(candidate => candidate.LastWriteTimeUtc).FirstOrDefault();
            if (file is null)
                return [];

            byte[] bytes;
            using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            return CompoundFile.ReadStream(bytes, "UnloadedProjectsOne") is { } records ? ProjectIds(records) : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not read the Visual Studio solution options: {0}", error.Message);
            return null;
        }
        catch (InvalidDataException error)
        {
            Trace.TraceWarning("The Visual Studio solution options are not a compound file: {0}", error.Message);
            return [];
        }
    }

    // The name is UTF-16; the GUID after it is 16 bytes marked as a CLSID (72), or text.
    internal static HashSet<Guid> ProjectIds(byte[] records)
    {
        const int Clsid = 72;
        var found = new HashSet<Guid>();
        var key = Encoding.Unicode.GetBytes("ProjectId=");
        var data = records.AsSpan();
        for (var at = data.IndexOf(key); at >= 0;)
        {
            var value = data[(at + key.Length)..];
            if (value.Length >= 18 && BinaryPrimitives.ReadUInt16LittleEndian(value) == Clsid)
                found.Add(new Guid(value.Slice(2, 16)));
            else
            {
                var text = Encoding.Unicode.GetString(value[..Math.Min(value.Length, 76)]);
                if (text.Length >= 38 && Guid.TryParse(text[..38], out var braced))
                    found.Add(braced);
                else if (text.Length >= 36 && Guid.TryParse(text[..36], out var plain))
                    found.Add(plain);
            }
            var next = value.IndexOf(key);
            at = next < 0 ? -1 : at + key.Length + next;
        }
        return found;
    }
}

// Reads a stream of an OLE compound file (MS-CFB), as a .suo is.
internal static class CompoundFile
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint MaximumRegular = 0xFFFFFFFA;

    // null: the file has no stream of that name.
    public static byte[]? ReadStream(byte[] file, string name)
    {
        ReadOnlySpan<byte> signature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
        if (file.Length < 512 || !file.AsSpan(0, 8).SequenceEqual(signature))
            throw new InvalidDataException("No compound file signature.");

        var sectorShift = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(30));
        var miniShift = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(32));
        if (sectorShift is < 9 or > 16 || miniShift >= sectorShift)
            throw new InvalidDataException("Unexpected sector size.");
        var sectorSize = 1 << sectorShift;
        var firstDirectory = U32(file, 48);
        var miniCutoff = U32(file, 56);
        var firstMiniFat = U32(file, 60);
        var firstDifat = U32(file, 68);

        ReadOnlySpan<byte> Sector(uint number)
        {
            var offset = ((long)number + 1) << sectorShift;
            if (number > MaximumRegular || offset + sectorSize > file.Length)
                throw new InvalidDataException("A sector is outside the file.");
            return file.AsSpan((int)offset, sectorSize);
        }

        // The sectors that hold the allocation table: 109 in the header, the rest in a chain.
        var fatSectors = new List<uint>();
        for (var index = 0; index < 109; index++)
        {
            if (U32(file, 76 + index * 4) is var sector && sector <= MaximumRegular)
                fatSectors.Add(sector);
        }
        var seen = new HashSet<uint>();
        for (var next = firstDifat; next <= MaximumRegular && seen.Add(next);)
        {
            var sector = Sector(next);
            for (var offset = 0; offset < sectorSize - 4; offset += 4)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(sector[offset..]) is var entry && entry <= MaximumRegular)
                    fatSectors.Add(entry);
            }
            next = BinaryPrimitives.ReadUInt32LittleEndian(sector[(sectorSize - 4)..]);
        }
        var fat = new uint[fatSectors.Count * (sectorSize / 4)];
        for (var index = 0; index < fatSectors.Count; index++)
        {
            var sector = Sector(fatSectors[index]);
            for (var entry = 0; entry < sectorSize / 4; entry++)
                fat[index * (sectorSize / 4) + entry] = BinaryPrimitives.ReadUInt32LittleEndian(sector[(entry * 4)..]);
        }

        byte[] Chain(uint start, long? size = null)
        {
            using var data = new MemoryStream();
            var visited = new HashSet<uint>();
            for (var sector = start; sector != EndOfChain; sector = fat[sector])
            {
                if (sector >= fat.Length || !visited.Add(sector))
                    throw new InvalidDataException("A sector chain is broken.");
                data.Write(Sector(sector));
            }
            if (size is { } length)
            {
                if (length > data.Length)
                    throw new InvalidDataException("A stream is longer than its sectors.");
                data.SetLength(length);
            }
            return data.ToArray();
        }

        var directory = Chain(firstDirectory);
        if (directory.Length < 128)
            throw new InvalidDataException("No directory.");
        // The root entry is the first; its stream holds the small streams.
        var major = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(26));
        long Size(int entry) => major >= 4 ? (long)BinaryPrimitives.ReadUInt64LittleEndian(directory.AsSpan(entry + 120))
            : U32(directory, entry + 120);

        for (var entry = 128; entry + 128 <= directory.Length; entry += 128)
        {
            const int Stream = 2;
            var nameBytes = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(entry + 64));
            if (directory[entry + 66] != Stream || nameBytes is < 2 or > 64 ||
                Encoding.Unicode.GetString(directory, entry, nameBytes - 2) != name)
                continue;

            var start = U32(directory, entry + 116);
            var size = Size(entry);
            if (size == 0)
                return [];
            if (size >= miniCutoff)
                return Chain(start, size);

            var miniFat = Chain(firstMiniFat);
            var miniStream = Chain(U32(directory, 116), Size(0));
            var miniSize = 1 << miniShift;
            var result = new byte[size];
            var written = 0;
            var visited = new HashSet<uint>();
            for (var sector = start; written < size; sector = BinaryPrimitives.ReadUInt32LittleEndian(miniFat.AsSpan((int)sector * 4)))
            {
                var offset = (long)sector * miniSize;
                if (sector > MaximumRegular || (long)sector * 4 + 4 > miniFat.Length || offset >= miniStream.Length || !visited.Add(sector))
                    throw new InvalidDataException("A small sector chain is broken.");
                var count = (int)Math.Min(Math.Min(miniSize, size - written), miniStream.Length - offset);
                miniStream.AsSpan((int)offset, count).CopyTo(result.AsSpan(written));
                written += count;
                if (count < miniSize && written < size)
                    throw new InvalidDataException("A small stream is longer than its sectors.");
            }
            return result;
        }
        return null;
    }

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
}
