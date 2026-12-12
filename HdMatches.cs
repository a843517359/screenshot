using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;

namespace ShotBrowser
{
    internal sealed class HdConflictException : IOException
    {
        internal HdConflictException(string message) : base(message) { }
    }

    public sealed class HdPair
    {
        public string Source, Target;
        internal string SourceRoot;
    }

    public sealed class HdMatchResult
    {
        public List<HdPair> Pairs = new List<HdPair>();
        public int Ambiguous, Missing;
    }

    public static class HdMatches
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private static readonly Regex Name = new Regex(
            @"^(?:(?<id>[1-9][0-9]{0,19})_)?(?<stem>(?<date>[0-9]{14})_[0-9]+)$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private sealed class Row
        {
            public Shot Shot;
            public string Stem, Target;
            public bool Selected, Conflict;
            public HashSet<string> Sources = new HashSet<string>(Paths);
        }

        public static HdMatchResult Find(IEnumerable<Shot> allShots, string gameId, string steamRoot,
            string explicitPngFolder, ISet<string> allowedShotKeys = null, CancellationToken token = default(CancellationToken))
        {
            var result = new HdMatchResult();
            var rows = new List<Row>();
            var owners = new Dictionary<string, List<Row>>(Paths);
            string root = Full(steamRoot);
            string userData = root == null ? null : Path.Combine(root, "userdata") + Path.DirectorySeparatorChar;
            foreach (Shot shot in allShots ?? Enumerable.Empty<Shot>())
            {
                token.ThrowIfCancellationRequested();
                if (shot == null || shot.Platform != "Steam" || shot.ArchiveFolder != null || !Numeric(shot.GameId)) continue;
                var row = new Row { Shot = shot, Selected = (string.IsNullOrEmpty(gameId) || shot.GameId == gameId)
                    && (allowedShotKeys == null || allowedShotKeys.Contains(shot.Key)), Conflict = shot.SteamCaptureKey != null };
                rows.Add(row);
                string keyOwner = null;
                string key = shot.SteamCaptureKey ?? shot.Key;
                if (!string.IsNullOrEmpty(key))
                {
                    int bar = key.LastIndexOf('|');
                    string prefix = shot.GameId + "/";
                    if (bar >= 0 && key.Substring(bar + 1).StartsWith(prefix, StringComparison.Ordinal))
                    {
                        keyOwner = key.Substring(0, bar);
                        row.Stem = key.Substring(bar + 1 + prefix.Length);
                    }
                }
                foreach (string item in shot.Files ?? Enumerable.Empty<string>())
                {
                    string file = Full(item);
                    if (file == null) continue;
                    string ext = Path.GetExtension(file);
                    if (!Paths.Equals(ext, ".png") && !Paths.Equals(ext, ".jpg") && !Paths.Equals(ext, ".jpeg")) continue;
                    Match match = CaptureName(file);
                    if (match == null || (match.Groups["id"].Success && match.Groups["id"].Value != shot.GameId))
                        continue;
                    string stem = match.Groups["stem"].Value;
                    if (row.Stem == null) row.Stem = stem;
                    if (row.Stem != stem) continue;
                    if (Paths.Equals(ext, ".png"))
                    {
                        List<Row> links;
                        if (!owners.TryGetValue(file, out links)) owners[file] = links = new List<Row>();
                        if (!links.Contains(row)) links.Add(row);
                    }
                    else if (row.Selected && !match.Groups["id"].Success &&
                        IsNative(file, userData, shot.GameId, keyOwner) && RegularFile(file))
                    {
                        if (row.Target != null && !Paths.Equals(row.Target, file)) row.Conflict = true;
                        row.Target = file;
                    }
                }
            }
            var relevant = new HashSet<string>(rows.Where(r => r.Selected && r.Target != null).Select(r => r.Stem));
            var knownGames = new HashSet<string>(rows.Select(r => r.Shot.GameId));
            var byStem = rows.Where(r => r.Stem != null && relevant.Contains(r.Stem)).ToLookup(r => r.Stem);
            foreach (var repeated in rows.Where(r => r.Target != null).GroupBy(r => r.Target, Paths).Where(g => g.Count() > 1))
                foreach (Row row in repeated) row.Conflict = true;

            bool manual = !string.IsNullOrWhiteSpace(explicitPngFolder);
            string folder = manual ? Full(explicitPngFolder) : null;
            IEnumerable<string> sources = manual ? Pngs(folder, token) : owners.Keys.AsEnumerable();
            foreach (string file in sources)
            {
                token.ThrowIfCancellationRequested();
                Match match = CaptureName(file);
                if (match == null) continue;
                string stem = match.Groups["stem"].Value;
                if (!relevant.Contains(stem) || !RegularFile(file)) continue;
                string folderId = SourceFolderId(file, folder, knownGames);
                string id = match.Groups["id"].Success ? match.Groups["id"].Value : folderId;
                if (id == null || (folderId != null && id != folderId))
                {
                    foreach (Row row in byStem[stem])
                    {
                        if (row.Target != null && Paths.Equals(Path.GetDirectoryName(file), Path.GetDirectoryName(row.Target)))
                            row.Sources.Add(file);
                        else if (id == null || id == row.Shot.GameId || folderId == row.Shot.GameId) row.Conflict = true;
                    }
                    continue;
                }
                List<Row> known;
                IEnumerable<Row> possible = owners.TryGetValue(file, out known) ? (IEnumerable<Row>)known : byStem[stem];
                var candidates = possible.Where(r => r.Stem == stem && r.Shot.GameId == id).ToList();
                if (known != null && candidates.All(r => r.Shot.Key != null && r.Shot.Key.StartsWith("external:", StringComparison.Ordinal)))
                {
                    // The catalog kept this file separate because its Steam account
                    // could not be established. Never guess between local accounts.
                    foreach (Row row in byStem[stem].Where(r => r.Shot.GameId == id)) row.Conflict = true;
                    continue;
                }
                if (candidates.Count == 1) candidates[0].Sources.Add(file);
                else foreach (Row row in candidates) row.Conflict = true;
            }
            foreach (Row row in rows.Where(r => r.Selected).OrderBy(r => r.Target, Paths))
            {
                token.ThrowIfCancellationRequested();
                if (row.Target == null && row.Shot.SteamCaptureKey != null) continue;
                if (row.Target == null) result.Missing++;
                else if (row.Conflict || row.Sources.Count > 1) result.Ambiguous++;
                else if (row.Sources.Count == 0) result.Missing++;
                else
                {
                    string source = row.Sources.First();
                    // Pixel validation runs against the already decoded, locked inputs
                    // in HdEncoder, so batch matching never decodes the whole library.
                    if (!SameCapture(source, row.Target, folder))
                        result.Ambiguous++;
                    else result.Pairs.Add(new HdPair { Source = source, Target = row.Target, SourceRoot = folder });
                }
            }
            return result;
        }

        internal static bool SameCapture(string source, string target, string root)
        {
            Match png = CaptureName(source), jpg = CaptureName(target);
            if (png == null || jpg == null || jpg.Groups["id"].Success ||
                png.Groups["stem"].Value != jpg.Groups["stem"].Value) return false;
            string[] parts = target.Split(Path.DirectorySeparatorChar);
            int count = parts.Length;
            if (count < 8 || !Paths.Equals(parts[count - 7], "userdata") || !Numeric(parts[count - 6]) ||
                parts[count - 5] != "760" || !Paths.Equals(parts[count - 4], "remote") ||
                !Paths.Equals(parts[count - 2], "screenshots")) return false;
            string game = parts[count - 3];
            if (!Numeric(game)) return false;
            string folder = SourceFolderId(source, root, new HashSet<string> { game });
            if (folder != null && folder != game) return false;
            if (png.Groups["id"].Success) return png.Groups["id"].Value == game;
            return folder == game || Paths.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(target));
        }

