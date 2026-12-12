using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;

namespace ShotBrowser
{
    internal static class SteamAppNames
    {
        // Steam's 2024 file deduplicates KV keys in a trailing table. Older files store keys inline.
        private const uint Inline = 0x07564427, InlineWithHash = 0x07564428, Indexed = 0x07564429, Sharded = 0x0756442A;
        private const int MaxBlock = 64 * 1024 * 1024;
        private enum Section { Root, App, Common, Localized, Other }

        public static Dictionary<string, string> Read(string steamRoot, IEnumerable<string> ids)
        {
            var names = new Dictionary<string, string>();
            if (string.IsNullOrWhiteSpace(steamRoot) || ids == null) return names;
            var wanted = new HashSet<uint>();
            foreach (string text in ids)
            {
                uint id;
                if (uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0)
                    wanted.Add(id);
            }
            if (wanted.Count == 0) return names;
            string cache = Path.Combine(steamRoot, "appcache");
            ReadFile(Path.Combine(cache, "appinfo.vdf"), delegate(BinaryReader r) { ReadMonolithic(r, wanted, names); });
            if (wanted.Count != names.Count && Directory.Exists(Path.Combine(cache, "appinfo")))
            {
                foreach (int shard in wanted.Where(id => !names.ContainsKey(IdText(id))).Select(ShardFor).Distinct().ToArray())
                {
                    string filename = "appinfo_" + shard.ToString("x2", CultureInfo.InvariantCulture) + ".vdf";
                    ReadFile(Path.Combine(cache, "appinfo", filename), delegate(BinaryReader r) { ReadShard(r, shard, wanted, names); });
                }
            }
            return names;
        }

        private static string IdText(uint id) { return id.ToString(CultureInfo.InvariantCulture); }

        private static int ShardFor(uint id)
        {
            unchecked
            {
                id = (id ^ (id >> 16)) * 0x85ebca6bU;
                id = (id ^ (id >> 13)) * 0xc2b2ae35U;
                return (int)((id ^ (id >> 16)) & 255);
            }
        }

