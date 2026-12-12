using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Media.Imaging;

namespace ShotBrowser
{
    public enum ImportPlatform { PS5, SteamDeck }

    public sealed class ImportItem
    {
        public string Source, GameId, GameName, Stem;
        public string Account = "";
        public DateTime Taken;
        internal long SourceLength = -1;
        internal DateTime ModifiedUtc;
        internal bool Unconfirmed;
    }

    public sealed class ImportSourceResult
    {
        public List<ImportItem> Items = new List<ImportItem>();
        public List<ImportItem> Unrecognized = new List<ImportItem>();
        public int Skipped;

        internal List<ImportItem> Selected(bool includeUnrecognized)
        {
            return includeUnrecognized ? Items.Concat(Unrecognized).ToList() : Items;
        }
    }

    public static class ImportSources
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private static readonly Regex DeckName = new Regex(
            @"^(?:(?<id>[1-9][0-9]{0,9})_)?(?<stem>(?<date>[0-9]{14})_[0-9]+)$", RegexOptions.Compiled);
        private static readonly Regex PsDate = new Regex(
            @"(?<![0-9])(?<date>[0-9]{17}|[0-9]{14})(?![0-9])", RegexOptions.Compiled);
        private static readonly Regex PsTitle = new Regex(
            @"^(?<title>.+?)(?:_| - )(?<date>[0-9]{17}|[0-9]{14})$", RegexOptions.Compiled);
        private static readonly HashSet<string> GenericNames = new HashSet<string>(new[] {
            "ps5", "ps_app", "ps app", "playstation", "playstation app", "create", "captures", "capture",
            "screenshots", "screenshot", "screen shot", "images", "image", "pictures", "photos", "photo",
            "img", "dcim", "pxl", "desktop", "usb", "downloads", "backup", "backups", "export", "exports", "import",
            "imports", "gallery", "album", "albums", "flat", "misc", "mixed", "files", "folder", "media", "ps5 screenshots",
            "ps5 captures", "ps5 backup", "screenshots ps5", "未分类", "图片", "截图", "照片", "截屏", "桌面", "下载",
            "导出", "备份", "文件夹", "相册", "屏幕截图", "其他"
        }, Paths);
        private static readonly HashSet<string> DeckExtensions = new HashSet<string>(new[] {
            ".png", ".jpg", ".jpeg", ".avif", ".jxr"
        }, Paths);

        public static ImportSourceResult Find(IEnumerable<string> paths, ImportPlatform platform, string manualGame,
            CancellationToken token, string excludedLibraryRoot = null)
        {
            var result = new ImportSourceResult();
            token.ThrowIfCancellationRequested();
            string working = Full(excludedLibraryRoot ?? ImportedLibrary.Root);
            string completed = Paths.Equals(Path.GetFileName(working), "整理中") ? GalleryArchive.CompletedRoot(working) : null;
            var seen = new HashSet<string>(Paths);
            var inputs = (paths ?? Enumerable.Empty<string>()).Select(Full).Where(p => p != null)
                .Distinct(Paths).OrderBy(p => p, Paths).ToList();
            string manual = (manualGame ?? "").Trim();
            foreach (string input in inputs)
            {
                token.ThrowIfCancellationRequested();
                if (Within(input, working) || Within(input, completed) || !SafeAncestors(input))
                {
                    result.Skipped++;
                    continue;
                }
                if (Directory.Exists(input))
                {
                    string folder = ExportFolder(input, platform);
                    if (Within(folder, working) || Within(folder, completed) || !SafeAncestors(folder)) { result.Skipped++; continue; }
                    var pending = new Stack<string>();
                    pending.Push(folder);
                    while (pending.Count != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        string dir = pending.Pop();
                        if (!seen.Add(dir)) continue;
                        if (IgnoreFolder(dir, platform) || Within(dir, working) || Within(dir, completed) || !Ordinary(dir, true)) continue;
                        string[] entries;
                        try { entries = Directory.GetFileSystemEntries(dir); }
                        catch (IOException) { result.Skipped++; continue; }
                        catch (UnauthorizedAccessException) { result.Skipped++; continue; }
                        catch (SecurityException) { result.Skipped++; continue; }
                        foreach (string path in entries)
                        {
                            token.ThrowIfCancellationRequested();
                            if (Directory.Exists(path)) pending.Push(path);
                            else AddFile(path, input, platform, manual, seen, result);
                        }
                    }
                }
                else AddFile(input, null, platform, manual, seen, result);
            }
            result.Items.Sort((a,b) => Paths.Compare(a.Source,b.Source));
            result.Unrecognized.Sort((a,b) => Paths.Compare(a.Source,b.Source));
            return result;
        }

