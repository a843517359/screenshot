using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ShotBrowser
{
    public static class ImportedLibrary
    {
        public static string Root
        {
            get { return @"D:\MY\游戏相关\游戏相册\26.12\整理中"; }
        }

        public static string LegacyRoot
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShotBrowser", "Imports"); }
        }

        private const string Metadata = "capture.info";
        private const int Version = 3;
        private static readonly Regex RecordId = new Regex("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
        private static readonly Regex SteamStamp = new Regex("^[0-9]{14}_[0-9]+$", RegexOptions.CultureInvariant);

        private sealed class Record
        {
            public Shot Shot;
            public string Stem, Extension, Account;
        }

        public static bool Add(string root, ImportPlatform platform, ImportItem item)
        {
            string published;
            return Add(root, platform, item, ArchivedRecords(root, platform), out published);
        }

        internal static ILookup<string, string> ArchivedRecords(string root, ImportPlatform platform)
        {
            string label = PlatformName(platform);
            return GalleryArchive.ImportedFiles(root, label)
                .Select(Path.GetDirectoryName).Where(d => RecordId.IsMatch(Path.GetFileName(d)))
                .ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        }

        internal static bool Add(string root, ImportPlatform platform, ImportItem item,
            ILookup<string, string> archived, out string publishedImage)
        {
            publishedImage = null;
            if (item == null) throw new ArgumentNullException("item");
            string library = FullPath(root);
            string source = FullPath(item.Source);
            if (source.StartsWith(library.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            string label = PlatformName(platform);
            string extension = Path.GetExtension(source).ToLowerInvariant();
            if (extension == ".jpeg") extension = ".jpg";
            if (!Supported(label, extension)) throw new InvalidDataException("不支持此平台的图片格式。");
            CheckField(item.GameId);
            CheckField(item.GameName);
            CheckField(item.Stem);
            if (item.Account == null || (item.Account.Length > 0 && !Regex.IsMatch(item.Account, "^[0-9]{1,10}$")))
                throw new InvalidDataException("Steam 账号无效。");
            if (!FileActions.IsRegularFile(source)) throw new FileNotFoundException("找不到要导入的图片。", source);

            string folder = Path.Combine(library, label);
            RealDirectory(folder, true);
            string stage = Path.Combine(folder, ".pending-" + Guid.NewGuid().ToString("N"));
            RealDirectory(stage, true);
            string filename = Path.GetFileName(source);
            string image = Path.Combine(stage, filename);
            bool published = false;
            try
            {
                string id, legacyId;
                using (var input = File.OpenRead(source))
                {
                    if (!FileActions.IsRegularFile(source)) throw new IOException("图片路径已变更。");
                    if (item.SourceLength >= 0 && (input.Length != item.SourceLength || File.GetLastWriteTimeUtc(source) != item.ModifiedUtc))
                        throw new IOException("图片在预览后发生变化，请重新选择来源。");
                    ValidateImage(input, extension);
                    // Windows copies timestamps and named streams together with the image.
                    // Keep the source open against changes while publishing the verified copy.
                    File.Copy(source, image, false);
                    using (var copy = File.OpenRead(image))
                    using (var hash = SHA256.Create())
                    {
                        // Include the game so the same image can be explicitly filed under another game.
                        byte[] identity = Encoding.UTF8.GetBytes(item.GameId.ToUpperInvariant() + "\0");
                        hash.TransformBlock(identity, 0, identity.Length, null, 0);
                        var buffer = new byte[65536];
                        int count;
                        while ((count = copy.Read(buffer, 0, buffer.Length)) > 0)
                            hash.TransformBlock(buffer, 0, count, null, 0);
                        if (copy.Length != input.Length) throw new IOException("原文件读取不完整。");
                        hash.TransformFinalBlock(buffer, 0, 0);
                        legacyId = BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
                        // A second capture of the same pixels is a separate event. Older
                        // libraries used the content hash alone, so also check that key.
                        string eventKey = legacyId + "\0" + item.Taken.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            + "\0" + item.Account + "\0" + (platform == ImportPlatform.SteamDeck ? item.Stem : "");
                        using (var eventHash = SHA256.Create())
                            id = BitConverter.ToString(eventHash.ComputeHash(Encoding.UTF8.GetBytes(eventKey))).Replace("-", "").ToLowerInvariant();
                    }
                }
                using (var file = new FileStream(Path.Combine(stage, Metadata), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(file, Encoding.UTF8))
                {
                    writer.Write(Version);
                    writer.Write(item.GameId);
                    writer.Write(item.GameName);
                    writer.Write(item.Stem);
                    writer.Write(item.Taken.ToBinary());
                    writer.Write(extension);
                    writer.Write(filename);
                    writer.Write(item.Account);
                    writer.Flush();
                    file.Flush(true);
                }

                string target = Path.Combine(folder, id);
                using (var gate = new Mutex(false, @"Local\ShotBrowser.Import." + legacyId))
                {
                    try { gate.WaitOne(); } catch (AbandonedMutexException) { }
                    try
                    {
                        RealDirectory(stage, false);
                        foreach (string dir in archived[id].Concat(archived[legacyId]))
                        {
                            var copy = ReadRecord(dir, label);
                            if (SameCapture(copy, item) && FileActions.IsRegularFile(copy.Shot.Files[0]) && SameBytes(copy.Shot.Files[0], image))
                                return false; // Archived reimports always leave the source in place.
                        }
                        string legacyPath = Path.Combine(folder, legacyId);
                        if (RealDirectory(legacyPath, false) && SameCapture(ReadRecord(legacyPath, label), item))
                            target = legacyPath;
                        if (!RealDirectory(target, false))
                        {
                            Directory.Move(stage, target); // Publish complete metadata and image together.
                            published = true;
                            publishedImage = Path.Combine(target, filename);
                            return true;
                        }
                        Record old = ReadRecord(target, label);
                        if (!SameCapture(old, item) || old.Extension != extension)
                            throw new InvalidDataException("导入记录不一致，现有文件已保留。");
                        string existing = old.Shot.Files[0];
                        if (FileActions.IsRegularFile(existing))
                        {
                            if (!SameBytes(image, existing)) throw new IOException("库中的副本已被修改，请先检查现有图片。");
                            publishedImage = existing;
                            return false;
                        }
                        // The user previously recycled the image. Reimport explicitly restores the
                        // bytes to their original record; merely refreshing never re-creates files.
                        File.Move(image, existing);
                        publishedImage = existing;
                        return true;
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            finally
            {
                if (!published && RealDirectory(stage, false))
                {
                    if (FileActions.IsRegularFile(image))
                    {
                        var attributes = File.GetAttributes(image);
                        if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(image, attributes & ~FileAttributes.ReadOnly);
                        File.Delete(image);
                    }
                    string metadata = Path.Combine(stage, Metadata);
                    if (FileActions.IsRegularFile(metadata)) File.Delete(metadata);
                    Directory.Delete(stage, false);
                }
            }
        }

        public static List<Shot> Read(string root)
        {
            var records = new List<Record>();
            string library = FullPath(root);
            foreach (string label in new[] { "PS5", "Steam Deck" })
            {
                string folder = Path.Combine(library, label);
                string[] directories;
                try
                {
                    if (!RealDirectory(folder, false)) continue;
                    directories = Directory.GetDirectories(folder);
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                catch (SecurityException) { continue; }
                foreach (string dir in directories)
                {
                    if (!RecordId.IsMatch(Path.GetFileName(dir))) continue;
                    try
                    {
                        if (!RealDirectory(dir, false)) continue;
                        var record = ReadRecord(dir, label);
                        string image = record.Shot.Files[0];
                        if (FileActions.IsRegularFile(image) && new FileInfo(image).Length != 0) records.Add(record);
                    }
                    catch (IOException) { }
                    catch (InvalidDataException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (SecurityException) { }
                    catch (ArgumentException) { }
                    catch (FormatException) { }
                }
            }

            var result = new List<Shot>();
            foreach (var group in records.GroupBy(r => r.Shot.Platform == "Steam Deck" && SteamStamp.IsMatch(r.Stem)
                ? "steam|" + r.Shot.GameId + "|" + r.Stem : r.Shot.Key, StringComparer.OrdinalIgnoreCase))
            {
                var accounts = group.Select(r => r.Account).Where(a => a.Length != 0).Distinct().ToArray();
                if (accounts.Length <= 1) AddVariants(result, group.ToList(), group.Key);
                else
                    foreach (var account in group.GroupBy(r => r.Account))
                        AddVariants(result, account.ToList(), group.Key + "|" + account.Key);
            }
            return result.OrderByDescending(s => s.Taken).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();
        }

        private static bool SameCapture(Record record, ImportItem item)
        {
            return String.Equals(record.Shot.GameId, item.GameId, StringComparison.OrdinalIgnoreCase)
                && record.Shot.Taken.Ticks == item.Taken.Ticks
                && (record.Shot.Platform != "Steam Deck" || (record.Stem == item.Stem &&
                    (record.Account.Length == 0 || record.Account == item.Account)));
        }

        private static void AddVariants(List<Shot> result, List<Record> records, string key)
        {
            if (records.Count == 1 || records.Select(r => r.Extension).Distinct().Count() != records.Count ||
                records.Skip(1).Any(r => !ImageMatch.SameScene(records[0].Shot.Files[0], r.Shot.Files[0])))
            {
                result.AddRange(records.Select(r => r.Shot));
                return;
            }
            var ordered = records.OrderBy(r => Array.IndexOf(new[] { ".png", ".avif", ".jxr", ".jpg" }, r.Extension)).ToList();
            Shot combined = ordered[0].Shot;
            combined.Key = "import|" + key;
            combined.Files = ordered.Select(r => r.Shot.Files[0]).ToList();
            result.Add(combined);
        }

        internal static string RecordImagePath(string directory, string platform)
        {
            return ReadRecord(directory, platform).Shot.Files[0];
        }

        internal static string RecordGameId(string directory, string platform)
        {
            return ReadRecord(directory, platform).Shot.GameId;
        }

        private static Record ReadRecord(string directory, string platform)
        {
            string path = Path.Combine(directory, Metadata);
            if (!FileActions.IsRegularFile(path)) throw new InvalidDataException("导入信息文件缺失。");
            using (var stream = File.OpenRead(path))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                int version = reader.ReadInt32();
                if (stream.Length > 100000 || version < 1 || version > Version) throw new InvalidDataException("未知的导入记录。");
                var shot = new Shot { GameId = reader.ReadString(), GameName = reader.ReadString(), Platform = platform };
                string stem = reader.ReadString();
                shot.Taken = DateTime.FromBinary(reader.ReadInt64());
                string extension = reader.ReadString();
                string filename = version == 1 ? "capture" + extension : reader.ReadString();
                string account = version >= 3 ? reader.ReadString() : "";
                CheckField(shot.GameId);
                CheckField(shot.GameName);
                CheckField(stem);
                if (!Supported(platform, extension) || stream.Position != stream.Length ||
                    (account.Length > 0 && !Regex.IsMatch(account, "^[0-9]{1,10}$")) ||
                    String.IsNullOrWhiteSpace(filename) || filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    filename != Path.GetFileName(filename))
                    throw new InvalidDataException("导入记录格式无效。");
                string actualExtension = Path.GetExtension(filename).ToLowerInvariant();
                if ((actualExtension == ".jpeg" ? ".jpg" : actualExtension) != extension)
                    throw new InvalidDataException("导入记录中的图片后缀不符。");
                shot.Key = "import|" + platform + "|" + Path.GetFileName(directory);
                shot.Files.Add(Path.Combine(directory, filename));
                return new Record { Shot = shot, Stem = stem, Extension = extension, Account = account };
            }
        }

        private static string FullPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || path.Length < 3 ||
                path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\") || path.IndexOf(':', 2) >= 0 ||
                (path[1] == ':' ? path[2] != '\\' && path[2] != '/' : !path.StartsWith(@"\\")))
                throw new IOException("无效的导入目录或文件路径。");
            return Path.GetFullPath(path);
        }

        private static bool RealDirectory(string path, bool create)
        {
            DirectoryInfo directory = new DirectoryInfo(path);
            if (directory.Parent != null && !RealDirectory(directory.Parent.FullName, create)) return false;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException)
            {
                if (!create) return false;
                directory.Create();
                attributes = File.GetAttributes(path);
            }
            catch (DirectoryNotFoundException)
            {
                if (!create) return false;
                directory.Create();
                attributes = File.GetAttributes(path);
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("导入路径经过链接或指向普通文件。");
            return true;
        }

        private static void CheckField(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length > 8192 || text.Any(Char.IsControl))
                throw new InvalidDataException("游戏或截图名称无效。");
        }

        private static string PlatformName(ImportPlatform platform)
        {
            if (platform == ImportPlatform.PS5) return "PS5";
            if (platform == ImportPlatform.SteamDeck) return "Steam Deck";
            throw new ArgumentException("未知的截图平台。");
        }

        private static bool Supported(string platform, string ext)
        {
            return ext == ".jpg" || ext == ".png" || (platform == "Steam Deck" && (ext == ".avif" || ext == ".jxr"));
        }

        private static bool SameBytes(string first, string second)
        {
            using (var a = File.OpenRead(first))
            using (var b = File.OpenRead(second))
            {
                if (a.Length != b.Length) return false;
                using (var sha = SHA256.Create()) return sha.ComputeHash(a).SequenceEqual(sha.ComputeHash(b));
            }
        }

        private static void ValidateImage(FileStream input, string ext)
        {
            using (var r = new BinaryReader(input, Encoding.UTF8, true))
            {
                byte[] first = r.ReadBytes(32);
                bool valid = false;
                if (ext == ".jpg" && first.Length >= 4 && first[0] == 255 && first[1] == 216 && first[2] == 255)
                {
                    input.Position = input.Length - 2;
                    valid = r.ReadByte() == 255 && r.ReadByte() == 217 && HasJpegFrame(r);
                }
                if (ext == ".png" && first.Length == 32 &&
                    first.Take(16).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82}))
                {
                    input.Position = input.Length - 12;
                    valid = first.Skip(16).Take(4).Any(b => b != 0) && first.Skip(20).Take(4).Any(b => b != 0)
                        && r.ReadBytes(12).SequenceEqual(new byte[] {0,0,0,0,73,69,78,68,174,66,96,130})
                        && HasPngData(r);
                }
                if (ext == ".avif" && first.Length >= 16 && Encoding.ASCII.GetString(first, 4, 4) == "ftyp")
                {
                    long size = ((long)first[0] << 24) + (first[1] << 16) + (first[2] << 8) + first[3];
                    if (size >= 16 && size < input.Length && size <= 65536)
                    {
                        input.Position = 8;
                        var brands = r.ReadBytes((int)size - 8);
                        for (int i = 0; i + 4 <= brands.Length; i += 4)
                        {
                            string brand = Encoding.ASCII.GetString(brands, i, 4);
                            if (i != 4 && (brand == "avif" || brand == "avis")) { valid = true; break; }
                        }
                    }
                }
                if (ext == ".jxr" && first.Length >= 8 && first[0] == 73 && first[1] == 73 && first[2] == 188 && first[3] == 1)
                {
                    uint offset = BitConverter.ToUInt32(first, 4);
                    valid = offset >= 8 && offset < input.Length;
                }
                if (!valid) throw new InvalidDataException("图片格式不符或文件不完整。");
            }
        }

        private static bool HasPngData(BinaryReader reader)
        {
            Stream stream = reader.BaseStream;
            stream.Position = 33; // The fixed-length header has already been checked.
            bool hasData = false;
            while (stream.Length - stream.Position >= 12)
            {
                long size = ((long)reader.ReadByte() << 24) + (reader.ReadByte() << 16) + (reader.ReadByte() << 8) + reader.ReadByte();
                string type = Encoding.ASCII.GetString(reader.ReadBytes(4));
                if (size > stream.Length - stream.Position - 4) return false;
                if (type == "IEND") return hasData && size == 0 && stream.Position + 4 == stream.Length;
                if (type == "IDAT" && size != 0) hasData = true;
                stream.Position += size + 4;
            }
            return false;
        }

        private static bool HasJpegFrame(BinaryReader reader)
        {
            Stream stream = reader.BaseStream;
            stream.Position = 2;
            bool hasFrame = false;
            while (stream.Length - stream.Position >= 5)
            {
                if (reader.ReadByte() != 255) return false;
                int marker;
                do { marker = stream.ReadByte(); } while (marker == 255);
                if (marker < 0 || stream.Length - stream.Position < 2) return false;
                int size = (reader.ReadByte() << 8) + reader.ReadByte();
                long end = stream.Position + size - 2;
                if (size < 2 || end > stream.Length - 2) return false;
                if (marker == 0xda) return hasFrame && size >= 6 && end < stream.Length - 2;
                if (marker >= 0xc0 && marker <= 0xcf && marker != 0xc4 && marker != 0xc8 && marker != 0xcc)
                {
                    if (size < 8) return false;
                    reader.ReadByte();
                    int height = (reader.ReadByte() << 8) + reader.ReadByte();
                    int width = (reader.ReadByte() << 8) + reader.ReadByte();
                    hasFrame = width != 0 && height != 0;
                }
                stream.Position = end;
            }
            return false;
        }
    }
}