        private static void ReadFile(string file, Action<BinaryReader> parse)
        {
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream)) parse(reader);
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
        }

        private static void ReadMonolithic(BinaryReader reader, HashSet<uint> wanted, Dictionary<string, string> names)
        {
            Stream file = reader.BaseStream;
            uint magic = reader.ReadUInt32();
            if (magic != Inline && magic != InlineWithHash && magic != Indexed) return;
            reader.ReadUInt32(); // universe
            long recordsEnd = file.Length;
            string[] keys = null;
            if (magic == Indexed)
            {
                recordsEnd = reader.ReadInt64();
                if (recordsEnd < 16 || recordsEnd > file.Length - 4) return;
                file.Position = recordsEnd;
                uint count = reader.ReadUInt32();
                keys = ReadKeys(reader, count, file.Length - file.Position);
                file.Position = 16;
            }
            int metadataSize = magic == Inline ? 40 : 60;
            while (file.Position <= recordsEnd - 4)
            {
                uint id = reader.ReadUInt32();
                if (id == 0 || file.Position > recordsEnd - 4) return;
                uint size = reader.ReadUInt32();
                long next = file.Position + size;
                if (next > recordsEnd) return;
                if (wanted.Contains(id) && size > metadataSize && size - metadataSize <= MaxBlock)
                {
                    file.Position += metadataSize;
                    SaveName(reader, next - file.Position, keys, id, names);
                }
                file.Position = next;
            }
        }

        private static void ReadShard(BinaryReader reader, int shard, HashSet<uint> wanted, Dictionary<string, string> names)
        {
            Stream file = reader.BaseStream;
            if (reader.ReadUInt32() != Sharded) return;
            reader.ReadUInt32();
            if (reader.ReadUInt32() != shard || reader.ReadUInt32() != 256) return;
            uint appCount = reader.ReadUInt32(), indexSize = reader.ReadUInt32();
            uint keyCount = reader.ReadUInt32(), keySize = reader.ReadUInt32(), dataSize = reader.ReadUInt32();
            long indexEnd = 44L + indexSize, dataStart = indexEnd + keySize;
            if (dataStart + dataSize > file.Length || appCount > indexSize / 16) return;
            file.Position = indexEnd;
            string[] keys = ReadKeys(reader, keyCount, keySize);
            file.Position = 44; // header ends after the two CRC fields
            for (uint i = 0; i < appCount; i++)
            {
                if (file.Position > indexEnd - 16) return;
                uint id = reader.ReadUInt32(), offset = reader.ReadUInt32(), length = reader.ReadUInt32();
                uint summarySize = reader.ReadUInt32();
                long next = file.Position + summarySize;
                if (next > indexEnd) return;
                if (wanted.Contains(id) && length > 20 && length - 20 <= MaxBlock && (long)offset + length <= dataSize)
                {
                    file.Position = dataStart + offset + 20; // binary SHA-1 precedes the KV tree
                    SaveName(reader, length - 20, keys, id, names);
                }
                file.Position = next;
            }
        }

        private static byte[] ReadBlock(BinaryReader reader, long length)
        {
            if (length < 0 || length > MaxBlock) throw new InvalidDataException();
            byte[] bytes = reader.ReadBytes((int)length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return bytes;
        }

        private static string[] ReadKeys(BinaryReader reader, uint count, long length)
        {
            if (count > 1000000 || count > length) throw new InvalidDataException();
            var block = new Cursor(ReadBlock(reader, length));
            var keys = new string[count];
            for (int i = 0; i < keys.Length; i++) keys[i] = block.Text(true);
            return keys;
        }

        private static void SaveName(BinaryReader reader, long length, string[] keys, uint id, Dictionary<string, string> names)
        {
            var block = new Cursor(ReadBlock(reader, length));
            // Record sizes are independent. A broken or newly introduced KV type affects only this app.
            try
            {
                string name = ReadName(block, keys, id);
                if (!string.IsNullOrWhiteSpace(name)) names[IdText(id)] = name;
            }
            catch (InvalidDataException) { }
        }

        private static string ReadName(Cursor block, string[] keys, uint id)
        {
            var stack = new Stack<Section>();
            stack.Push(Section.Root);
            string english = null, chinese = null;
            while (!block.End)
            {
                byte type = block.Byte();
                if (type == 8)
                {
                    stack.Pop();
                    if (stack.Count == 0) break;
                    continue;
                }
                Section current = stack.Peek();
                string key;
                if (keys == null) key = block.Text(current != Section.Other);
                else
                {
                    uint index = block.UInt32();
                    if (index >= keys.Length) throw new InvalidDataException();
                    key = keys[index];
                }
                if (type == 0)
                {
                    if (stack.Count >= 128) throw new InvalidDataException();
                    Section child = Section.Other;
                    if (current == Section.Root && key == "appinfo") child = Section.App;
                    else if ((current == Section.App || current == Section.Root) && key == "common") child = Section.Common;
                    else if (current == Section.Common && key == "name_localized") child = Section.Localized;
                    stack.Push(child);
                    continue;
                }
                if (type == 1 || type == 5)
                {
                    bool title = current == Section.Common && key == "name";
                    bool localized = current == Section.Localized && key == "schinese";
                    string text = type == 1 ? block.Text(title || localized) : block.WideText(title || localized);
                    if (text != null && text.Length <= 1024 && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl))
                    {
                        if (localized) chinese = text.Trim();
                        if (title) english = text.Trim();
                    }
                }
                else if (type == 2 && current == Section.App && key == "appid")
                {
                    if (block.UInt32() != id) return null;
                }
                else if (type == 2 || type == 3 || type == 4 || type == 6) block.Skip(4);
                else if (type == 7 || type == 10) block.Skip(8);
                else throw new InvalidDataException();
            }
            return stack.Count == 0 ? chinese ?? english : null;
        }

        private sealed class Cursor
        {
            private readonly byte[] bytes;
            private int pos;
            public Cursor(byte[] data) { bytes = data; }
            public bool End { get { return pos == bytes.Length; } }
            public void Skip(int n)
            {
                if (n > bytes.Length - pos) throw new InvalidDataException();
                pos += n;
            }
            public byte Byte() { Skip(1); return bytes[pos - 1]; }
            public uint UInt32() { Skip(4); return BitConverter.ToUInt32(bytes, pos - 4); }
            public string Text(bool decode)
            {
                int start = pos;
                int end = Array.IndexOf(bytes, (byte)0, start);
                if (end < 0) throw new InvalidDataException();
                pos = end + 1;
                return decode ? Encoding.UTF8.GetString(bytes, start, end - start) : null;
            }
            public string WideText(bool decode)
            {
                int start = pos;
                do { Skip(2); } while (bytes[pos - 1] != 0 || bytes[pos - 2] != 0);
                return decode ? Encoding.Unicode.GetString(bytes, start, pos - start - 2) : null;
            }
        }
    }
}
