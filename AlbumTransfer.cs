using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ShotBrowser
{
    public static class AlbumTransfer
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        public static void EnsureDirectory(string path)
        {
            DirectoryPath(Absolute(path), true);
        }

        public static void MoveFile(string source, string dest)
        {
            source = MovablePath(source);
            dest = MovablePath(dest);
            if (Paths.Equals(source, dest)) return;
            LockTarget(dest, delegate
            {
                EnsureDirectory(Path.GetDirectoryName(dest));
                bool sourceExists = Regular(source);
                bool destExists = Regular(dest);
                if (!sourceExists)
                {
                    if (!destExists) throw new FileNotFoundException("找不到源文件或已搬运的副本。", source);
                    return;
                }
                if (!destExists && RenameOnVolume(source, dest)) return;
                PublishCopy(source, dest);
                RemoveVerified(source, dest);
            });
        }

        public static void MoveDirectory(string source, string dest)
        {
            TransferDirectory(source, dest, false);
        }

        // The gallery has already established that this destination belongs to the album.
        public static void MoveDirectoryInto(string source, string dest)
        {
            TransferDirectory(source, dest, true);
        }

        private static void TransferDirectory(string source, string dest, bool merge)
        {
            source = MovablePath(source);
            dest = MovablePath(dest);
            if (Paths.Equals(source, dest)) return;
            if (Inside(source, dest) || Inside(dest, source)) throw new IOException("不能在相互嵌套的目录之间搬运。");
            LockTarget(dest, delegate
            {
                bool hasSource = DirectoryPath(source, false);
                bool hasDest = DirectoryPath(dest, false);
                EnsureDirectory(Path.GetDirectoryName(dest));
                string pair = source.ToUpperInvariant() + "\n" + dest.ToUpperInvariant();
                string state = Path.Combine(Path.GetDirectoryName(dest), ".shotbrowser-transfer-" + Digest(pair) + ".pending");
                bool resuming = Regular(state);
                if (resuming && !StateMatches(state, pair)) throw Conflict(state);
                if (!hasSource)
                {
                    if (!hasDest) throw new DirectoryNotFoundException("找不到源目录或已搬运的目录。");
                    if (resuming) File.Delete(state);
                    return;
                }

                var tree = Inventory(source);
                if (!hasDest && !resuming && RenameOnVolume(source, dest)) return;
                if (hasDest && !merge && !resuming)
                {
                    var previous = Inventory(dest);
                    if (previous.Count != tree.Count || tree.Any(e => !previous.ContainsKey(e.Key) || previous[e.Key] != e.Value))
                        throw Conflict(dest);
                    foreach (var e in tree.Where(e => !e.Value))
                        VerifyPaths(Path.Combine(source, e.Key), Path.Combine(dest, e.Key));
                }

                if (!resuming) WriteState(state, pair);
                EnsureDirectory(dest);
                foreach (string folder in tree.Where(e => e.Value).Select(e => e.Key)) EnsureDirectory(Path.Combine(dest, folder));
                var files = tree.Where(e => !e.Value).Select(e => e.Key).ToList();
                foreach (var file in files) PublishCopy(Path.Combine(source, file), Path.Combine(dest, file));
                // Complete and validate the destination before removing the first source file.
                foreach (var file in files) VerifyPaths(Path.Combine(source, file), Path.Combine(dest, file));
                foreach (var file in files) RemoveVerified(Path.Combine(source, file), Path.Combine(dest, file));
                foreach (var folder in tree.Where(e => e.Value).Select(e => e.Key).OrderByDescending(x => x.Length))
                    RemoveEmpty(Path.Combine(source, folder));
                RemoveEmpty(source);
                File.Delete(state);
            });
        }

        public static int MigrateImports(string legacyRoot, string workingRoot)
        {
            legacyRoot = MovablePath(legacyRoot);
            workingRoot = MovablePath(workingRoot);
            if (Paths.Equals(legacyRoot, workingRoot)) return 0;
            if (Inside(workingRoot, legacyRoot) || Inside(legacyRoot, workingRoot)) throw new IOException("新旧导入库不能相互嵌套。");
            if (!DirectoryPath(legacyRoot, false)) return 0;
            int count = 0;
            foreach (string label in new[] { "PS5", "Steam Deck" })
            {
                string from = Path.Combine(legacyRoot, label);
                if (!DirectoryPath(from, false)) continue;
                foreach (string dir in Directory.GetDirectories(from))
                {
                    string id = Path.GetFileName(dir);
                    if (!Regex.IsMatch(id, "^[a-f0-9]{64}$") || !OrdinaryDirectory(dir)) continue;
                    using (var gate = new Mutex(false, @"Local\ShotBrowser.Import." + id))
                    {
                        Enter(gate);
                        try
                        {
                            if (!DirectoryPath(dir, false)) continue;
                            string image;
                            try { image = ImportedLibrary.RecordImagePath(dir, label); }
                            catch (InvalidDataException) { continue; }
                            catch (EndOfStreamException) { continue; }
                            catch (ArgumentException) { continue; }
                            catch (FormatException) { continue; }
                            string meta = Path.Combine(dir, "capture.info");
                            var owned = new List<string> { meta };
                            if (Regular(image)) owned.Insert(0, image);
                            string target = Path.Combine(workingRoot, label, id);
                            // Migrate only these two record files. A user-created sibling may
                            // appear at any time; moving the record directory would absorb it.
                            EnsureDirectory(target);
                            foreach (string file in owned)
                            {
                                string to = Path.Combine(target, Path.GetFileName(file));
                                if (Regular(to)) VerifyPaths(file, to);
                            }
                            foreach (string file in owned) PublishCopy(file, Path.Combine(target, Path.GetFileName(file)));
                            foreach (string file in owned) VerifyPaths(file, Path.Combine(target, Path.GetFileName(file)));
                            // The metadata stays until the image has reached the destination.
                            foreach (string file in owned) RemoveVerified(file, Path.Combine(target, Path.GetFileName(file)));
                            if (Directory.GetFileSystemEntries(dir).Length == 0) RemoveEmpty(dir);
                            count++;
                        }
                        finally { gate.ReleaseMutex(); }
                    }
                }
            }
            return count;
        }

        private static Dictionary<string,bool> Inventory(string root)
        {
            var entries = new Dictionary<string,bool>(Paths);
            var todo = new Stack<string>();
            todo.Push(root);
            while (todo.Count > 0)
            {
                string folder = todo.Pop();
                if (!DirectoryPath(folder, false)) throw new DirectoryNotFoundException(folder);
                foreach (string path in Directory.GetFileSystemEntries(folder))
                {
                    FileAttributes a = File.GetAttributes(path);
                    RejectLink(path, a);
                    bool directory = (a & FileAttributes.Directory) != 0;
                    entries.Add(path.Substring(root.Length + 1), directory);
                    if (directory) todo.Push(path);
                }
            }
            return entries;
        }

        private static void PublishCopy(string source, string dest)
        {
            if (Regular(dest)) { VerifyPaths(source, dest); return; }
            if (!Regular(source)) throw new FileNotFoundException("源文件已移走。", source);
            RequireParent(dest);
            string stage = Path.Combine(Path.GetDirectoryName(dest), ".shotbrowser-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.Copy(source, stage, false);
                VerifyPaths(source, stage);
                // Publication never overwrites an existing destination.
                File.Move(stage, dest);
            }
            finally
            {
                if (Regular(stage))
                {
                    var a = File.GetAttributes(stage);
                    if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(stage, a & ~FileAttributes.ReadOnly);
                    File.Delete(stage);
                }
            }
        }

        private static void VerifyPaths(string a, string b)
        {
            if (!Regular(a) || !Regular(b)) throw new IOException("搬运期间有文件被移走。");
            using (var first = File.OpenRead(a))
            using (var second = File.OpenRead(b))
            {
                VerifyBytes(first, second, b);
                VerifyAlternateStreams(a, b);
            }
        }

        private static void VerifyBytes(Stream a, Stream b, string target)
        {
            if (a.Length != b.Length) throw Conflict(target);
            using (var hash = SHA256.Create())
                if (!hash.ComputeHash(a).SequenceEqual(hash.ComputeHash(b))) throw Conflict(target);
        }

        private static void RemoveVerified(string source, string dest)
        {
            if (!Regular(source) || !Regular(dest)) throw new IOException("搬运期间有文件被移走。");
            // Pin both names against other writers/renames. Mark this exact source handle
            // for removal only after comparing it with the still-open destination.
            using (var copy = File.OpenRead(dest))
            using (var handle = CreateFile(source, 0x80010000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw NativeError(source, Marshal.GetLastWin32Error());
                using (var original = new FileStream(handle, FileAccess.Read))
                {
                    if (!Regular(source)) throw new FileNotFoundException("源文件已移走。", source);
                    VerifyBytes(original, copy, dest);
                    VerifyAlternateStreams(source, dest);
                    var disposition = new Disposition { Delete = 1 };
                    if (!SetFileInformationByHandle(handle, 4, ref disposition, 1))
                        throw NativeError(source, Marshal.GetLastWin32Error());
                }
            }
        }

        // CopyFile preserves named NTFS streams on a compatible destination. A transfer to
        // a filesystem which drops them must retain the source instead of reporting success.
        private static void VerifyAlternateStreams(string source, string dest)
        {
            var a = StreamNames(source);
            var b = StreamNames(dest);
            if (!a.SetEquals(b)) throw new IOException("目标文件的附加数据流不一致，源文件已保留。");
            foreach (string stream in a)
            {
                using (var src = OpenStream(source + stream))
                using (var dst = OpenStream(dest + stream))
                    VerifyBytes(src, dst, dest);
            }
        }

        private static FileStream OpenStream(string path)
        {
            var handle = CreateFile(path, 0x80000000, 5, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw NativeError(path, error);
            }
            return new FileStream(handle, FileAccess.Read);
        }

        private static HashSet<string> StreamNames(string file)
        {
            var names = new HashSet<string>(Paths);
            StreamData data;
            IntPtr search = FindFirstStream(file, 0, out data, 0);
            if (search == new IntPtr(-1))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 38 || error == 1 || error == 50 || error == 87) return names;
                throw NativeError(file, error);
            }
            try
            {
                do { if (!Paths.Equals(data.Name, "::$DATA")) names.Add(data.Name); } while (FindNextStream(search, out data));
                int error = Marshal.GetLastWin32Error();
                if (error != 38) throw NativeError(file, error);
            }
            finally { FindClose(search); }
            return names;
        }

        private static bool RenameOnVolume(string source, string dest)
        {
            // Unlike File.Move, this operation cannot fall back to copying across volumes.
            if (MoveFileEx(source, dest, 0)) return true;
            int error = Marshal.GetLastWin32Error();
            if (error == 17) return false; // ERROR_NOT_SAME_DEVICE
            throw NativeError(dest, error);
        }

        private static void RemoveEmpty(string folder)
        {
            if (DirectoryPath(folder, false)) Directory.Delete(folder, false);
        }

        private static bool StateMatches(string state, string pair)
        {
            return new FileInfo(state).Length <= 262144 && File.ReadAllText(state, Encoding.UTF8) == pair;
        }

        private static void WriteState(string state, string pair)
        {
            string stage = state + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] data = Encoding.UTF8.GetBytes(pair);
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                File.Move(stage, state);
            }
            finally { if (Regular(stage)) File.Delete(stage); }
        }

        private static string Absolute(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.Length < 3 || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\") ||
                (path[1] == ':' ? path[2] != '\\' && path[2] != '/' : !path.StartsWith(@"\\")) || path.IndexOf(':', 2) >= 0)
                throw new IOException("搬运路径无效。");
            string full = Path.GetFullPath(path);
            return full.Length <= Path.GetPathRoot(full).Length ? full : full.TrimEnd('\\', '/');
        }

        private static string MovablePath(string path)
        {
            string full = Absolute(path);
            if (full.Length <= Path.GetPathRoot(full).Length) throw new IOException("请选择磁盘下的具体目录或文件。");
            return full;
        }

        private static bool Inside(string path, string dir)
        {
            return path.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static void RejectLink(string path, FileAttributes a)
        {
            if ((a & FileAttributes.ReparsePoint) != 0) throw new IOException("搬运路径经过符号链接或重解析点：" + path);
        }

        private static bool OrdinaryDirectory(string path)
        {
            var a = File.GetAttributes(path);
            return (a & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }

        private static bool DirectoryPath(string path, bool create)
        {
            var info = new DirectoryInfo(path);
            if (info.Parent != null && !DirectoryPath(info.Parent.FullName, create)) return false;
            FileAttributes a;
            try { a = File.GetAttributes(path); }
            catch (FileNotFoundException) { if (!create) return false; info.Create(); a = File.GetAttributes(path); }
            catch (DirectoryNotFoundException) { if (!create) return false; info.Create(); a = File.GetAttributes(path); }
            RejectLink(path, a);
            if ((a & FileAttributes.Directory) == 0) throw Conflict(path);
            return true;
        }

        private static void RequireParent(string file)
        {
            if (!DirectoryPath(Path.GetDirectoryName(file), false)) throw new DirectoryNotFoundException(Path.GetDirectoryName(file));
        }

        private static bool Regular(string file)
        {
            if (!DirectoryPath(Path.GetDirectoryName(file), false)) return false;
            FileAttributes a;
            try { a = File.GetAttributes(file); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            RejectLink(file, a);
            if ((a & FileAttributes.Directory) != 0) throw Conflict(file);
            return true;
        }

        private static IOException Conflict(string dest)
        {
            return new IOException("目标已有其他内容，已停止搬运：" + dest);
        }

        private static IOException NativeError(string path, int error)
        {
            return new IOException("无法搬运 " + path + "：" + new Win32Exception(error).Message);
        }

        private static string Digest(string value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "");
        }

        private static void LockTarget(string target, Action work)
        {
            using (var gate = new Mutex(false, @"Local\ShotBrowser.Transfer." + Digest(target.ToUpperInvariant())))
            {
                Enter(gate);
                try { work(); } finally { gate.ReleaseMutex(); }
            }
        }

        private static void Enter(Mutex gate)
        {
            try { gate.WaitOne(); } catch (AbandonedMutexException) { }
        }

        [StructLayout(LayoutKind.Sequential)] private struct Disposition { public byte Delete; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StreamData
        {
            public long Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existing, string dest, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref Disposition info, uint size);
        [DllImport("kernel32.dll", EntryPoint = "FindFirstStreamW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstStream(string file, int level, out StreamData data, uint flags);
        [DllImport("kernel32.dll", EntryPoint = "FindNextStreamW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextStream(IntPtr search, out StreamData data);
        [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr search);
    }
}
