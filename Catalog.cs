using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ShotBrowser
{
    public sealed class Shot
    {
        public string GameId, GameName, Key, Thumbnail;
        internal string SteamCaptureKey;
        public string Platform = "Steam";
        public string ArchiveFolder;
        public DateTime Taken;
        public List<string> Files = new List<string>();
    }

    public sealed class ScanResult
    {
        public List<Shot> Shots = new List<Shot>();
        public Dictionary<string, string> Games = new Dictionary<string, string>();
        public Dictionary<string, string> PendingFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Status, SteamRoot;
    }

    public static class Catalog
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private static readonly Regex Pairs = new Regex(
            @"""(?<key>[^""\r\n]+)""\s*""(?<value>(?:\\.|[^""\\])*)""",
            RegexOptions.Compiled);
        private static readonly Regex ExternalName = new Regex(
            @"^(?:(?<appid>[1-9][0-9]{0,19})_)?(?<stem>(?<time>[0-9]{14})_[0-9]+)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly string[] Formats = { ".png", ".avif", ".jxr", ".bmp", ".tga", ".webp", ".jpg", ".jpeg" };

        private sealed class Library
        {
            public string Path;
            public Dictionary<string, string> InstallPaths = new Dictionary<string, string>(Paths);
        }

        private sealed class Entry
        {
            public Shot Shot;
            public string Owner;
        }

        public static string DetectSteamRoot()
        {
            foreach (string candidate in new[] {
                RegistryValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"),
                RegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                RegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
            })
            {
                string root = Full(candidate);
                if (IsSteamRoot(root)) return root;
            }
            return "";
        }

        public static ScanResult Scan(string selectedPath, string externalPath)
        {
            var result = new ScanResult();
            string selected = string.IsNullOrWhiteSpace(selectedPath) ? DetectSteamRoot() : Full(selectedPath);
            if (!Directory.Exists(selected))
            {
                return WithoutSteam(externalPath, "请选择 Steam 安装目录、游戏库或已安装游戏目录。");
            }

            string selectedLibrary = null;
            string root = null;
            for (DirectoryInfo dir = new DirectoryInfo(selected); dir != null; dir = dir.Parent)
            {
                if (selectedLibrary == null && Directory.Exists(Path.Combine(dir.FullName, "steamapps")))
                    selectedLibrary = dir.FullName;
                if (IsSteamRoot(dir.FullName)) { root = dir.FullName; break; }
            }
            if (root == null) root = DetectSteamRoot();
            result.SteamRoot = root;
            if (string.IsNullOrEmpty(root))
            {
                return WithoutSteam(externalPath, "找不到 Steam 安装目录，请选择包含 userdata 的 Steam 主目录。");
            }

            var libraryPaths = new HashSet<string>(Paths) { root };
            var manifestNames = new Dictionary<string, string>();
            foreach (var pair in ReadPairs(Path.Combine(root, "steamapps", "libraryfolders.vdf")))
            {
                if (!Paths.Equals(pair.Key, "path") && !Digits(pair.Key)) continue;
                if (!Path.IsPathRooted(pair.Value)) continue;
                string path = Full(pair.Value);
                if (path != null) libraryPaths.Add(path);
            }
            if (selectedLibrary != null) libraryPaths.Add(selectedLibrary);
            var libraries = libraryPaths.Select(p => ReadLibrary(p, manifestNames)).ToList();
            HashSet<string> scope = null;
            if (!Paths.Equals(selected, root))
            {
                Library library = libraries.FirstOrDefault(l => Paths.Equals(l.Path, selectedLibrary));
                if (library != null)
                {
                    string apps = Path.Combine(library.Path, "steamapps");
                    string common = Path.Combine(apps, "common");
                    if (Paths.Equals(selected, library.Path) || Paths.Equals(selected, apps) || Paths.Equals(selected, common))
                        scope = new HashSet<string>(library.InstallPaths.Values);
                    else
                        scope = new HashSet<string>(library.InstallPaths.Where(p => Inside(selected, p.Key))
                            .Select(p => p.Value));
                }
                if (scope == null || scope.Count == 0)
                {
                    result.Status = "此目录没有匹配的 Steam 游戏清单。请选择 Steam 主目录、游戏库或游戏安装目录。";
                    return result;
                }
            }

            string active = RegistryValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "ActiveUser");
            string[] accounts = Dirs(Path.Combine(root, "userdata")).Where(d => Digits(Path.GetFileName(d)))
                .OrderByDescending(d => Path.GetFileName(d) == active).ThenBy(d => d, Paths).ToArray();
            return ScanSources(result, accounts, scope, manifestNames, externalPath);
        }

        private static ScanResult WithoutSteam(string externalPath, string message)
        {
            var result = new ScanResult { SteamRoot = "", Status = message };
            if (!Directory.Exists(Full(externalPath))) return result;
            ScanSources(result, new string[0], null, new Dictionary<string, string>(), externalPath);
            result.Status = "仅浏览外部截图目录。" + result.Status;
            return result;
        }

        private static ScanResult ScanSources(ScanResult result, string[] accounts, HashSet<string> scope,
            Dictionary<string, string> manifestNames, string externalPath)
        {
            var entries = new List<Entry>();
            var indexed = new Dictionary<string, List<Entry>>(Paths);
            var external = new Dictionary<string, HashSet<string>>(Paths);
            foreach (string account in accounts)
            {
                string owner = Path.GetFileName(account);
                foreach (string dir in Dirs(Path.Combine(account, "760", "remote")))
                {
                    string id = Path.GetFileName(dir);
                    if (!Digits(id) || (scope != null && !scope.Contains(id))) continue;
                    string screens = Path.Combine(dir, "screenshots");
                    foreach (var group in Files(screens).Where(IsImage).GroupBy(Path.GetFileNameWithoutExtension, Paths))
                    {
                        Entry entry = NewEntry(entries, indexed, owner, id, group.Key, group.First());
                        entry.Shot.Files.AddRange(group);
                        foreach (string file in group)
                        {
                            string thumb = Path.Combine(screens, "thumbnails", Path.GetFileName(file));
                            if (File.Exists(thumb)) { entry.Shot.Thumbnail = thumb; break; }
                        }
                    }
                }
                foreach (var pair in ReadPairs(Path.Combine(account, "config", "localconfig.vdf"), "InGameOverlayScreenshotSaveUncompressedPath"))
                {
                    if (!Path.IsPathRooted(pair.Value)) continue;
                    AddExternal(external, pair.Value, owner);
                }
            }
            AddExternal(external, externalPath, null);
            var seen = new HashSet<string>(Paths);
            var externalOnly = new Dictionary<string, Entry>(Paths);
            foreach (var source in external.OrderByDescending(s => s.Value.Count != 0))
            {
                var dirs = new List<string> { source.Key };
                // Also accept exports organized in AppID subfolders. Never recurse into a game install or image library.
                dirs.AddRange(Dirs(source.Key).Where(d => Digits(Path.GetFileName(d)) && !IsLink(d)));
                foreach (string dir in dirs)
                {
                    string dirId = Path.GetFileName(dir);
                    if (!Digits(dirId)) dirId = null;
                    foreach (string file in Files(dir))
                    {
                        if (!IsImage(file) || IsLink(file) || !seen.Add(file)) continue;
                        Match match = ExternalName.Match(Path.GetFileNameWithoutExtension(file));
                        DateTime taken;
                        if (!match.Success || !TryTime(match.Groups["time"].Value, out taken)) continue;
                        string id = match.Groups["appid"].Success ? match.Groups["appid"].Value : dirId;
                        // A flat, unprefixed date can be an unrelated camera picture.
                        if (id == null || (dirId != null && id != dirId) || (scope != null && !scope.Contains(id))) continue;
                        string stem = match.Groups["stem"].Value;
                        List<Entry> candidates;
                        Entry entry = null;
                        if (indexed.TryGetValue(id + "/" + stem, out candidates))
                        {
                            var eligible = candidates.Where(e => source.Value.Count == 0 || source.Value.Contains(e.Owner)).ToList();
                            if (eligible.Count == 1) entry = eligible[0];
                        }
                        if (entry == null)
                        {
                            string key = source.Key + "|" + id + "/" + stem;
                            if (!externalOnly.TryGetValue(key, out entry))
                            {
                                entry = NewEntry(entries, null, "external:" + source.Key, id, stem, file);
                                externalOnly.Add(key, entry);
                            }
                        }
                        if (!entry.Shot.Files.Contains(file, Paths)) entry.Shot.Files.Add(file);
                    }
                }
            }
            var gameIds = entries.Select(e => e.Shot.GameId).Distinct().ToArray();
            result.Games = ResolveNames(result.SteamRoot, gameIds, manifestNames);
            foreach (var entry in entries)
            {
                Shot shot = entry.Shot;
                shot.Files.Sort((a,b) => { int order = Rank(a).CompareTo(Rank(b)); return order != 0 ? order : Paths.Compare(a,b); });
                shot.GameName = result.Games[shot.GameId];
            }
            result.Shots = entries.SelectMany(e => SeparateConflicts(e.Shot)).OrderByDescending(s => s.Taken).ToList();
            result.Status = string.Format("找到 {0} 款游戏的 {1} 张截图。", result.Games.Count, result.Shots.Count);
            if (!string.IsNullOrWhiteSpace(externalPath) && !Directory.Exists(Full(externalPath)))
                result.Status += " 自选外部截图目录不可用。";
            return result;
        }

        // A normal PNG + JPEG pair is cheap to index. Multiple copies of one
        // format may be different captures, even when all timestamps agree.
        private static IEnumerable<Shot> SeparateConflicts(Shot shot)
        {
            if (shot.Files.Count <= 1 || (shot.Files.Count == 2 &&
                !Paths.Equals(ImageFormat(shot.Files[0]), ImageFormat(shot.Files[1]))))
            {
                yield return shot;
                yield break;
            }
            foreach (string path in shot.Files)
            {
                string thumb = Path.Combine(Path.GetDirectoryName(path), "thumbnails", Path.GetFileName(path));
                yield return new Shot {
                    Key = shot.Key + "|" + path, SteamCaptureKey = shot.Key, Taken = shot.Taken,
                    GameId = shot.GameId, GameName = shot.GameName, Files = new List<string> { path },
                    Thumbnail = Paths.Equals(shot.Thumbnail, thumb) ? thumb : null
                };
            }
        }

        private static string ImageFormat(string file)
        {
            string ext = Path.GetExtension(file);
            return Paths.Equals(ext, ".jpeg") ? ".jpg" : ext;
        }

        internal static Dictionary<string, string> ResolveNames(string root, string[] ids, Dictionary<string, string> known)
        {
            var names = SteamAppNames.Read(root, ids);
            foreach (string id in ids)
            {
                string name;
                if (!names.TryGetValue(id, out name) && !known.TryGetValue(id, out name))
                    name = RegistryValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\Apps\" + id, "Name");
                names[id] = String.IsNullOrWhiteSpace(name) ? "AppID " + id : name.Trim();
            }
            return names;
        }

        private static Entry NewEntry(List<Entry> entries, Dictionary<string, List<Entry>> index,
            string owner, string id, string stem, string file)
        {
            DateTime taken;
            if (stem.Length < 14 || !TryTime(stem.Substring(0,14), out taken)) taken = File.GetLastWriteTime(file);
            var shot = new Shot { Key = owner + "|" + id + "/" + stem, GameId = id, Taken = taken };
            var entry = new Entry { Owner = owner, Shot = shot };
            entries.Add(entry);
            if (index != null)
            {
                string key = id + "/" + stem;
                List<Entry> list;
                if (!index.TryGetValue(key, out list)) index[key] = list = new List<Entry>();
                list.Add(entry);
            }
            return entry;
        }

        private static bool IsSteamRoot(string path)
        {
            return path != null && (Directory.Exists(Path.Combine(path, "userdata")) ||
                File.Exists(Path.Combine(path, "steam.exe")));
        }

        private static Library ReadLibrary(string path, Dictionary<string, string> names)
        {
            var lib = new Library { Path = path };
            string apps = Path.Combine(path, "steamapps");
            foreach (string file in Files(apps, "appmanifest_*.acf"))
            {
                string id = Path.GetFileNameWithoutExtension(file).Substring("appmanifest_".Length);
                if (!Digits(id)) continue;
                var fields = new Dictionary<string, string>(Paths);
                foreach (var pair in ReadPairs(file))
                {
                    if (!fields.ContainsKey(pair.Key)) fields[pair.Key] = pair.Value;
                }
                string name, install, appId;
                if (fields.TryGetValue("appid", out appId) && appId != id) continue;
                if (fields.TryGetValue("name", out name) && name.Length != 0) names[id] = name;
                if (fields.TryGetValue("installdir", out install) && install.Length != 0)
                {
                    string common = Path.Combine(apps, "common");
                    string folder = Full(Path.Combine(common, install));
                    if (folder != null && Inside(folder, common) && !Paths.Equals(folder, common))
                        lib.InstallPaths[folder] = id;
                }
            }
            return lib;
        }

        private static void AddExternal(Dictionary<string, HashSet<string>> dirs, string path, string owner)
        {
            string folder = Full(path);
            if (!Directory.Exists(folder)) return;
            HashSet<string> owners;
            if (!dirs.TryGetValue(folder, out owners)) dirs[folder] = owners = new HashSet<string>();
            if (owner != null) owners.Add(owner);
        }

        private static bool Inside(string path, string folder)
        {
            return Paths.Equals(path, folder) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static string RegistryValue(string key, string name)
        {
            try { return Convert.ToString(Registry.GetValue(key, name, null), CultureInfo.InvariantCulture); }
            catch (SecurityException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (IOException) { return null; }
        }

        private static IEnumerable<KeyValuePair<string,string>> ReadPairs(string path, string requiredKey = null)
        {
            string[] lines = Safe(delegate { return File.ReadAllLines(path); });
            foreach (string line in lines)
            {
                if (requiredKey != null && line.IndexOf(requiredKey, StringComparison.OrdinalIgnoreCase) < 0) continue;
                foreach (Match match in Pairs.Matches(line))
                {
                    string key = match.Groups["key"].Value;
                    if (requiredKey != null && !Paths.Equals(key, requiredKey)) continue;
                    string val = match.Groups["value"].Value.Replace(@"\\", @"\").Replace("\\\"", "\"");
                    yield return new KeyValuePair<string, string>(key, val);
                }
            }
        }

        private static string Full(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                string full = Path.GetFullPath(path);
                return full.Length > Path.GetPathRoot(full).Length ? full.TrimEnd('\\','/') : full;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (IOException) { return null; }
            catch (SecurityException) { return null; }
        }

        private static bool Digits(string s)
        {
            ulong id;
            return !string.IsNullOrEmpty(s) && s.Length <= 20 && ulong.TryParse(s, NumberStyles.None,
                CultureInfo.InvariantCulture, out id);
        }

        private static bool TryTime(string s, out DateTime date)
        {
            return DateTime.TryParseExact(s, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }

        private static int Rank(string file) { return Array.IndexOf(Formats, Path.GetExtension(file).ToLowerInvariant()); }
        private static bool IsImage(string file) { return Rank(file) >= 0; }
        private static bool IsLink(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch (SecurityException) { return true; }
        }
        private static string[] Dirs(string path) { return Safe(delegate { return Directory.GetDirectories(path); }); }
        private static string[] Files(string path, string pattern = "*") { return Safe(delegate { return Directory.GetFiles(path, pattern); }); }
        private static string[] Safe(Func<string[]> read)
        {
            try { return read(); }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
            catch (SecurityException) { return new string[0]; }
            catch (ArgumentException) { return new string[0]; }
            catch (NotSupportedException) { return new string[0]; }
        }
    }
}
