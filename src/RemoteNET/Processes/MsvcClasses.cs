using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;

namespace RemoteNET.Processes
{
    /// <summary>
    /// Recognizes programs with C++ classes in the format of Microsoft's compiler, by what is in their files.
    /// A loaded VCRUNTIME140.dll says little: C and Rust programs use it as well, and programs that have it built in don't show it.
    /// </summary>
    internal static class MsvcClasses
    {
        private static readonly ConcurrentDictionary<(string, DateTime), bool> _known = new();
        /// <summary>Programs with classes in a library. Browsers have processes that don't show their libraries, but are the same program</summary>
        private static readonly ConcurrentDictionary<string, bool> _programs = new(StringComparer.OrdinalIgnoreCase);
        private static readonly string _windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";

        public static bool AreIn(Process process)
        {
            string exe = process.MainModule?.FileName;
            if (exe == null)
                return false;
            if (_programs.ContainsKey(exe) || AreIn(exe))
                return true;
            // Many programs are a small exe, with everything in libraries next to it
            string folder = Path.GetDirectoryName(exe) + "\\";
            if (folder.StartsWith(_windows, StringComparison.OrdinalIgnoreCase))
                return false;
            bool found = process.Modules.Cast<ProcessModule>().Select(m => m.FileName)
                .Where(f => f != null && f != exe && f.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && !IsRuntime(Path.GetFileName(f)))
                .Any(AreIn);
            if (found)
                _programs[exe] = true;
            return found;
        }

        /// <summary>The C++ library itself has classes, whoever uses it</summary>
        private static bool IsRuntime(string file) => IsCppLibrary(file) || file.StartsWith("vcruntime", StringComparison.OrdinalIgnoreCase)
            || file.StartsWith("concrt", StringComparison.OrdinalIgnoreCase) || file.StartsWith("ucrtbase", StringComparison.OrdinalIgnoreCase);

        private static bool IsCppLibrary(string file) => file.StartsWith("msvcp", StringComparison.OrdinalIgnoreCase);

        internal static bool AreIn(string file)
        {
            try
            {
                return _known.GetOrAdd((file, File.GetLastWriteTimeUtc(file)), _ => Look(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
            {
                return false;
            }
        }

        private static bool Look(string file)
        {
            using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using PEReader reader = new(stream);
            PEHeaders headers = reader.PEHeaders;
            if (headers.PEHeader == null)
                return false;
            return Imports(reader).Any(IsCppLibrary)
                   || headers.SectionHeaders.Where(s => s.Name == ".data" && s.SizeOfRawData > 0).Any(s => HasOwnClass(stream, s.PointerToRawData, s.SizeOfRawData));
        }

        private static IEnumerable<string> Imports(PEReader reader)
        {
            DirectoryEntry table = reader.PEHeaders.PEHeader.ImportTableDirectory;
            if (table.RelativeVirtualAddress == 0)
                yield break;
            for (int at = table.RelativeVirtualAddress; ; at += 20)
            {
                BlobReaderAt entry = new(reader, at + 12);
                int name = entry.Int32();
                if (name == 0)
                    yield break;
                yield return new BlobReaderAt(reader, name).Text();
            }
        }

        private readonly struct BlobReaderAt
        {
            private readonly PEMemoryBlock _block;
            public BlobReaderAt(PEReader reader, int address) => _block = reader.GetSectionData(address);
            public int Int32() => _block.Length < 4 ? 0 : _block.GetReader().ReadInt32();

            public string Text()
            {
                var bytes = _block.GetReader();
                StringBuilder text = new();
                while (bytes.RemainingBytes > 0 && text.Length < 260 && bytes.ReadByte() is > 0 and var letter)
                    text.Append((char)letter);
                return text.ToString();
            }
        }

        /// <summary>
        /// Looks for names of classes, like ".?AVOrder@shop@@", in the records that the compiler writes for each class with
        /// virtual methods. The runtime brings some of its own (type_info, std::exception), also to programs that aren't C++
        /// </summary>
        private static bool HasOwnClass(FileStream stream, int start, int size)
        {
            const int part = 1 << 20, overlap = 300;
            byte[] buffer = new byte[part + overlap];
            ReadOnlySpan<byte> classes = ".?AV"u8;
            for (int done = 0; done < size; done += part)
            {
                stream.Position = start + (long)done;
                int read = stream.ReadAtLeast(buffer.AsSpan(0, Math.Min(buffer.Length, size - done)), 1, false);
                while (read < Math.Min(buffer.Length, size - done))
                {
                    int more = stream.Read(buffer, read, Math.Min(buffer.Length, size - done) - read);
                    if (more == 0)
                        break;
                    read += more;
                }
                ReadOnlySpan<byte> rest = buffer.AsSpan(0, read);
                for (int at = rest.IndexOf(classes); at >= 0; at = rest.IndexOf(classes))
                {
                    rest = rest.Slice(at + classes.Length);
                    int end = rest.IndexOf((byte)0);
                    if (end < 0)
                        break;
                    string name = Encoding.ASCII.GetString(rest.Slice(0, end));
                    if (name.EndsWith("@@") && name != "type_info@@" && !name.EndsWith("@std@@") && !name.EndsWith("@__crt@@"))
                        return true;
                }
            }
            return false;
        }
    }
}
