using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace ShotBrowser
{
    public static class GalleryArchive
    {
        private const string Index = ".shotbrowser-album.xml";
        private const string Pending = ".shotbrowser-album-pending.xml";
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private static readonly HashSet<string> Images = new HashSet<string>(
            new[] { ".png", ".avif", ".jxr", ".jpg", ".jpeg", ".tga", ".bmp", ".webp" }, Paths);
        private static readonly Regex Reserved = new Regex(
            @"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase);

        private sealed class Move
        {
            public string Kind, Source, Relative;
        }

        private sealed class Plan
        {
            public string Id = Guid.NewGuid().ToString("N");
            public string Game, Name, Platform;
            public bool External;
            public List<Move> Moves = new List<Move>();
            public List<Shot> Rows = new List<Shot>();
        }

        public static string CompletedRoot(string workingRoot)
        {
            var working = new DirectoryInfo(Full(workingRoot));
            if (working.Parent == null || Paths.Equals(working.Name, "已完成")) throw new IOException("整理中图库目录无效。");
            return Path.Combine(working.Parent.FullName, "已完成");
        }

        public static string SuggestName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            string text = new string((name ?? "").Select(c => invalid.Contains(c) ? '_' : c).ToArray());
            text = text.Trim().Trim('.').Trim();
            if (text.Length > 100) text = text.Substring(0,100).TrimEnd(' ','.');
            if (text.Length == 0) text = "游戏截图";
            return Reserved.IsMatch(text) ? "_" + text : text;
        }

        public static string Archive(string workingRoot, string steamRoot, string gameId, string gameName,
            string platform, List<Shot> shots, string directoryName, bool includeExternal)
        {
            return Archive(workingRoot, steamRoot, gameId, gameName, platform, shots, directoryName, includeExternal, null);
        }

        private static string Archive(string workingRoot, string steamRoot, string gameId, string gameName,
            string platform, List<Shot> shots, string directoryName, bool includeExternal, Func<string[],bool> confirmMissing)
        {
            string working = Full(workingRoot);
            string steam = string.IsNullOrWhiteSpace(steamRoot) ? null : Full(steamRoot);
            string completed = CompletedRoot(working);
            string folder = Path.Combine(completed, FolderName(directoryName));
            if (!PlatformValid(platform) || string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(gameName))
                throw new ArgumentException("请选择单个平台及游戏。");
            List<Shot> selected = (shots ?? new List<Shot>()).Where(s => s != null && s.Platform == platform &&
                s.GameId == gameId && string.IsNullOrEmpty(s.ArchiveFolder)).ToList();
            return Locked(delegate
            {
                AlbumTransfer.EnsureDirectory(completed);
                Plan plan;
                bool existing = Directory.Exists(folder);
                if (existing)
                {
                    string pending = Path.Combine(folder, Pending);
                    if (!RealDirectory(folder) || !FileActions.IsRegularFile(pending) || File.Exists(Path.Combine(folder, Index)))
                        throw new IOException("目标文件夹已存在，请选择其他名称。");
                    plan = Load(pending, true);
                    if (plan.Platform != platform || plan.Game != gameId || plan.External != includeExternal)
                        throw new IOException("同名文件夹中有另一项未完成归档，请选择其他名称。");
                }
                else
                {
                    plan = Build(working, steam, gameId, gameName, platform, selected, includeExternal);
                    if (plan.Rows.Count == 0) throw new IOException("没有可移动的截图。仅有外部副本时，请勾选移动外部原图。");
                }
                ValidateMoves(plan, working, steam, folder);
                string progress = Path.Combine(folder,".shotbrowser-progress-" + plan.Id);
                var finished = existing ? ReadProgress(progress) : new HashSet<int>();
                var missing = FindMissingFiles(plan, folder, finished);
                if (missing.Count > 0)
                {
                    if (!existing) throw new IOException("截图已变动，请刷新图库后重新归档。" + Environment.NewLine + missing.First());
                    if (confirmMissing == null)
                        throw new IOException("有 " + missing.Count + " 份图片缺失。请到「已完成」选中此目录，点击「继续归档」确认处理方式。");
                    if (!confirmMissing(missing.OrderBy(p => p, Paths).ToArray()))
                        throw new OperationCanceledException("已暂停归档。补回缺失的图片后，可再次点击「继续归档」。");
                }
                if (!existing) PublishPlan(completed, folder, plan);
                try
                {
                    for (int i = 0; i < plan.Moves.Count; i++)
                    {
                        // After a partial archive the user may play again. A new folder at the old
                        // Steam path belongs to the next session. Never move a completed source twice.
                        if (finished.Contains(i)) continue;
                        Move move = plan.Moves[i];
                        string dest = Resolve(folder, move.Relative, move.Kind == "steam");
                        if (move.Kind == "file")
                        {
                            if (FileActions.IsRegularFile(move.Source))
                            {
                                AlbumTransfer.EnsureDirectory(Path.GetDirectoryName(dest));
                                AlbumTransfer.MoveFile(move.Source, dest);
                            }
                            else if (!missing.Contains(move.Relative) && !FileActions.IsRegularFile(dest))
                                throw new IOException("找不到外部截图：" + move.Source);
                        }
                        else if (RealDirectory(move.Source))
                        {
                            AlbumTransfer.EnsureDirectory(Path.GetDirectoryName(dest));
                            if (move.Relative == ".") AlbumTransfer.MoveDirectoryInto(move.Source, dest);
                            else AlbumTransfer.MoveDirectory(move.Source, dest);
                        }
                        else if (!RealDirectory(dest) && !missing.Any(p => p.StartsWith(move.Relative + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                            throw new IOException("找不到原目录及已归档目录：" + move.Source);
                        using (var stream = new FileStream(progress,FileMode.Append,FileAccess.Write,FileShare.Read))
                        {
                            byte[] entry = Encoding.ASCII.GetBytes(i.ToString(CultureInfo.InvariantCulture) + "\n");
                            stream.Write(entry,0,entry.Length);
                            stream.Flush(true);
                        }
                    }
                    foreach (var row in plan.Rows)
                        foreach (string relative in row.Files)
                            if (!missing.Contains(relative) && !FileActions.IsRegularFile(Resolve(folder, relative, false)))
                                throw new IOException("归档文件尚不完整：" + relative);
                    File.Move(Path.Combine(folder, Pending), Path.Combine(folder, Index));
                    // Receipts are harmless if a sharing violation delays cleanup after publication.
                    try { File.Delete(progress); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                catch (Exception ex)
                {
                    throw new IOException("归档尚未完成。到“已完成”选择这个目录，点击“继续归档”。" +
                        Environment.NewLine + folder + Environment.NewLine + ex.Message, ex);
                }
                return folder;
            });
        }

        // Match each image to its original move, even in pre-existing, partially transferred albums.
        // A completed move's old path may already contain a later session's screenshots.
        private static HashSet<string> FindMissingFiles(Plan plan, string folder, HashSet<int> finished)
        {
            var missing = new HashSet<string>(Paths);
            var targets = new Dictionary<string,int>(Paths);
            for (int i = 0; i < plan.Moves.Count; i++) targets.Add(plan.Moves[i].Relative, i);
            foreach (var relative in plan.Rows.SelectMany(row => row.Files))
            {
                if (FileActions.IsRegularFile(Resolve(folder, relative, false))) continue;
                string target = relative;
                int index;
                while (!targets.TryGetValue(target, out index))
                {
                    if (target == ".") throw new InvalidDataException("归档清单中找不到图片的来源：" + relative);
                    target = Path.GetDirectoryName(target);
                    if (String.IsNullOrEmpty(target)) target = ".";
                }
                var move = plan.Moves[index];
                string source = move.Source;
                if (move.Kind != "file")
                {
                    string suffix = target == "." ? relative : relative.Substring(target.Length + 1);
                    source = Resolve(source, suffix, false);
                }
                if (finished.Contains(index) || !FileActions.IsRegularFile(source)) missing.Add(relative);
            }
            return missing;
        }

        private static Plan Build(string working, string steam, string game, string name, string platform,
            List<Shot> selected, bool external)
        {
            var plan = new Plan { Game = game, Name = name, Platform = platform, External = external };
            var locations = new Dictionary<string,string>(Paths);
            if (platform == "Steam")
            {
                if (!Numeric(game)) throw new IOException("Steam 游戏编号无效。");
                var native = new Dictionary<string,string>(Paths);
                foreach (Shot shot in selected)
                {
                    string owner, stem;
                    SplitSteamKey(shot, out owner, out stem);
                    if (!Numeric(owner) || steam == null) continue;
                    string source = Path.Combine(steam, "userdata", owner, "760", "remote", game);
                    string screens = Path.Combine(source, "screenshots");
                    if (shot.Files.Any(f => IsDirectImage(f, screens, stem)))
                        native[source] = owner;
                }
                foreach (var entry in native)
                {
                    bool useRoot = native.Count == 1 && !new[] { Index, Pending, "外部原图" }.Any(n =>
                        File.Exists(Path.Combine(entry.Key,n)) || Directory.Exists(Path.Combine(entry.Key,n)));
                    string relative = useRoot ? "." : Path.Combine("Steam",entry.Value);
                    plan.Moves.Add(new Move { Kind = "steam", Source = entry.Key, Relative = relative });
                }
                var sourceFolders = new Dictionary<string,string>(Paths);
                foreach (Shot shot in selected)
                {
                    string owner, stem;
                    SplitSteamKey(shot, out owner, out stem);
                    if (stem == null) continue;
                    Move home = Numeric(owner) && steam != null ? plan.Moves.FirstOrDefault(m =>
                        m.Kind == "steam" && Paths.Equals(m.Source, Path.Combine(steam,"userdata",owner,"760","remote",game))) : null;
                    var entry = NewRow(shot);
                    foreach (string file in shot.Files)
                    {
                        string path = Full(file);
                        if (!Images.Contains(Path.GetExtension(path))) continue;
                        if (home != null && IsDirectImage(path, Path.Combine(home.Source,"screenshots"), stem))
                            entry.Files.Add(Rel(home.Relative, Path.Combine("screenshots", Path.GetFileName(path))));
                        else if (external && ExternalFile(path, game, stem))
                        {
                            string mapped;
                            if (!locations.TryGetValue(path, out mapped))
                            {
                                string parent = Path.GetDirectoryName(path);
                                string bucket;
                                if (!sourceFolders.TryGetValue(parent, out bucket))
                                {
                                    bucket = (sourceFolders.Count + 1).ToString(CultureInfo.InvariantCulture);
                                    sourceFolders.Add(parent,bucket);
                                }
                                mapped = Path.Combine("外部原图",bucket,Path.GetFileName(path));
                                plan.Moves.Add(new Move { Kind = "file", Source = path, Relative = mapped });
                                locations.Add(path,mapped);
                            }
                            entry.Files.Add(mapped);
                        }
                    }
                    if (home != null && shot.Thumbnail != null &&
                        IsDirectImage(shot.Thumbnail,Path.Combine(home.Source,"screenshots","thumbnails"),stem) &&
                        FileActions.IsRegularFile(shot.Thumbnail))
                        entry.Thumbnail = Rel(home.Relative, Path.Combine("screenshots","thumbnails",Path.GetFileName(shot.Thumbnail)));
                    if (entry.Files.Count != 0) plan.Rows.Add(entry);
                }
            }
            else
            {
                // ImportedLibrary validates the persisted record's platform, game ID, and capture metadata.
                var owned = new HashSet<string>(ImportedLibrary.Read(working).Where(s => s.Platform == platform && s.GameId == game)
                    .SelectMany(s => s.Files), Paths);
                foreach (Shot shot in selected)
                {
                    var row = NewRow(shot);
                    foreach (string file in shot.Files)
                    {
                        string path = Full(file);
                        if (!owned.Contains(path)) throw new IOException("所选图片与导入记录不匹配，请刷新图库。");
                        string dir = Path.GetDirectoryName(path), relative;
                        if (!locations.TryGetValue(dir, out relative))
                        {
                            relative = Path.Combine(platform,Path.GetFileName(dir));
                            plan.Moves.Add(new Move { Kind = "record", Source = dir, Relative = relative });
                            locations.Add(dir,relative);
                        }
                        row.Files.Add(Path.Combine(relative,Path.GetFileName(path)));
                    }
                    if (row.Files.Count > 0) plan.Rows.Add(row);
                }
            }
            return plan;
        }

        private static Shot NewRow(Shot source)
        {
            return new Shot { Key = source.Key, Taken = source.Taken };
        }

        private static HashSet<int> ReadProgress(string path)
        {
            var result = new HashSet<int>();
            if (!FileActions.IsRegularFile(path)) return result;
            var file = new FileInfo(path);
            if (file.Length > 16 * 1024 * 1024) throw new InvalidDataException("归档进度文件异常。");
            string data = File.ReadAllText(path,Encoding.ASCII);
            int newline = data.LastIndexOf('\n');
            if (newline < 0) return result;
            foreach (string row in data.Substring(0,newline).Split('\n'))
            {
                int index;
                if (int.TryParse(row,NumberStyles.None,CultureInfo.InvariantCulture,out index)) result.Add(index);
            }
            return result;
        }

        private static void SplitSteamKey(Shot shot, out string owner, out string stem)
        {
            owner = stem = null;
            string key = shot.SteamCaptureKey ?? shot.Key ?? "";
            int bar = key.LastIndexOf('|');
            string prefix = shot.GameId + "/";
            if (bar < 0 || !key.Substring(bar + 1).StartsWith(prefix,StringComparison.Ordinal)) return;
            string value = key.Substring(bar + 1 + prefix.Length);
            if (!Leaf(value)) return;
            owner = key.Substring(0,bar);
            stem = value;
        }

        private static bool ExternalFile(string path, string game, string stem)
        {
            if (!Images.Contains(Path.GetExtension(path)) || !Regex.IsMatch(stem ?? "",@"^[0-9]{14}_[0-9]+$")) return false;
            string actual = Path.GetFileNameWithoutExtension(path);
            if (actual != game + "_" + stem && !(actual == stem && Path.GetFileName(Path.GetDirectoryName(path)) == game))
                return false;
            return !path.Split('\\','/').Any(p => Paths.Equals(p,"userdata") || Paths.Equals(p,"steamapps") ||
                Paths.Equals(p,"thumbnails"));
        }

        private static bool IsDirectImage(string path, string parent, string stem)
        {
            return path != null && Paths.Equals(Path.GetDirectoryName(Full(path)), parent) &&
                Images.Contains(Path.GetExtension(path)) && Paths.Equals(Path.GetFileNameWithoutExtension(path), stem);
        }

        private static void ValidateMoves(Plan plan, string working, string steam, string folder)
        {
            var destinations = new HashSet<string>(Paths);
            var sources = new HashSet<string>(Paths);
            foreach (Move move in plan.Moves)
            {
                string src = Full(move.Source), dest = Resolve(folder,move.Relative,move.Kind == "steam");
                if (Inside(src,folder) || Inside(folder,src) || !destinations.Add(dest) || !sources.Add(src))
                    throw new IOException("归档的来源与目标重叠。");
                switch (move.Kind)
                {
                    case "steam":
                        string prefix = steam == null ? null : Path.Combine(steam,"userdata") + Path.DirectorySeparatorChar;
                        string[] parts = prefix != null && src.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)
                            ? src.Substring(prefix.Length).Split(Path.DirectorySeparatorChar) : new string[0];
                        if (plan.Platform != "Steam" || !Numeric(plan.Game) || parts.Length != 4 || !Numeric(parts[0]) ||
                            parts[1] != "760" || !Paths.Equals(parts[2],"remote") || parts[3] != plan.Game ||
                            !(move.Relative == "." || Paths.Equals(move.Relative,Path.Combine("Steam",parts[0]))))
                            throw new IOException("Steam 截图来源与游戏或账号不匹配。");
                        break;
                    case "record":
                        string hash = Path.GetFileName(src);
                        if (plan.Platform == "Steam" || !Regex.IsMatch(hash,@"^[a-f0-9]{64}$") ||
                            !Paths.Equals(src,Path.Combine(working,plan.Platform,hash)) ||
                            !Paths.Equals(move.Relative,Path.Combine(plan.Platform,hash))) throw new IOException("导入图库记录路径无效。");
                        string info = Path.Combine(src,"capture.info");
                        if (!FileActions.IsRegularFile(info)) info = Path.Combine(dest,"capture.info");
                        if (!FileActions.IsRegularFile(info))
                        {
                            if (!RealDirectory(src) && !RealDirectory(dest)) break;
                            throw new IOException("找不到导入记录信息：" + src);
                        }
                        if (ImportedLibrary.RecordGameId(Path.GetDirectoryName(info),plan.Platform) != plan.Game)
                            throw new IOException("导入截图不属于此游戏。");
                        break;
                    case "file":
                        string body = Path.GetFileNameWithoutExtension(src);
                        string stamp = body.StartsWith(plan.Game + "_",StringComparison.Ordinal) ? body.Substring(plan.Game.Length+1) : body;
                        string[] rel = move.Relative.Split(Path.DirectorySeparatorChar);
                        if (plan.Platform != "Steam" || !plan.External || !Numeric(plan.Game) || !ExternalFile(src,plan.Game,stamp) ||
                            Inside(src,working) || Inside(src,CompletedRoot(working)) || rel.Length != 3 ||
                            rel[0] != "外部原图" || !Numeric(rel[1]) || !Paths.Equals(rel[2],Path.GetFileName(src)))
                            throw new IOException("外部截图路径不属于此游戏。");
                        break;
                    default: throw new InvalidDataException("未知的归档记录类型。");
                }
            }
            foreach (Shot row in plan.Rows)
            {
                foreach (string rel in row.Files)
                    if (!Images.Contains(Path.GetExtension(Resolve(folder,rel,false)))) throw new InvalidDataException();
                if (row.Thumbnail != null) Resolve(folder,row.Thumbnail,false);
            }
        }

        public static List<Shot> Read(string workingRoot)
        {
            return Read(workingRoot, null);
        }

        public static List<Shot> Read(string workingRoot, List<string> warnings)
        {
            return ReadAlbums(workingRoot, warnings, null);
        }

        internal static IEnumerable<string> ImportedFiles(string workingRoot, string platform)
        {
            // Deduplication needs file paths, including any files already transferred by a pending
            // transaction. It does not need to decode the library to group visual variants.
            return ReadAlbums(workingRoot, null, platform).SelectMany(row => row.Files);
        }

        private static List<Shot> ReadAlbums(string workingRoot, List<string> warnings, string importedPlatform)
        {
            string completed = CompletedRoot(workingRoot);
            var rows = new List<Shot>();
            foreach (string folder in AlbumFolders(completed, warnings))
            {
                if (Path.GetFileName(folder).StartsWith(".",StringComparison.Ordinal)) continue;
                try
                {
                    if (!RealDirectory(folder)) continue;
                    string index = Path.Combine(folder,Index);
                    bool pending = !FileActions.IsRegularFile(index);
                    if (pending) index = Path.Combine(folder,Pending);
                    if (!FileActions.IsRegularFile(index))
                    {
                        if (warnings != null) warnings.Add("未找到归档清单，请检查目录：" + folder);
                        continue;
                    }
                    Plan plan = Load(index, importedPlatform == null, importedPlatform);
                    if (plan == null) continue;
                    var albumRows = new List<Shot>();
                    foreach (Shot entry in plan.Rows)
                    {
                        var row = new Shot { GameId = plan.Game, GameName = plan.Name, Platform = plan.Platform,
                            Key = "archive|" + plan.Id + "|" + entry.Key, Taken = entry.Taken, ArchiveFolder = folder };
                        foreach (string relative in entry.Files)
                        {
                            string path = Resolve(folder,relative,false);
                            if (Images.Contains(Path.GetExtension(path)) && FileActions.IsRegularFile(path)) row.Files.Add(path);
                        }
                        if (entry.Thumbnail != null)
                        {
                            string thumb = Resolve(folder,entry.Thumbnail,false);
                            if (Images.Contains(Path.GetExtension(thumb)) && FileActions.IsRegularFile(thumb)) row.Thumbnail = thumb;
                        }
                        if (row.Files.Count == 0) continue;
                        // Old Deck imports paired pictures solely by AppID and time, even across
                        // accounts. Expose unrelated captures separately without rewriting the album.
                        if (importedPlatform == null && row.Platform == "Steam Deck" &&
                            row.Files.Skip(1).Any(file => !ImageMatch.SameScene(row.Files[0], file)))
                        {
                            foreach (string file in row.Files)
                                albumRows.Add(new Shot { GameId = row.GameId, GameName = row.GameName,
                                    Key = row.Key + "|" + file.Substring(folder.Length + 1), Taken = row.Taken,
                                    Platform = row.Platform, ArchiveFolder = folder, Files = new List<string> { file } });
                        }
                        else albumRows.Add(row);
                    }
                    if (plan.Platform == "Steam") DiscoverNativeCaptures(folder,plan,albumRows);
                    rows.AddRange(albumRows);
                    if (warnings != null && !pending && albumRows.Count == 0)
                        warnings.Add("未找到清单中的任何图片，请检查目录：" + folder);
                }
                catch (Exception ex)
                {
                    if (!IsReadError(ex)) throw;
                    if (warnings != null) warnings.Add("归档读取失败：" + folder + "（" + ex.Message + "）");
                }
            }
            return rows.OrderByDescending(r=>r.Taken).ThenBy(r=>r.Key,StringComparer.Ordinal).ToList();
        }

        private static void DiscoverNativeCaptures(string folder, Plan plan, List<Shot> rows)
        {
            // A game can take another screenshot after the UI scan but before its whole directory
            // moves. Enumerate the archived screenshots directory as well as the indexed visible rows.
            var known = new HashSet<string>(rows.SelectMany(r=>r.Files),Paths);
            var byKey = rows.GroupBy(r=>r.Key,Paths).ToDictionary(g=>g.Key,g=>g.First(),Paths);
            foreach (Move move in plan.Moves.Where(m=>m.Kind == "steam"))
            {
                Match native = Regex.Match(move.Source ?? "",@"[\\/]userdata[\\/]([0-9]{1,20})[\\/]760[\\/]remote[\\/]([0-9]{1,20})$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!native.Success || native.Groups[2].Value != plan.Game) continue;
                string owner = native.Groups[1].Value;
                if (move.Relative != "." && !Paths.Equals(move.Relative,Path.Combine("Steam",owner))) continue;
                string screens = Path.Combine(Resolve(folder,move.Relative,true),"screenshots");
                if (!RealDirectory(screens)) continue;
                foreach (string file in Directory.GetFiles(screens))
                {
                    if (!Images.Contains(Path.GetExtension(file)) || !known.Add(file) || !FileActions.IsRegularFile(file)) continue;
                    string stem = Path.GetFileNameWithoutExtension(file);
                    string key = "archive|" + plan.Id + "|" + owner + "|" + plan.Game + "/" + stem;
                    Shot row;
                    if (!byKey.TryGetValue(key,out row))
                    {
                        DateTime date;
                        if (stem.Length < 14 || !DateTime.TryParseExact(stem.Substring(0,14),"yyyyMMddHHmmss",
                            CultureInfo.InvariantCulture,DateTimeStyles.None,out date)) date = File.GetLastWriteTime(file);
                        row = new Shot { Key = key, GameId = plan.Game, GameName = plan.Name, Taken = date,
                            Platform = "Steam", ArchiveFolder = folder };
                        byKey.Add(key,row);
                        rows.Add(row);
                    }
                    if (Paths.Equals(Path.GetExtension(file),".png")) row.Files.Insert(0,file);
                    else row.Files.Add(file);
                    string thumb = Path.Combine(screens,"thumbnails",Path.GetFileName(file));
                    if (row.Thumbnail == null && FileActions.IsRegularFile(thumb)) row.Thumbnail = thumb;
                }
            }
        }

        // A transfer may stop before a single image has arrived. A separate folder list keeps that
        // transaction reachable even when neither the working gallery nor the archive has photo rows.
        public static Dictionary<string,string> PendingFolders(string workingRoot)
        {
            var result = new Dictionary<string,string>(Paths);
            foreach (string folder in AlbumFolders(CompletedRoot(workingRoot)).OrderBy(f=>f,Paths))
            {
                if (Path.GetFileName(folder).StartsWith(".",StringComparison.Ordinal)) continue;
                try
                {
                    if (RealDirectory(folder) && FileActions.IsRegularFile(Path.Combine(folder,Pending)) &&
                        !File.Exists(Path.Combine(folder,Index))) result[folder] = Load(Path.Combine(folder,Pending),true).Platform;
                }
                // Read reports index errors to the user during the same scan.
                catch (Exception ex) { if (!IsReadError(ex)) throw; }
            }
            return result;
        }

        public static string ResumePending(string workingRoot, string steamRoot, string archiveFolder)
        {
            return ResumePending(workingRoot,steamRoot,archiveFolder,null);
        }

        public static string ResumePending(string workingRoot, string steamRoot, string archiveFolder, Func<string[],bool> confirmMissing)
        {
            string folder = Full(archiveFolder);
            if (!Paths.Equals(Path.GetDirectoryName(folder),CompletedRoot(workingRoot)) || !RealDirectory(folder) ||
                !FileActions.IsRegularFile(Path.Combine(folder,Pending))) throw new IOException("请选择待继续的归档文件夹。");
            Plan plan = Load(Path.Combine(folder,Pending),true);
            return Archive(workingRoot,steamRoot,plan.Game,plan.Name,plan.Platform,new List<Shot>(),Path.GetFileName(folder),plan.External,confirmMissing);
        }

        private static bool IsReadError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException ||
                ex is InvalidDataException || ex is XmlException || ex is ArgumentException ||
                ex is FormatException || ex is OverflowException || ex is NotSupportedException;
        }

        private static string[] AlbumFolders(string completed, List<string> warnings = null)
        {
            try { return RealDirectory(completed) ? Directory.GetDirectories(completed) : new string[0]; }
            catch (Exception ex)
            {
                if (!IsReadError(ex)) throw;
                if (warnings != null) warnings.Add("无法读取已完成目录：" + completed + "（" + ex.Message + "）");
                return new string[0];
            }
        }

        public static string Rename(string workingRoot, string archiveFolder, string directoryName)
        {
            string parent = CompletedRoot(workingRoot), source = Full(archiveFolder);
            if (!Paths.Equals(Path.GetDirectoryName(source),parent)) throw new IOException("只能重命名已完成图库中的游戏文件夹。");
            string target = Path.Combine(parent,FolderName(directoryName));
            return Locked(delegate
            {
                if (!RealDirectory(source) || !FileActions.IsRegularFile(Path.Combine(source,Index)))
                    throw new IOException("此文件夹不是已完成归档。");
                Load(Path.Combine(source,Index),false);
                if (Paths.Equals(source,target))
                {
                    if (Path.GetFileName(source) == Path.GetFileName(target)) return source;
                    string temp = Path.Combine(parent,"改名-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(source,temp);
                    try { Directory.Move(temp,target); }
                    catch { Directory.Move(temp,source); throw; }
                }
                else Directory.Move(source,target);
                return target;
            });
        }

        private static void PublishPlan(string parent, string folder, Plan plan)
        {
            string stage = Path.Combine(parent,".album-init-" + Guid.NewGuid().ToString("N"));
            AlbumTransfer.EnsureDirectory(stage);
            string file = Path.Combine(stage,Pending);
            try
            {
                var xml = new XElement("album", new XAttribute("version",1), new XAttribute("id",plan.Id),
                    new XAttribute("game",plan.Game), new XAttribute("name",plan.Name), new XAttribute("platform",plan.Platform),
                    new XAttribute("external",plan.External), plan.Moves.Select(m=>new XElement("move",new XAttribute("kind",m.Kind),
                    new XAttribute("source",m.Source),new XAttribute("to",m.Relative))),
                    plan.Rows.Select(r=>new XElement("shot",new XAttribute("key",r.Key ?? ""),new XAttribute("date",r.Taken.ToBinary()),
                    r.Thumbnail == null ? null : new XAttribute("thumbnail",r.Thumbnail), r.Files.Select(f=>new XElement("file",f)))));
                using (var stream = new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    xml.Save(stream,SaveOptions.DisableFormatting);
                    stream.Flush(true);
                }
                Directory.Move(stage,folder); // Exclusive publication: never merge an unrelated existing album.
            }
            finally
            {
                if (Directory.Exists(stage) && RealDirectory(stage))
                {
                    if (FileActions.IsRegularFile(file)) File.Delete(file);
                    Directory.Delete(stage,false);
                }
            }
        }

        private static Plan Load(string path, bool moves, string importedPlatform = null)
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 64L * 1024 * 1024 };
            XElement root;
            using (var stream = File.OpenRead(path))
            using (var reader = XmlReader.Create(stream,settings))
            {
                reader.MoveToContent();
                if (importedPlatform != null && reader.GetAttribute("platform") != importedPlatform) return null;
                root = XElement.Load(reader);
            }
            var plan = new Plan { Id = (string)root.Attribute("id"), Game = (string)root.Attribute("game"),
                Name = (string)root.Attribute("name"), Platform = (string)root.Attribute("platform"),
                External = (bool?)root.Attribute("external") ?? false };
            Guid guid;
            if (root.Name != "album" || (string)root.Attribute("version") != "1" || !Guid.TryParseExact(plan.Id,"N",out guid) ||
                !PlatformValid(plan.Platform) || string.IsNullOrWhiteSpace(plan.Game) || string.IsNullOrWhiteSpace(plan.Name))
                throw new InvalidDataException("归档信息已损坏。");
            if (moves)
                foreach (XElement e in root.Elements("move")) plan.Moves.Add(new Move { Kind = (string)e.Attribute("kind"),
                    Source = (string)e.Attribute("source"), Relative = (string)e.Attribute("to") });
            foreach (XElement e in root.Elements("shot"))
            {
                long date;
                if (!long.TryParse((string)e.Attribute("date"),NumberStyles.Integer,CultureInfo.InvariantCulture,out date))
                    throw new InvalidDataException("归档日期无效。");
                plan.Rows.Add(new Shot { Key = (string)e.Attribute("key"), Taken = DateTime.FromBinary(date),
                    Thumbnail = (string)e.Attribute("thumbnail"), Files = e.Elements("file").Select(f=>f.Value).ToList() });
            }
            if (plan.Rows.Count == 0 || (moves && plan.Moves.Count == 0)) throw new InvalidDataException("缺少归档记录。");
            return plan;
        }

        private static string Resolve(string folder, string relative, bool allowRoot)
        {
            if (allowRoot && relative == ".") return folder;
            if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative) ||
                relative.Split('\\','/').Any(p=>!Leaf(p))) throw new InvalidDataException("归档文件的相对路径无效。");
            string dest = Full(Path.Combine(folder,relative));
            if (!Inside(dest,folder) || Paths.Equals(dest,folder)) throw new InvalidDataException("归档路径越界。");
            return dest;
        }

        private static bool Leaf(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." && name.Length <= 255 &&
                !name.EndsWith(".",StringComparison.Ordinal) && !name.EndsWith(" ",StringComparison.Ordinal) &&
                name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !Reserved.IsMatch(name);
        }

        private static string FolderName(string name)
        {
            if (!IsValidName(name))
                throw new IOException("请使用有效的单个 Windows 文件夹名。");
            return name;
        }

        public static bool IsValidName(string name)
        {
            return Leaf(name) && !name.StartsWith(".",StringComparison.Ordinal) && name.Trim() == name;
        }

        private static string Full(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || !Path.IsPathRooted(path) || path.StartsWith(@"\\?\") ||
                path.StartsWith(@"\\.\") || path.IndexOf(':',2) >= 0 || !(path.StartsWith(@"\\") ||
                (path.Length >= 3 && path[1] == ':' && (path[2] == '/' || path[2] == '\\'))))
                throw new IOException("需要完整的文件系统路径。");
            var info = new DirectoryInfo(path);
            return info.Parent == null ? info.FullName : info.FullName.TrimEnd('\\','/');
        }

        private static bool RealDirectory(string path)
        {
            try
            {
                for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
                {
                    var a = File.GetAttributes(d.FullName);
                    if ((a & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new IOException("目录是链接或不是普通文件夹：" + d.FullName);
                }
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static bool Inside(string path,string parent)
        {
            return Paths.Equals(path,parent) || path.StartsWith(parent.TrimEnd('\\','/')+"\\",StringComparison.OrdinalIgnoreCase);
        }
        private static string Rel(string root,string suffix) { return root == "." ? suffix : Path.Combine(root,suffix); }
        private static bool PlatformValid(string value) { return value == "Steam" || value == "PS5" || value == "Steam Deck"; }
        private static bool Numeric(string value) { return !string.IsNullOrEmpty(value) && value.Length <= 20 && value.All(c=>c>='0' && c<='9'); }
        private static string Locked(Func<string> action)
        {
            using (var gate = new Mutex(false,@"Local\ShotBrowser.Archive"))
            {
                try { gate.WaitOne(); } catch (AbandonedMutexException) { }
                try { return action(); } finally { gate.ReleaseMutex(); }
            }
        }
    }
}
