using System;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ShotBrowser
{
    public static class HdReplace
    {
        public static bool Apply(HdPair pair)
        {
            if (pair == null) throw new ArgumentException("没有可替换的截图。");
            try
            {
                string source = ImagePath(pair.Source, ".png");
                string target = ImagePath(pair.Target, ".jpg", ".jpeg");
                if (!HdMatches.SameCapture(source, target, pair.SourceRoot))
                    throw new HdConflictException("缺少匹配的 Steam AppID 或截图时间，已跳过。");
                string lockName;
                using (var sha = SHA256.Create())
                    lockName = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(target.ToUpperInvariant())));

                using (var gate = new Mutex(false, @"Local\ShotBrowser.HD." + lockName))
                {
                    bool held;
                    try { held = gate.WaitOne(TimeSpan.FromSeconds(30)); }
                    catch (AbandonedMutexException) { held = true; }
                    if (!held) throw new IOException("另一项替换操作仍在处理此截图，请稍后重试。");
                    try { return ApplyLocked(source, target); }
                    finally { gate.ReleaseMutex(); }
                }
            }
            catch (UnauthorizedAccessException ex) { throw new IOException("无权读取截图或写入截图目录。", ex); }
            catch (SecurityException ex) { throw new IOException("当前权限无法访问截图文件。", ex); }
            catch (HdConflictException) { throw; }
            catch (IOException ex)
            {
                int code = ex.HResult & 0xffff;
                if (code == 32 || code == 33) throw new IOException("截图或备份正在被其他程序使用，请稍后重试。", ex);
                throw new IOException("高清替换未完成。" + ex.Message, ex);
            }
        }

        private static string ImagePath(string path, params string[] extensions)
        {
            if (String.IsNullOrWhiteSpace(path) || path.Length < 4 || !Path.IsPathRooted(path) ||
                path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\") || path.IndexOf(':', 2) >= 0 ||
                (path[1] == ':' ? (path[2] != '\\' && path[2] != '/') : !path.StartsWith(@"\\")))
                throw new IOException("截图文件路径无效。");
            string full = Path.GetFullPath(path);
            foreach (string extension in extensions)
                if (String.Equals(Path.GetExtension(full), extension, StringComparison.OrdinalIgnoreCase))
                    return full;
            throw new IOException("原图须为 PNG，Steam 截图须为 JPEG。");
        }

        private static bool ApplyLocked(string source, string target)
        {
            string backup = target + ".shotbrowser-original";
            RequireFile(source);
            RequireFile(target);
            bool hasBackup = FileActions.IsRegularFile(backup);
            string directory = Path.GetDirectoryName(target);
            string encoded = Scratch(directory);
            bool ownEncoded = false;
            try
            {
                // Deny modifications and renames while the encoder opens both inputs by path.
                using (var sourceGuard = File.OpenRead(source))
                using (var targetGuard = File.OpenRead(target))
                {
                    DateTime timestamp = File.GetLastWriteTimeUtc(target);
                    using (var output = new FileStream(encoded, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        ownEncoded = true;
                        HdEncoder.Encode(source, target, output);
                        output.Flush(true);
                        if (output.Length == 0) throw new IOException("生成的 JPEG 为空。");
                        if (SameContent(targetGuard, output)) return false;
                    }

                    File.SetLastWriteTimeUtc(encoded, timestamp);
                    if (!hasBackup) SaveOriginal(targetGuard, backup, timestamp);
                    RequireFile(backup);
                    // Keep the first backup readable throughout the commit. The second target
                    // handle continues denying writes when the first handle releases its rename lock.
                    using (var backupGuard = File.OpenRead(backup))
                    using (var commitGuard = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        if (backupGuard.Length == 0) throw new IOException("原始 JPEG 备份为空，已停止替换。");
                        RequireFile(source);
                        RequireFile(target);
                        RequireFile(encoded);
                        targetGuard.Dispose();
                        Commit(encoded, target, directory);
                        ownEncoded = false;
                    }
                }
                return true;
            }
            finally { if (ownEncoded) File.Delete(encoded); }
        }

        private static void RequireFile(string path)
        {
            if (!FileActions.IsRegularFile(path)) throw new IOException("找不到截图文件：" + path);
        }

        private static string Scratch(string directory)
        {
            return Path.Combine(directory, ".shotbrowser-" + Guid.NewGuid().ToString("N") + ".tmp");
        }

        private static bool SameContent(FileStream original, FileStream encoded)
        {
            if (original.Length != encoded.Length) return false;
            original.Position = encoded.Position = 0;
            var a = new byte[32768];
            var b = new byte[a.Length];
            int count;
            while ((count = original.Read(a, 0, a.Length)) != 0)
            {
                int filled = 0;
                while (filled < count)
                {
                    int read = encoded.Read(b, filled, count - filled);
                    if (read == 0) return false;
                    filled += read;
                }
                for (int i = 0; i < count; i++) if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static void SaveOriginal(FileStream original, string backup, DateTime timestamp)
        {
            string stage = Scratch(Path.GetDirectoryName(backup));
            bool ownStage = false;
            try
            {
                var security = File.GetAccessControl(original.Name, AccessControlSections.Access);
                using (var output = new FileStream(stage, FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                    4096, FileOptions.None, security))
                {
                    ownStage = true;
                    original.Position = 0;
                    original.CopyTo(output);
                    output.Flush(true);
                }
                File.SetLastWriteTimeUtc(stage, timestamp);
                // No overwrite: an existing first backup can never be replaced.
                File.Move(stage, backup);
                ownStage = false;
            }
            finally { if (ownStage) File.Delete(stage); }
        }

        private static void Commit(string encoded, string target, string directory)
        {
            // ReplaceFile preserves the target ACL and creation time. Its optional rollback
            // path retains the immediately preceding version even on a partial rename failure.
            string rollback = Scratch(directory);
            try
            {
                try { File.Replace(encoded, target, rollback); }
                catch (UnauthorizedAccessException)
                {
                    // Some limited accounts can rename files but cannot reapply an ACL.
                    // Only allow that metadata merge to be skipped when access already matches.
                    var access = AccessControlSections.Access;
                    if (File.Exists(rollback) ||
                        File.GetAccessControl(target, access).GetSecurityDescriptorSddlForm(access) !=
                        File.GetAccessControl(encoded, access).GetSecurityDescriptorSddlForm(access) ||
                        (File.GetAttributes(target) & FileAttributes.Encrypted) != (File.GetAttributes(encoded) & FileAttributes.Encrypted))
                        throw;
                    File.Replace(encoded, target, rollback, true);
                }
            }
            catch (IOException ex)
            {
                if (File.Exists(rollback))
                {
                    if (!File.Exists(target)) File.Move(rollback, target);
                    else throw new IOException("Windows 未能完成替换，替换前的文件保留在 " + rollback, ex);
                }
                throw;
            }
            File.Delete(rollback);
        }
    }
}