        private static string ExportFolder(string input, ImportPlatform platform)
        {
            if (platform == ImportPlatform.PS5)
            {
                // Choosing a whole USB drive should not pull photographs or saved games from its other folders.
                string path = Path.Combine(input, "PS5", "CREATE", "Screenshots");
                if (Directory.Exists(path)) return path;
                if (Paths.Equals(Path.GetFileName(input), "PS5"))
                {
                    path = Path.Combine(input, "CREATE", "Screenshots");
                    if (Directory.Exists(path)) return path;
                }
                if (Paths.Equals(Path.GetFileName(input), "CREATE"))
                {
                    path = Path.Combine(input, "Screenshots");
                    if (Directory.Exists(path)) return path;
                }
            }
            else if (Directory.Exists(Path.Combine(input, "steamapps")) && Directory.Exists(Path.Combine(input, "userdata")))
                return Path.Combine(input, "userdata");
            return input;
        }

        private static void AddFile(string file, string selection, ImportPlatform platform, string manual,
            HashSet<string> seen, ImportSourceResult result)
        {
            if (!seen.Add(file)) return;
            if (!Ordinary(file, false)) { result.Skipped++; return; }
            ImportItem item = platform == ImportPlatform.SteamDeck ? Deck(file, manual) : Playstation(file, selection, manual);
            if (item == null) { result.Skipped++; return; }
            try
            {
                var source = new FileInfo(file);
                item.SourceLength = source.Length;
                item.ModifiedUtc = source.LastWriteTimeUtc;
                if (item.Unconfirmed) result.Unrecognized.Add(item);
                else result.Items.Add(item);
            }
            catch (IOException) { result.Skipped++; }
            catch (UnauthorizedAccessException) { result.Skipped++; }
            catch (SecurityException) { result.Skipped++; }
        }

        private static ImportItem Deck(string file, string manual)
        {
            if (!DeckExtensions.Contains(Path.GetExtension(file))) return null;
            Match match = DeckName.Match(Path.GetFileNameWithoutExtension(file));
            DateTime taken;
            if (!match.Success || !TryDate(match.Groups["date"].Value, out taken)) return null;
            var parent = new FileInfo(file).Directory;
            string prefix = AppId(match.Groups["id"].Value);
            if (match.Groups["id"].Success && prefix == null) return null;
            string folderId, account = "";
            bool structured = Paths.Equals(parent.Name, "screenshots") && parent.Parent != null;
            if (structured)
                folderId = AppId(parent.Parent.Name);
            else folderId = AppId(parent.Name);

            // Within an actual userdata tree only the exact screenshot layout provides evidence of an AppID.
            // Its first numeric component is an account ID. Other numeric components can be service IDs.
            for (var dir = parent; dir != null; dir = dir.Parent)
            {
                if (Paths.Equals(dir.Name, "thumbnails")) return null;
                if (!Paths.Equals(dir.Name, "userdata")) continue;
                string[] parts = file.Substring(dir.FullName.Length).TrimStart('\\','/').Split('\\','/');
                if (parts.Length != 6 || AppId(parts[0]) == null || parts[1] != "760" ||
                    !Paths.Equals(parts[2], "remote") || AppId(parts[3]) == null || !Paths.Equals(parts[4], "screenshots"))
                    return null;
                folderId = AppId(parts[3]);
                account = parts[0];
                break;
            }
            if (structured && prefix != null && folderId != null && prefix != folderId) return null;
            // A plain folder named 2026 can be a year. Only the standard layout and
            // an explicit filename prefix outrank an AppID supplied by the user.
            string id = prefix ?? (structured ? folderId : null) ?? AppId(manual) ?? folderId;
            if (id == null) return null;
            return new ImportItem { Source = file, GameId = id, GameName = "AppID " + id,
                Taken = taken, Stem = match.Groups["stem"].Value, Account = account };
        }

        private static ImportItem Playstation(string file, string selection, string manual)
        {
            string ext = Path.GetExtension(file);
            if (!Paths.Equals(ext, ".png") && !Paths.Equals(ext, ".jpg") && !Paths.Equals(ext, ".jpeg")) return null;
            var parent = new FileInfo(file).Directory;
            string game = null;
            bool cameraFolder = false;
            for (var dir = parent; dir != null; dir = dir.Parent)
            {
                if (Paths.Equals(dir.Name, "thumbnails")) return null;
                if (Paths.Equals(dir.Name, "DCIM") || Paths.Equals(dir.Name, "Camera")) cameraFolder = true;
                var screens = dir.Parent;
                if (screens == null || !Paths.Equals(screens.Name, "Screenshots") || screens.Parent == null ||
                    !Paths.Equals(screens.Parent.Name, "CREATE") || screens.Parent.Parent == null ||
                    !Paths.Equals(screens.Parent.Parent.Name, "PS5")) continue;
                game = dir.Name;
                break;
            }
            string stem = Path.GetFileNameWithoutExtension(file);
            Match title = PsTitle.Match(stem);
            DateTime taken;
            Match time = PsDate.Match(stem);
            if (game == null && !cameraFolder && title.Success && TryDate(title.Groups["date"].Value, out taken) && PlausibleAlbum(title.Groups["title"].Value))
                game = title.Groups["title"].Value.Trim();
            // A folder name is useful for grouping loose exports, but it does not
            // establish that every photo below a mixed backup is a PS5 capture.
            bool unconfirmed = selection != null && game == null;
            if (manual.Length != 0) game = manual;
            if (game == null && selection != null) game = AlbumName(parent, selection);
            if (game == null) game = "未分类";
            if (!time.Success || !TryDate(time.Groups["date"].Value, out taken))
                taken = FallbackTime(file);
            return new ImportItem { Source = file, GameId = PsGameId(game), GameName = game,
                Stem = stem, Taken = taken, Unconfirmed = unconfirmed };
        }

