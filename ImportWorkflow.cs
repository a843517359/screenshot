using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace ShotBrowser
{
    internal static class ImportWorkflow
    {
        public static ScanResult Load(string steamFolder, string pngFolder, string managedRoot)
        {
            var result = Catalog.Scan(steamFolder, pngFolder);
            string migrationStatus = "";
            if (String.Equals(managedRoot, ImportedLibrary.Root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(ImportedLibrary.LegacyRoot))
            {
                try
                {
                    int moved = AlbumTransfer.MigrateImports(ImportedLibrary.LegacyRoot, managedRoot);
                    if (moved > 0) migrationStatus = " 已迁移旧图库记录 " + moved + " 份。";
                }
                catch (Exception ex) { migrationStatus = " 旧图库迁移未完成：" + ex.Message; }
            }
            result.Status += migrationStatus;
            List<Shot> imported;
            try { imported = ImportedLibrary.Read(managedRoot); }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)) throw;
                result.Status += " 外部图库无法读取：" + ex.Message;
                return result;
            }
            if (imported.Count == 0) return result;
            var additionalIds = imported.Where(s => s.Platform == "Steam Deck" && !result.Games.ContainsKey(s.GameId))
                .Select(s => s.GameId).Distinct().ToArray();
            var names = Catalog.ResolveNames(result.SteamRoot, additionalIds, new Dictionary<string, string>());
            foreach (var shot in imported)
            {
                string title;
                if (shot.Platform == "Steam Deck")
                {
                    bool resolved = result.Games.TryGetValue(shot.GameId, out title) || names.TryGetValue(shot.GameId, out title);
                    if (resolved && (title != "AppID " + shot.GameId || String.IsNullOrWhiteSpace(shot.GameName)))
                        shot.GameName = title;
                }
                result.Games[shot.GameId] = shot.GameName;
            }
            result.Shots.AddRange(imported);
            result.Status = String.Format("{0} 款游戏 · {1} 张截图，其中 {2} 张来自外部导入。",
                result.Games.Count, result.Shots.Count, imported.Count) + migrationStatus;
            return result;
        }

        internal sealed class Result
        {
            public int Added, Duplicates, Archived, Skipped, Failed, SourcesMoved, SourcesKept;
            public bool Stopped;
            public bool MoveRequested;
            public string FirstError;
            public override string ToString()
            {
                string move = MoveRequested ? String.Format(" 已移走 {0} 个来源文件，{1} 个已入库但保留在来源位置。", SourcesMoved, SourcesKept) : "";
                string archived = Archived == 0 ? "" : " 已归档 " + Archived + " 个，已保留来源文件。";
                return String.Format("{0}新增 {1} 个图片文件，重复 {2}，跳过 {3}，导入失败 {4}。{5}{6}{7}",
                    Stopped ? "已停止。" : "", Added, Duplicates, Skipped, Failed, archived, move, FirstError);
            }
        }

        public static Result Copy(ImportRequest request, string managedRoot, string steamRoot,
            Dictionary<string,string> knownGames, HashSet<string> nativeFiles, IProgress<string> progress, CancellationToken token)
        {
            var found = request.Preview ?? ImportSources.Find(request.Paths, request.Platform, request.ManualGame, token, managedRoot);
            var items = found.Selected(request.IncludeUnrecognized);
            var result = new Result { Skipped = found.Skipped + (request.IncludeUnrecognized ? 0 : found.Unrecognized.Count),
                MoveRequested = request.MoveSources };
            if (items.Count == 0)
            {
                result.FirstError = request.Platform == ImportPlatform.SteamDeck
                    ? "未找到可识别的 Steam Deck 截图。仅含时间戳的散图可以填写游戏 AppID 后再导入。"
                    : found.Unrecognized.Count == 0 ? "未找到可导入的 PS5 图片。" : "文件夹中的图片需在预览中勾选后导入。";
                return result;
            }
            var names = request.Platform == ImportPlatform.SteamDeck
                ? Catalog.ResolveNames(steamRoot, items.Select(i => i.GameId).Distinct().ToArray(), knownGames)
                : new Dictionary<string,string>();
            var archived = ImportedLibrary.ArchivedRecords(managedRoot, request.Platform);
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < items.Count; i++)
            {
                if (token.IsCancellationRequested) { result.Stopped = true; break; }
                var item = items[i];
                if (i == 0 || timer.ElapsedMilliseconds >= 180)
                {
                    progress.Report(String.Format("正在导入 {0} / {1} · {2}", i + 1, items.Count, Path.GetFileName(item.Source)));
                    timer.Restart();
                }
                string title;
                if (names.TryGetValue(item.GameId, out title)) item.GameName = title;
                try
                {
                    string destination;
                    bool added = ImportedLibrary.Add(managedRoot, request.Platform, item, archived, out destination);
                    if (added) result.Added++;
                    else if (destination == null) { result.Archived++; continue; }
                    else result.Duplicates++;
                    if (!request.MoveSources || destination == null) continue;
                    try
                    {
                        if (nativeFiles.Contains(item.Source) || (!String.IsNullOrEmpty(steamRoot) && item.Source.StartsWith(
                            Path.Combine(steamRoot, "userdata") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                            throw new IOException("Steam 本机截图需在原位置整理。");
                        AlbumTransfer.MoveFile(item.Source, destination);
                        result.SourcesMoved++;
                    }
                    catch (Exception ex)
                    {
                        result.SourcesKept++;
                        if (result.FirstError == null) result.FirstError = Path.GetFileName(item.Source) + "：" + ex.Message;
                    }
                }
                catch (Exception ex)
                {
                    result.Failed++;
                    if (result.FirstError == null) result.FirstError = Path.GetFileName(item.Source) + "：" + ex.Message;
                }
            }
            return result;
        }
    }
}
