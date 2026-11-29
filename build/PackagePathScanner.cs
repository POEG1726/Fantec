using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Fantec.Build
{
    public static class PackagePathScanner
    {
        public static void UseBareAppHostPdbName(string file)
        {
            // The SDK copies the prebuilt apphost's CodeView record into the product executable.
            var bytes = File.ReadAllBytes(file);
            var pe = BitConverter.ToInt32(bytes, 0x3c);
            if (BitConverter.ToUInt32(bytes, pe) != 0x00004550)
                throw new InvalidDataException("Invalid apphost PE signature.");
            var optional = pe + 24;
            var magic = BitConverter.ToUInt16(bytes, optional);
            if (magic != 0x20b && magic != 0x10b)
                throw new InvalidDataException("Invalid apphost PE optional header.");
            var directories = optional + (magic == 0x20b ? 112 : 96);
            var debugRva = BitConverter.ToUInt32(bytes, directories + 6 * 8);
            var debugSize = BitConverter.ToUInt32(bytes, directories + 6 * 8 + 4);
            if (debugRva == 0 || debugSize == 0) return;

            var sections = optional + BitConverter.ToUInt16(bytes, pe + 20);
            var sectionCount = BitConverter.ToUInt16(bytes, pe + 6);
            var debugOffset = -1;
            for (var i = 0; i < sectionCount; i++)
            {
                var section = sections + i * 40;
                var address = BitConverter.ToUInt32(bytes, section + 12);
                var size = BitConverter.ToUInt32(bytes, section + 16);
                if (debugRva < address || debugRva - address >= size) continue;
                debugOffset = checked((int)(BitConverter.ToUInt32(bytes, section + 20) + debugRva - address));
                break;
            }
            if (debugOffset < 0 || debugSize % 28 != 0 || debugOffset + debugSize > bytes.Length)
                throw new InvalidDataException("Invalid apphost PE debug directory.");

            var changed = false;
            for (var entry = debugOffset; entry < debugOffset + debugSize; entry += 28)
            {
                if (BitConverter.ToUInt32(bytes, entry + 12) != 2) continue; // CodeView
                var size = BitConverter.ToInt32(bytes, entry + 16);
                var data = BitConverter.ToInt32(bytes, entry + 24);
                if (data < 0 || size <= 24 || size > bytes.Length - data ||
                    BitConverter.ToUInt32(bytes, data) != 0x53445352) // RSDS
                    throw new InvalidDataException("Invalid apphost CodeView record.");
                var start = data + 24;
                var end = Array.IndexOf(bytes, (byte)0, start, size - 24);
                if (end < 0) throw new InvalidDataException("Unterminated apphost PDB path.");
                var name = start;
                for (var i = start; i < end; i++)
                    if (bytes[i] == (byte)'\\' || bytes[i] == (byte)'/') name = i + 1;
                if (name == start) continue;
                if (BitConverter.ToUInt32(bytes, optional + 64) != 0 ||
                    BitConverter.ToUInt32(bytes, directories + 4 * 8) != 0)
                    throw new InvalidDataException("Cannot change CodeView data in a checksummed or signed apphost.");
                var length = end - name;
                if (length == 0) throw new InvalidDataException("Missing apphost PDB filename.");
                Array.Copy(bytes, name, bytes, start, length);
                Array.Clear(bytes, start + length, size - 24 - length);
                Array.Copy(BitConverter.GetBytes(24 + length + 1), 0, bytes, entry + 16, 4);
                changed = true;
            }
            if (changed) File.WriteAllBytes(file, bytes);
        }

        public static string FindEncoding(string file, string[] roots)
        {
            var spellings = roots.SelectMany(root => new[]
            {
                root, root.Replace('\\', '/'), root.Replace("\\", "\\\\")
            }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var bytes = File.ReadAllBytes(file);
            if (ContainsPath(Encoding.UTF8.GetString(bytes), spellings))
                return "UTF-8";

            // Binary strings need not start at an even byte offset.
            if (ContainsUtf16(bytes, Encoding.Unicode, spellings))
                return "UTF-16LE";
            if (ContainsUtf16(bytes, Encoding.BigEndianUnicode, spellings))
                return "UTF-16BE";
            return null;
        }

        private static bool ContainsUtf16(byte[] bytes, Encoding encoding, string[] spellings)
        {
            for (var offset = 0; offset < 2 && offset < bytes.Length; offset++)
            {
                var count = (bytes.Length - offset) & ~1;
                if (ContainsPath(encoding.GetString(bytes, offset, count), spellings))
                    return true;
            }

            return false;
        }

        private static bool ContainsPath(string text, string[] spellings)
        {
            return spellings.Any(path => text.IndexOf(path, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }
}