        private static bool IsNative(string file, string userData, string gameId, string keyOwner)
        {
            if (userData == null || !file.StartsWith(userData, StringComparison.OrdinalIgnoreCase)) return false;
            string[] parts = file.Substring(userData.Length).Split(Path.DirectorySeparatorChar);
            return parts.Length == 6 && Numeric(parts[0]) && (keyOwner == null || keyOwner == parts[0])
                && parts[1] == "760" && Paths.Equals(parts[2], "remote") && parts[3] == gameId
                && Paths.Equals(parts[4], "screenshots");
        }

        private static Match CaptureName(string file)
        {
            Match m = Name.Match(Path.GetFileNameWithoutExtension(file));
            DateTime date;
            return m.Success && DateTime.TryParseExact(m.Groups["date"].Value, "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date) ? m : null;
        }

        private static bool Numeric(string value)
        {
            return !string.IsNullOrEmpty(value) && value.Length <= 20 && value.All(c => c >= '0' && c <= '9');
        }

        private static string SourceFolderId(string file, string root, HashSet<string> knownGames)
        {
            // In automatic mode the catalog already knows the game's account and app. Only the immediate
            // folder can add an independent AppID hint. In manual mode support AppID/nested/date.png too.
            string numericFolder = null;
            for (DirectoryInfo dir = new FileInfo(file).Directory; dir != null; dir = dir.Parent)
            {
                if (knownGames.Contains(dir.Name)) return dir.Name;
                if (numericFolder == null && Numeric(dir.Name)) numericFolder = dir.Name;
                if (root == null || Paths.Equals(dir.FullName, root)) break;
            }
            return numericFolder;
        }

        private static IEnumerable<string> Pngs(string root, CancellationToken token)
        {
            if (root == null || !Directory.Exists(root)) yield break;
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
                if (Paths.Equals(dir.Name, "thumbnails") || !OrdinaryDirectory(dir.FullName)) yield break;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string dir = pending.Pop();
                if (!OrdinaryDirectory(dir) || Paths.Equals(Path.GetFileName(dir), "thumbnails")) continue;
                string[] files, children;
                try
                {
                    files = Directory.GetFiles(dir, "*.png");
                    children = Directory.GetDirectories(dir);
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                catch (SecurityException) { continue; }
                foreach (string file in files)
                    if (Paths.Equals(Path.GetExtension(file), ".png")) yield return file;
                foreach (string child in children) pending.Push(child);
            }
        }

        private static bool OrdinaryDirectory(string path)
        {
            try
            {
                return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    == FileAttributes.Directory;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (SecurityException) { return false; }
        }

        private static bool RegularFile(string path)
        {
            try { return FileActions.IsRegularFile(path); }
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