        private static string PsGameId(string name)
        {
            string normal = name.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();
            using (var sha = SHA256.Create())
                return "ps5-" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(normal)))
                    .Replace("-", "").ToLowerInvariant();
        }

        private static bool TryDate(string text, out DateTime date)
        {
            return DateTime.TryParseExact(text, new[] {"yyyyMMddHHmmss", "yyyyMMddHHmmssfff"},
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }

        private static DateTime FallbackTime(string file)
        {
            // USB copies can have fresh filesystem dates. Preserve a camera/console's EXIF date if it exists.
            try
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
                    var metadata = decoder.Frames[0].Metadata as BitmapMetadata;
                    if (metadata != null)
                    {
                        DateTime date;
                        string stamp = metadata.GetQuery("/app1/ifd/exif/{ushort=36867}") as string;
                        if (DateTime.TryParseExact(stamp, "yyyy:MM:dd HH:mm:ss",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return date;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
            catch (NotSupportedException) { }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
            catch (System.Runtime.InteropServices.COMException) { }
            catch (FormatException) { }
            try { return File.GetLastWriteTime(file); }
            catch (IOException) { return DateTime.MinValue; }
            catch (UnauthorizedAccessException) { return DateTime.MinValue; }
            catch (SecurityException) { return DateTime.MinValue; }
        }

        private static bool IsTitle(string text)
        {
            text = text.Trim();
            return text.Any(char.IsLetter) && !GenericNames.Contains(text) && text.Length <= 180 && !text.Any(char.IsControl);
        }

        private static string AlbumName(DirectoryInfo parent, string selection)
        {
            // A copied album may have lost PS5/CREATE/Screenshots. At the selection boundary, the
            // first folder under a backup is its game album. Date folders are organization only.
            var album = parent;
            while (album.Parent != null && !Paths.Equals(album.FullName, selection)
                && !Paths.Equals(album.Parent.FullName, selection)) album = album.Parent;
            if (album.Parent != null && PlausibleAlbum(album.Name)) return album.Name;
            var selected = new DirectoryInfo(selection);
            return selected.Parent != null && PlausibleAlbum(selected.Name) ? selected.Name : null;
        }

        private static bool PlausibleAlbum(string name)
        {
            if (!IsTitle(name) || Regex.IsMatch(name, @"^[0-9年月日\s._-]+$")) return false;
            string category = Regex.Replace(name, @"[\s._()-]*[0-9]+[\s._()-]*$", "").Trim();
            return !GenericNames.Contains(category);
        }

        private static string AppId(string text)
        {
            uint id;
            return uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0
                ? id.ToString(CultureInfo.InvariantCulture) : null;
        }

        private static bool IgnoreFolder(string path, ImportPlatform platform)
        {
            string name = Path.GetFileName(path);
            return Paths.Equals(name, "thumbnails") || Paths.Equals(name, "$RECYCLE.BIN") ||
                Paths.Equals(name, "System Volume Information") ||
                (platform == ImportPlatform.SteamDeck && (Paths.Equals(name, "steamapps") || Paths.Equals(name, "appcache")));
        }

        private static bool Within(string path, string managed)
        {
            return managed != null && (Paths.Equals(path, managed) ||
                path.StartsWith(managed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }

        private static bool SafeAncestors(string path)
        {
            for (var dir = new DirectoryInfo(path).Parent; dir != null; dir = dir.Parent)
                if (!Ordinary(dir.FullName, true) || Paths.Equals(dir.Name, "thumbnails")) return false;
            return Ordinary(path, Directory.Exists(path));
        }

        private static bool Ordinary(string path, bool directory)
        {
            try
            {
                FileAttributes masked = File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint);
                return masked == (directory ? FileAttributes.Directory : 0);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (SecurityException) { return false; }
        }

        private static string Full(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return null;
                string full = Path.GetFullPath(path);
                return full.Length > Path.GetPathRoot(full).Length ? full.TrimEnd('\\', '/') : full;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (IOException) { return null; }
            catch (SecurityException) { return null; }
        }
    }
}
