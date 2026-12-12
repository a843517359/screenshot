using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ShotBrowser
{
    public static class Store
    {
        private const string SettingsKey = @"Software\SteamShotBrowser";

        public static void Save(string selectedPath, string externalPath)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                // Updating one value keeps the pair consistent across concurrent instances.
                key.SetValue("Folders", (selectedPath ?? "") + "\n" + (externalPath ?? ""), RegistryValueKind.String);
            }
        }

        public static void Load(out string selectedPath, out string externalPath)
        {
            selectedPath = externalPath = "";
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    if (key == null) return;
                    var folders = key.GetValue("Folders") as string;
                    if (folders == null) return;
                    var parts = folders.Split('\n');
                    if (parts.Length != 2) return;
                    selectedPath = parts[0];
                    externalPath = parts[1];
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
        }
    }

    internal sealed class BrowseProgress
    {
        private const string Key = @"Software\SteamShotBrowser\LastViewed";
        private readonly Dictionary<string,string> positions = new Dictionary<string,string>();
        private readonly bool persistent;

        internal BrowseProgress(bool persistent) { this.persistent = persistent; }

        internal string Lookup(string group)
        {
            string key;
            if (positions.TryGetValue(group, out key)) return key;
            if (persistent)
            {
                try
                {
                    using (var store = Registry.CurrentUser.OpenSubKey(Key))
                        if (store != null) key = store.GetValue(group) as string;
                }
                catch (UnauthorizedAccessException) { }
                catch (System.Security.SecurityException) { }
                catch (IOException) { }
            }
            positions[group] = key;
            return key;
        }

        internal void Remember(string group, string shot)
        {
            if (Lookup(group) == shot) return;
            positions[group] = shot;
            if (!persistent) return;
            try
            {
                using (var store = Registry.CurrentUser.CreateSubKey(Key))
                    store.SetValue(group, shot, RegistryValueKind.String);
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
        }
    }

    public static class FileActions
    {
        internal sealed class RecycledItem
        {
            internal string Original;
            internal byte[] Identifier;
        }

        private static readonly Guid ShellItemId = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(
            new[] { ".png", ".avif", ".jxr", ".jpg", ".jpeg", ".tga", ".bmp", ".webp" },
            StringComparer.OrdinalIgnoreCase);

        public static string Recycle(Shot shot)
        {
            return Recycle(shot, new List<RecycledItem>());
        }

        internal static string Recycle(Shot shot, List<RecycledItem> undo)
        {
            if (shot == null || shot.Files == null || shot.Files.Count == 0)
                return "没有可移入回收站的截图。";

            int moved = 0;
            string current = "";
            bool cleaningThumbnail = false;
            try
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in shot.Files)
                {
                    current = path;
                    string full = ValidateImagePath(path);
                    if (seen.Add(full) && RecycleFile(full, undo)) moved++;
                }
                if (!String.IsNullOrEmpty(shot.Thumbnail))
                {
                    cleaningThumbnail = true;
                    current = shot.Thumbnail;
                    string full = ValidateImagePath(current);
                    if (seen.Add(full))
                    {
                        bool matchesImage = false;
                        foreach (string source in shot.Files)
                        {
                            string expected = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source)),
                                "thumbnails", Path.GetFileNameWithoutExtension(source));
                            if (String.Equals(Path.ChangeExtension(full, null), expected, StringComparison.OrdinalIgnoreCase))
                                matchesImage = true;
                        }
                        if (!matchesImage) return "截图已处理，未知来源的缩略图已保留。";
                        RecycleFile(full, undo);
                    }
                }
                return "";
            }
            catch (Exception ex)
            {
                string progress = cleaningThumbnail ? "截图已处理，缩略图未确认回收。" :
                    moved == 0 ? "未完成回收。" : "已回收 " + moved + " 个文件，后续文件未完成回收。";
                return progress + "\r\n" + current + "\r\n" + ex.Message;
            }
        }

        private static string ValidateImagePath(string path)
        {
            if (String.IsNullOrEmpty(path) || path.Length < 4 || !Char.IsLetter(path[0]) ||
                path[1] != ':' || (path[2] != '\\' && path[2] != '/') || path.IndexOf(':', 2) >= 0)
                throw new IOException("仅支持本地磁盘上的截图文件。");
            string full = Path.GetFullPath(path);
            if (!ImageExtensions.Contains(Path.GetExtension(full)))
                throw new IOException("无法确认此文件是截图。");
            if (new DriveInfo(Path.GetPathRoot(full)).DriveType == DriveType.Network)
                throw new IOException("网络驱动器上的文件已保留。");
            return full;
        }

        internal static bool IsRegularFile(string path)
        {
            try
            {
                for (var folder = new DirectoryInfo(Path.GetDirectoryName(path)); folder != null; folder = folder.Parent)
                {
                    if ((File.GetAttributes(folder.FullName) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("此路径经过符号链接或重解析点，文件已保留。");
                }
                var attrs = File.GetAttributes(path);
                if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("此项目是文件夹或链接，已保留。");
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static bool RecycleFile(string path, List<RecycledItem> undo)
        {
            if (!IsRegularFile(path)) return false;
            Guid shellItem = ShellItemId;
            IntPtr item = IntPtr.Zero;
            IFileOperation operations = null;
            var sink = new RecycleSink(path);
            try
            {
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref shellItem, out item));
                operations = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
                    new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true));
                const uint recycleOnDelete = 0x80000, addUndoRecord = 0x20000000, earlyFailure = 0x100000;
                const uint silent = 4, noConfirmation = 0x10, noErrorUI = 0x400;
                operations.SetOperationFlags(recycleOnDelete | addUndoRecord | earlyFailure | silent | noConfirmation | noErrorUI);
                operations.DeleteItem(item, sink);
                int hr = operations.PerformOperations();
                if (sink.Identifier != null)
                    undo.Add(new RecycledItem { Original = path, Identifier = sink.Identifier });
                if (sink.PermanentVeto)
                    throw new IOException("Windows 无法将此文件放入回收站，已取消操作。");
                if (sink.Changed)
                    throw new IOException("文件路径已变更或无法验证，已取消操作。");
                Marshal.ThrowExceptionForHR(hr);
                bool aborted;
                operations.GetAnyOperationsAborted(out aborted);
                if (aborted || !sink.Recycled || IsRegularFile(path))
                    throw new IOException("Windows 未确认此文件已移入回收站。");
                return true;
            }
            finally
            {
                if (operations != null) Marshal.ReleaseComObject(operations);
                if (item != IntPtr.Zero) Marshal.Release(item);
                GC.KeepAlive(sink);
            }
        }

        // Use the exact shell identifier returned by this delete, even when the bin
        // already contains older screenshots with the same name and original path.
        internal static string Restore(List<RecycledItem> items)
        {
            try
            {
                foreach (var item in items)
                {
                    string path = ValidateImagePath(item.Original);
                    if (!Directory.Exists(Path.GetDirectoryName(path)))
                        return "原目录已移动。可在 Windows 回收站中还原：" + path;
                    if (IsRegularFile(path)) return "原位置已有同名文件，请先处理重名：" + path;
                }
                while (items.Count != 0)
                {
                    RestoreItem(items[0]);
                    items.RemoveAt(0);
                }
                return "";
            }
            catch (Exception ex) { return "撤销未完成，请检查 Windows 回收站。" + ex.Message; }
        }

        private static void RestoreItem(RecycledItem item)
        {
            Guid iid = ShellItemId;
            IntPtr recycled = IntPtr.Zero, directory = IntPtr.Zero;
            IFileOperation operations = null;
            try
            {
                Marshal.ThrowExceptionForHR(SHCreateItemFromIDList(item.Identifier, ref iid, out recycled));
                Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(Path.GetDirectoryName(item.Original),
                    IntPtr.Zero, ref iid, out directory));
                operations = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(
                    new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true));
                const uint silent = 4, noErrorUI = 0x400, earlyFailure = 0x100000;
                operations.SetOperationFlags(silent | noErrorUI | earlyFailure);
                if (IsRegularFile(item.Original)) throw new IOException("原位置已有同名文件。");
                operations.MoveItem(recycled, directory, Path.GetFileName(item.Original), IntPtr.Zero);
                Marshal.ThrowExceptionForHR(operations.PerformOperations());
                bool aborted;
                operations.GetAnyOperationsAborted(out aborted);
                if (aborted || !IsRegularFile(item.Original)) throw new IOException("Windows 未确认文件已还原。");
            }
            finally
            {
                if (operations != null) Marshal.ReleaseComObject(operations);
                if (directory != IntPtr.Zero) Marshal.Release(directory);
                if (recycled != IntPtr.Zero) Marshal.Release(recycled);
            }
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHCreateItemFromIDList(byte[] pidl, ref Guid iid, out IntPtr item);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr bind, ref Guid iid, out IntPtr item);

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation
        {
            void Advise(IntPtr sink, out uint cookie);
            void Unadvise(uint cookie);
            void SetOperationFlags(uint flags);
            void SetProgressMessage(IntPtr message);
            void SetProgressDialog(IntPtr dialog);
            void SetProperties(IntPtr properties);
            void SetOwnerWindow(IntPtr window);
            void ApplyPropertiesToItem(IntPtr item);
            void ApplyPropertiesToItems(IntPtr items);
            void RenameItem(IntPtr item, IntPtr name, IntPtr sink);
            void RenameItems(IntPtr items, IntPtr name);
            void MoveItem(IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
            void MoveItems(IntPtr items, IntPtr destination);
            void CopyItem(IntPtr item, IntPtr destination, IntPtr name, IntPtr sink);
            void CopyItems(IntPtr items, IntPtr destination);
            void DeleteItem(IntPtr item, [MarshalAs(UnmanagedType.Interface)] IRecycleSink sink);
            void DeleteItems(IntPtr items);
            void NewItem(IntPtr destination, uint attrs, IntPtr name, IntPtr template, IntPtr sink);
            [PreserveSig] int PerformOperations();
            void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
        }
    }

    [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IRecycleSink
    {
        void StartOperations();
        void FinishOperations(int result);
        void PreRenameItem(uint flags, IntPtr item, IntPtr name);
        void PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
        void PreMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr name);
        void PostMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr name, int result, IntPtr created);
        void PreCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr name);
        void PostCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
        void PostDeleteItem(uint flags, IntPtr item, int result, IntPtr recycled);
        void PreNewItem(uint flags, IntPtr destination, IntPtr name);
        void PostNewItem(uint flags, IntPtr destination, IntPtr name, IntPtr template, uint attrs, int result, IntPtr created);
        void UpdateProgress(uint total, uint done);
        void ResetTimer();
        void PauseTimer();
        void ResumeTimer();
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class RecycleSink : IRecycleSink
    {
        internal bool PermanentVeto;
        internal bool Recycled;
        internal bool Changed;
        internal byte[] Identifier;
        private bool approved;
        private readonly string path;

        internal RecycleSink(string path) { this.path = path; }

        public int PreDeleteItem(uint flags, IntPtr item)
        {
            const uint recycleIfPossible = 0x80;
            const int abort = unchecked((int)0x80004004);
            if ((flags & recycleIfPossible) == 0)
            {
                PermanentVeto = true;
                return abort;
            }
            // Explorer may spend time preparing the operation. Recheck before it acts.
            try { approved = FileActions.IsRegularFile(path); }
            catch (Exception) { approved = false; }
            Changed = !approved;
            return approved ? 0 : abort;
        }

        public void PostDeleteItem(uint flags, IntPtr item, int result, IntPtr recycled)
        {
            Recycled = approved && !PermanentVeto && result >= 0 && recycled != IntPtr.Zero;
            if (!Recycled) return;
            IntPtr pidl;
            if (SHGetIDListFromObject(recycled, out pidl) < 0 || pidl == IntPtr.Zero) return;
            try
            {
                int size = ILGetSize(pidl);
                if (size <= 2) return;
                Identifier = new byte[size];
                Marshal.Copy(pidl, Identifier, 0, size);
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetIDListFromObject(IntPtr item, out IntPtr pidl);
        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int ILGetSize(IntPtr pidl);

        public void StartOperations() {}
        public void FinishOperations(int result) {}
        public void PreRenameItem(uint flags, IntPtr item, IntPtr name) {}
        public void PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) {}
        public void PreMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr name) {}
        public void PostMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr name, int result, IntPtr created) {}
        public void PreCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr name) {}
        public void PostCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr name, int result, IntPtr created) {}
        public void PreNewItem(uint flags, IntPtr destination, IntPtr name) {}
        public void PostNewItem(uint flags, IntPtr destination, IntPtr name, IntPtr template, uint attrs, int result, IntPtr created) {}
        public void UpdateProgress(uint total, uint done) {}
        public void ResetTimer() {}
        public void PauseTimer() {}
        public void ResumeTimer() {}
    }
}
