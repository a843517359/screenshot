using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace ShotBrowser
{
    internal static class Program
    {
        [STAThread]
        public static void Main()
        {
            try
            {
                var app = new Application();
                var gallery = new GalleryWindow();
                app.Run(gallery.View);
            }
            catch (Exception ex)
            {
                MessageBox.Show("截图浏览器无法启动。\n" + ex.GetBaseException().Message, "截图浏览器");
            }
        }
    }

    internal static class PhotoReader
    {
        public static BitmapImage Read(string path, int previewWidth)
        {
            bool avif = String.Equals(Path.GetExtension(path), ".avif", StringComparison.OrdinalIgnoreCase);
            if (avif)
            {
                var decoded = AvifPreview.Decode(path, previewWidth);
                if (decoded != null) return decoded;
            }
            return Decode(path, previewWidth);
        }

        internal static BitmapImage Decode(string path, int previewWidth)
        {
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    if (previewWidth > 0) image.DecodePixelWidth = previewWidth;
                    image.StreamSource = file;
                    image.EndInit();
                    // Some Windows codecs return a 1x1 placeholder on decode failure.
                    if (image.PixelWidth <= 1 || image.PixelHeight <= 1 || image.IsDownloading) return null;
                    image.Freeze();
                    return image;
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException ||
                    ex is FormatException || ex is ArgumentException || ex is InvalidOperationException ||
                    ex is System.Security.SecurityException || ex is OutOfMemoryException ||
                    ex is System.Runtime.InteropServices.COMException)) throw;
                return null;
            }
        }
    }

    internal sealed class FilmItem : INotifyPropertyChanged
    {
        private static readonly SemaphoreSlim Slots = new SemaphoreSlim(3);
        private readonly CancellationToken lifetime;
        private WeakReference preview;
        private bool loading;
        private bool unavailable;
        public Shot Shot { get; private set; }
        public string Label { get { return Shot.Taken.ToString("MM.dd  HH:mm:ss"); } }
        public event PropertyChangedEventHandler PropertyChanged;

        public FilmItem(Shot shot, CancellationToken lifetime)
        {
            Shot = shot;
            this.lifetime = lifetime;
        }

        public ImageSource Preview
        {
            get
            {
                var image = preview == null ? null : preview.Target as ImageSource;
                if (image == null && !loading && !unavailable && !lifetime.IsCancellationRequested) LoadPreview();
                return image;
            }
        }

        private async void LoadPreview()
        {
            loading = true;
            try
            {
                await Slots.WaitAsync(lifetime);
                BitmapImage image;
                try
                {
                    image = await Task.Run(() => {
                        foreach (var path in new[] { Shot.Thumbnail }.Concat(Shot.Files))
                        {
                            if (lifetime.IsCancellationRequested) break;
                            if (String.IsNullOrEmpty(path)) continue;
                            var thumb = PhotoReader.Read(path, 200);
                            if (thumb != null) return thumb;
                        }
                        return null;
                    }, lifetime);
                }
                finally { Slots.Release(); }
                if (lifetime.IsCancellationRequested) return;
                unavailable = image == null;
                preview = new WeakReference(image);
                var changed = PropertyChanged;
                if (changed != null) changed(this, new PropertyChangedEventArgs("Preview"));
                GC.KeepAlive(image);
            }
            catch (OperationCanceledException) { }
            finally { loading = false; }
        }
    }

    internal sealed class GameRow
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public int Count { get; set; }
        public bool Pending { get; set; }
    }

    internal sealed class GalleryWindow
    {
        public Window View { get; private set; }
        private readonly ListBox games, film, platforms, archiveMode;
        private readonly TextBlock heading, count, details, status, empty;
        private readonly Button prev, next, delete, open, zoom, source, external, refresh, replace, import;
        private readonly TextBlock replaceLabel, importLabel;
        private readonly Button archiveButton;
        private readonly TextBlock archiveLabel;
        private readonly TextBox search;
        private readonly Button undo, fullScreenButton, version;
        private readonly BrowseProgress progress;
        private readonly Stack<DeleteAction> undoHistory = new Stack<DeleteAction>();
        private readonly System.Windows.Threading.DispatcherTimer noticeTimer = new System.Windows.Threading.DispatcherTimer();
        private bool fullScreen;
        private WindowState previousState;
        private Shot visibleShot;
        private long visibleLength;
        private DateTime visibleWriteTime;
        private sealed class DeleteAction
        {
            public Shot Shot;
            public string Group, Platform, Query;
            public List<FileActions.RecycledItem> Files = new List<FileActions.RecycledItem>();
        }
        private readonly string managedRoot;
        private readonly Image photo;
        private readonly ScrollViewer viewport;
        private readonly SemaphoreSlim photoSlot = new SemaphoreSlim(1);
        private CancellationTokenSource filmLifetime = new CancellationTokenSource();
        private List<Shot> all = new List<Shot>();
        private Dictionary<string, string> pendingFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private string folder, extraFolder, steamRoot, displayedPath, nextSelectionKey;
        private CancellationTokenSource replacement, importing;
        private bool closeAfterOperation;
        private int nextSelectionIndex, scanEpoch, photoEpoch;
        private bool scanning, deleting, zoomed, closed, rebuilding, archiving;
        private string scanStatus = "";

        private T Control<T>(string name) where T : class
        {
            return (T)View.FindName(name);
        }

        public GalleryWindow() : this(ImportedLibrary.Root) { }

        internal GalleryWindow(string managedRoot)
        {
            this.managedRoot = managedRoot;
            progress = new BrowseProgress(String.Equals(managedRoot, ImportedLibrary.Root, StringComparison.OrdinalIgnoreCase));
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("ShotBrowser.MainWindow.xaml"))
                View = (Window)XamlReader.Load(xaml);
            games = Control<ListBox>("GameList"); film = Control<ListBox>("Filmstrip");
            heading = Control<TextBlock>("Heading"); count = Control<TextBlock>("CountText");
            details = Control<TextBlock>("Details"); status = Control<TextBlock>("StatusText");
            empty = Control<TextBlock>("EmptyHint"); photo = Control<Image>("MainPhoto");
            prev = Control<Button>("PrevBtn"); next = Control<Button>("NextBtn");
            delete = Control<Button>("DeleteBtn"); open = Control<Button>("OpenBtn");
            source = Control<Button>("SourceBtn"); external = Control<Button>("ExternalBtn");
            refresh = Control<Button>("RefreshBtn"); zoom = Control<Button>("ZoomBtn");
            replace = Control<Button>("ReplaceBtn"); replaceLabel = Control<TextBlock>("ReplaceLabel");
            import = Control<Button>("ImportBtn"); importLabel = Control<TextBlock>("ImportLabel");
            platforms = Control<ListBox>("PlatformList");
            archiveMode = Control<ListBox>("ArchiveMode");
            archiveButton = Control<Button>("ArchiveBtn");
            archiveLabel = Control<TextBlock>("ArchiveLabel");
            viewport = Control<ScrollViewer>("Viewport");
            undo = Control<Button>("UndoBtn");
            fullScreenButton = Control<Button>("FullScreenBtn");
            version = Control<Button>("VersionBtn");
            version.Click += async (s,e) => await SwitchVersion();
            search = Control<TextBox>("SearchBox");
            search.TextChanged += (s,e) => {
                bool blank = search.Text.Length == 0;
                Control<TextBlock>("SearchHint").Visibility = blank ? Visibility.Visible : Visibility.Collapsed;
                Control<Button>("ClearSearch").Visibility = blank ? Visibility.Collapsed : Visibility.Visible;
                if (!rebuilding && !scanning) PopulateGames("", null, 0);
            };
            Control<Button>("ClearSearch").Click += (s,e) => { search.Clear(); search.Focus(); };
            fullScreenButton.Click += (s,e) => ToggleFullScreen();
            undo.Click += async (s,e) => await UndoDelete();
            noticeTimer.Interval = TimeSpan.FromSeconds(2.5);
            noticeTimer.Tick += (s,e) => {
                noticeTimer.Stop();
                Control<Border>("FullScreenNotice").Visibility = Visibility.Collapsed;
            };
            Store.Load(out folder, out extraFolder);
            source.Click += (s,e) => PickFolder(false);
            external.Click += (s,e) => PickFolder(true);
            refresh.Click += async (s,e) => await Scan();
            replace.Click += async (s,e) => await ReplaceCurrentScope();
            import.Click += async (s,e) => {
                if (importing != null) { CancelImport(); return; }
                var request = ImportDialog.Choose(View);
                if (request != null) await ImportSelected(request);
            };
            platforms.SelectionChanged += (s,e) => { if (!rebuilding) PopulateGames("", null, 0); };
            archiveMode.SelectionChanged += async (s,e) => { if (!rebuilding) await Scan(); };
            archiveButton.Click += async (s,e) => await ChooseArchive();
            prev.Click += (s,e) => Move(-1); next.Click += (s,e) => Move(1);
            delete.Click += async (s,e) => await DeleteCurrent();
            open.Click += (s,e) => ShowInFolder();
            if (zoom != null) zoom.Click += (s,e) => ToggleZoom();
            photo.MouseLeftButtonDown += (s,e) => { if (e.ClickCount == 2) ToggleZoom(); };
            games.SelectionChanged += (s,e) => { if (!rebuilding) PopulateFilm(); };
            film.SelectionChanged += async (s,e) => { if (!rebuilding) await Display(); };
            View.PreviewKeyDown += OnKey;
            View.Loaded += async (s,e) => await Scan();
            View.Closing += (s,e) => {
                if (archiving || deleting) { e.Cancel = true; closeAfterOperation = true; return; }
                if (replacement == null && importing == null) return;
                e.Cancel = true;
                closeAfterOperation = true;
                if (importing != null) CancelImport(); else CancelReplacement();
            };
            View.Closed += (s,e) => { closed = true; ++photoEpoch; ++scanEpoch; filmLifetime.Cancel(); noticeTimer.Stop(); };
            delete.ToolTip = "Delete · 将本次截图的所有本地副本及缩略图移到回收站";
            SetButtons();
        }

        private Shot Current { get { var item = film.SelectedItem as FilmItem; return item == null ? null : item.Shot; } }
        private GameRow Game { get { return games.SelectedItem as GameRow; } }
        private string PlatformFilter { get { return (string)((ListBoxItem)platforms.SelectedItem).Tag; } }
        private IEnumerable<Shot> PlatformShots()
        {
            string filter = PlatformFilter;
            string query = search.Text.Trim();
            var items = filter.Length == 0 ? all : all.Where(s => s.Platform == filter);
            if (query.Length == 0) return items;
            return items.Where(s => ContainsQuery(s.GameName, query) || ContainsQuery(s.GameId, query) ||
                (s.ArchiveFolder != null && ContainsQuery(Path.GetFileName(s.ArchiveFolder), query)));
        }

        private static bool ContainsQuery(string text, string query)
        {
            return !String.IsNullOrEmpty(text) && text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }
        private bool Completed { get { return archiveMode.SelectedIndex == 1; } }
        private static string GroupId(Shot shot) { return shot.ArchiveFolder ?? shot.GameId; }
        private bool Modifying { get { return archiving || deleting || importing != null || replacement != null; } }

        private async Task<bool> Scan(string showDevice = null, string selectedGroup = null, string selectKey = null)
        {
            if (Modifying) return false;
            int epoch = ++scanEpoch;
            string selected = folder, extra = extraFolder;
            string oldGame = Game == null ? "" : Game.Id;
            string oldShot = Current == null ? null : Current.Key;
            int oldIndex = Math.Max(0, film.SelectedIndex);
            bool completed = Completed;
            scanning = true;
            status.Text = "正在读取本地截图…";
            SetButtons();
            try
            {
                var catalog = await Task.Run(() => {
                    if (!completed) return ImportWorkflow.Load(selected, extra, managedRoot);
                    var warnings = new List<string>();
                    var done = GalleryArchive.Read(managedRoot, warnings);
                    var pending = GalleryArchive.PendingFolders(managedRoot);
                    string alert = warnings.Count == 0 ? "" : " · " + warnings.Count + " 个归档异常。 " + String.Join(Environment.NewLine, warnings);
                    return new ScanResult { Shots = done, PendingFolders = pending, SteamRoot = steamRoot,
                        Status = "已完成 · " + done.Count + " 张截图" + (pending.Count == 0 ? "" : " · " + pending.Count + " 个目录待继续归档") + alert };
                });
                if (epoch != scanEpoch || closed) return false;
                all = catalog.Shots.OrderByDescending(x => x.Taken).ThenBy(x => x.Key).ToList();
                pendingFolders = catalog.PendingFolders;
                steamRoot = catalog.SteamRoot;
                scanStatus = catalog.Status ?? "";
                source.ToolTip = "选择 Steam 安装目录、游戏库或单个游戏目录\n" + (String.IsNullOrEmpty(selected) ? catalog.SteamRoot : selected);
                external.ToolTip = "选择 Steam 保存 PNG 等原图的位置\n" + (String.IsNullOrEmpty(extra) ? "当前使用 Steam 配置中的外部截图文件夹" : extra);
                scanning = false;
                if (showDevice != null)
                {
                    rebuilding = true;
                    search.Clear();
                    platforms.SelectedItem = platforms.Items.Cast<ListBoxItem>().First(p => (string)p.Tag == showDevice);
                    rebuilding = false;
                    oldGame = ""; oldShot = null; oldIndex = 0;
                }
                PopulateGames(selectedGroup ?? oldGame, selectKey ?? oldShot, oldIndex);
                status.Text = scanStatus;
                return true;
            }
            catch (Exception ex)
            {
                if (epoch == scanEpoch && !closed)
                {
                    all.Clear(); pendingFolders.Clear();
                    PopulateGames("", null, 0);
                    status.Text = "读取截图失败：" + ex.GetBaseException().Message;
                }
                return false;
            }
            finally { if (epoch == scanEpoch && !closed) { scanning = false; SetButtons(); } }
        }

        private void PopulateGames(string id, string shotKey, int index, bool keepEmptyGame = false)
        {
            var previous = Game;
            var rows = PlatformShots().GroupBy(GroupId).Select(group => new GameRow {
                Id = group.Key, Name = Completed ? Path.GetFileName(group.Key) : group.First().GameName, Count = group.Count()
            }).ToList();
            foreach (var pending in pendingFolders.Where(p => PlatformFilter.Length == 0 || p.Value == PlatformFilter))
            {
                var row = rows.FirstOrDefault(r => r.Id == pending.Key);
                if (row == null)
                {
                    if (!ContainsQuery(Path.GetFileName(pending.Key), search.Text.Trim())) continue;
                    row = new GameRow { Id = pending.Key, Name = Path.GetFileName(pending.Key) };
                    rows.Add(row);
                }
                row.Pending = true;
                row.Name += "（待继续归档）";
            }
            rows = rows.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (keepEmptyGame && previous != null && previous.Id == id && id.Length > 0 && !rows.Any(row => row.Id == id))
                rows.Add(new GameRow { Id = id, Name = previous.Name, Count = 0 });
            rows.Insert(0, new GameRow { Id = "", Name = String.IsNullOrWhiteSpace(search.Text) ? "全部截图" : "搜索结果",
                Count = rows.Sum(r => r.Count) });
            rebuilding = true;
            games.ItemsSource = rows;
            games.SelectedItem = rows.FirstOrDefault(x => x.Id == id) ?? rows[0];
            rebuilding = false;
            nextSelectionKey = shotKey;
            nextSelectionIndex = index;
            PopulateFilm();
        }

        private void PopulateFilm()
        {
            filmLifetime.Cancel();
            filmLifetime = new CancellationTokenSource();
            GameRow game = Game;
            var list = PlatformShots().Where(x => game == null || game.Id.Length == 0 || GroupId(x) == game.Id)
                          .Select(x => new FilmItem(x, filmLifetime.Token)).ToList();
            heading.Text = game == null ? "全部截图" : game.Name;
            rebuilding = true;
            film.ItemsSource = list;
            if (list.Count != 0 && game != null && game.Id.Length > 0 && nextSelectionKey == null && nextSelectionIndex == 0)
                nextSelectionKey = progress.Lookup(ProgressGroup(list[0].Shot));
            int found = nextSelectionKey == null ? -1 : list.FindIndex(x => x.Shot.Key == nextSelectionKey);
            film.SelectedIndex = found >= 0 ? found : Math.Min(nextSelectionIndex, list.Count - 1);
            nextSelectionKey = null; nextSelectionIndex = 0;
            rebuilding = false;
            DisplaySelection();
        }

        private async void DisplaySelection() { await Display(); }

        private string ProgressGroup(Shot shot)
        {
            // The archive ID in the capture key survives an album rename.
            string id = shot.GameId;
            if (shot.ArchiveFolder != null)
            {
                int end = shot.Key.IndexOf('|', "archive|".Length);
                id = end > 0 ? shot.Key.Substring(0, end) : shot.ArchiveFolder;
            }
            return PlatformFilter + "|" + id;
        }

        private async Task SwitchVersion()
        {
            if (!version.IsEnabled) return;
            var shot = Current;
            int nextFile = (shot.Files.IndexOf(displayedPath) + 1) % shot.Files.Count;
            bool keepZoom = zoomed;
            double horizontal = viewport.HorizontalOffset, vertical = viewport.VerticalOffset;
            await Display(nextFile);
            if (Current != shot || visibleShot != shot) return;
            if (keepZoom && !zoomed)
            {
                ToggleZoom();
                viewport.UpdateLayout();
                viewport.ScrollToHorizontalOffset(horizontal);
                viewport.ScrollToVerticalOffset(vertical);
            }
            if (fullScreen) Notify(Path.GetFileName(displayedPath) + "   ·   " + count.Text);
        }

        private async Task Display(int preferred = 0)
        {
            int epoch = ++photoEpoch;
            var shot = Current;
            visibleShot = null;
            photo.Source = null; displayedPath = null;
            ResetZoom();
            empty.Visibility = Visibility.Visible;
            details.Text = "";
            count.Text = shot == null ? "0 张" : String.Format("{0} / {1}", film.SelectedIndex + 1, film.Items.Count);
            SetButtons();
            if (shot == null)
            {
                empty.Text = Game != null && Game.Pending ? "点击「继续归档」完成上次移动" :
                    !String.IsNullOrWhiteSpace(search.Text) ? "没有匹配的游戏" :
                    Completed ? "这里还没有已归档的截图" : "没有找到截图\n可选择 Steam 目录，或点击「导入外部截图」";
                return;
            }
            film.ScrollIntoView(film.SelectedItem);
            empty.Text = "正在读取原图…";
            string when = shot.Taken.ToString("yyyy.MM.dd  HH:mm:ss");
            details.Text = shot.Platform + "   ·   " + shot.GameName + "   ·   " + when;
            await photoSlot.WaitAsync();
            try
            {
                if (epoch != photoEpoch || closed) return;
                var result = await Task.Run(() => {
                    for (int i = 0; i < shot.Files.Count; i++)
                    {
                        string path = shot.Files[(preferred + i) % shot.Files.Count];
                        var before = new FileInfo(path);
                        if (!before.Exists) continue;
                        var image = PhotoReader.Read(path, 0);
                        if (image != null) return Tuple.Create(path, image, before.Length, before.LastWriteTimeUtc);
                    }
                    return null;
                });
                if (epoch != photoEpoch || closed) return;
                if (result == null)
                {
                    empty.Text = "无法预览此文件\n可用「打开位置」查看，或按 F5 刷新";
                    displayedPath = shot.Files.FirstOrDefault(File.Exists);
                }
                else
                {
                    displayedPath = result.Item1;
                    var image = result.Item2;
                    photo.Source = image;
                    empty.Visibility = Visibility.Collapsed;
                    details.Text = String.Format("{0}   ·   {1} × {2}   ·   {3}   ·   {4}   ·   {5}",
                        Path.GetExtension(displayedPath).TrimStart('.').ToUpperInvariant(),
                        image.PixelWidth, image.PixelHeight, shot.Platform, shot.GameName, when);
                    if (displayedPath != shot.Files[preferred]) details.Text += "   ·   已显示备用副本";
                    // Render the newly selected image before accepting a Delete keystroke.
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);
                    if (closed || epoch != photoEpoch || Current != shot) return;
                    visibleShot = shot;
                    visibleLength = result.Item3;
                    visibleWriteTime = result.Item4;
                    if (Game != null && Game.Id.Length > 0) progress.Remember(ProgressGroup(shot), shot.Key);
                }
                SetButtons();
            }
            finally { photoSlot.Release(); }
        }

        private void SetButtons()
        {
            bool ready = !Modifying && !scanning;
            bool has = Current != null && ready;
            prev.IsEnabled = has && film.SelectedIndex > 0;
            next.IsEnabled = has && film.SelectedIndex < film.Items.Count - 1;
            delete.IsEnabled = has && Current == visibleShot && photo.Source != null && !InPendingArchive(Current);
            undo.IsEnabled = ready && undoHistory.Count != 0;
            search.IsEnabled = Control<Button>("ClearSearch").IsEnabled = ready;
            fullScreenButton.IsEnabled = has;
            open.IsEnabled = ready && displayedPath != null;
            if (zoom != null) zoom.IsEnabled = ready && photo.Source != null;
            refresh.IsEnabled = ready;
            film.IsEnabled = games.IsEnabled = platforms.IsEnabled = ready;
            archiveMode.IsEnabled = ready;
            import.IsEnabled = importing != null ? !importing.IsCancellationRequested : ready && !Completed;
            source.IsEnabled = external.IsEnabled = !Modifying && !Completed;
            importLabel.Text = importing == null ? "导入外部截图" : "取消导入";
            var game = Game;
            bool pending = game != null && game.Pending;
            archiveButton.IsEnabled = ready && game != null && game.Id.Length > 0 && (pending || game.Count > 0);
            archiveButton.ToolTip = pending ? "按上次确认的目录和范围继续移动" :
                Completed ? "选择一个归档目录后可修改文件夹名称" : "选择一个游戏，移动截图目录到「已完成」";
            archiveLabel.Text = pending ? "继续归档" : Completed ? "重命名目录" : "归档当前游戏";
            replace.IsEnabled = replacement != null ? !replacement.IsCancellationRequested
                : ready && !Completed && game != null && game.Count > 0 && !String.IsNullOrEmpty(steamRoot) &&
                    (PlatformFilter == "" || PlatformFilter == "Steam") &&
                    PlatformShots().Any(s => s.Platform == "Steam" && (game.Id == "" || s.GameId == game.Id));
            replaceLabel.Text = replacement != null ? "取消替换"
                : game != null && game.Id.Length > 0 ? "替换本游戏高清图" :
                String.IsNullOrWhiteSpace(search.Text) ? "替换当前图库高清图" : "替换搜索结果高清图";
            replace.ToolTip = replacement != null ? "完成正在写入的图片后停止" :
                "用匹配的 PNG 重新生成当前范围的 Steam JPG，原 JPG 会保存在同目录。\nPNG 来源：" +
                (String.IsNullOrEmpty(extraFolder) ? "Steam 配置的外部截图目录（可点「关联高清目录」更换）" : extraFolder);
            int copies = Current == null ? 0 : Current.Files.Count;
            version.Visibility = copies > 1 ? Visibility.Visible : Visibility.Collapsed;
            version.IsEnabled = has && copies > 1 && visibleShot == Current;
            if (version.IsEnabled)
            {
                int other = (Current.Files.IndexOf(displayedPath) + 1) % copies;
                version.Content = "看 " + Path.GetExtension(Current.Files[other]).TrimStart('.').ToUpperInvariant();
                version.ToolTip = "切换版本 (Tab)\n" + Current.Files[other];
            }
            Control<TextBlock>("DeleteLabel").Text = copies > 1 ? "回收这 " + copies + " 份图片" : "移到回收站";
            if (copies > 0) delete.ToolTip = "Delete · 将这张截图的 " + copies + " 份本地图片及关联缩略图移到回收站";
            if (copies > 0 && Current.Platform != "Steam") delete.ToolTip = "Delete · 将这张截图的图库文件移到回收站。";
        }

        private void Move(int delta)
        {
            if (Modifying || scanning || film.Items.Count == 0) return;
            film.SelectedIndex = Math.Max(0, Math.Min(film.Items.Count - 1, film.SelectedIndex + delta));
        }

        private bool InPendingArchive(Shot shot)
        {
            return shot != null && shot.ArchiveFolder != null && pendingFolders.ContainsKey(shot.ArchiveFolder);
        }

        private async Task DeleteCurrent()
        {
            var shot = Current;
            if (shot == null || shot != visibleShot || photo.Source == null ||
                Modifying || scanning || InPendingArchive(shot)) return;
            deleting = true;
            SetButtons();
            string id = Game.Id;
            int index = film.SelectedIndex;
            string path = displayedPath;
            var action = new DeleteAction { Shot = shot, Group = id, Platform = PlatformFilter, Query = search.Text };
            string error = null;
            bool single = false;
            try
            {
                if (shot.Files.Count > 1)
                {
                    status.Text = "正在核对关联副本…";
                    single = !await Task.Run(() => shot.Files.All(f => f == path || ImageMatch.SameScene(path, f)));
                    if (single && MessageBox.Show(View, "无法确认全部副本是同一画面。只将当前显示的这份图片移到回收站吗？\n\n" +
                        path, "核对截图副本", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                        != MessageBoxResult.Yes)
                    {
                        status.Text = "已取消删除。";
                        return;
                    }
                }
                var toRecycle = single ? new Shot { Files = new List<string> { path } } : shot;
                status.Text = "正在移到回收站…";
                error = await RunSta(() => {
                    var currentFile = new FileInfo(path);
                    if (!currentFile.Exists || currentFile.Length != visibleLength || currentFile.LastWriteTimeUtc != visibleWriteTime)
                        return "这张截图已在其他程序中变更，已取消删除并刷新。";
                    return FileActions.Recycle(toRecycle, action.Files);
                });
            }
            catch (Exception ex) { error = ex.GetBaseException().Message; }
            finally
            {
                if (action.Files.Count > 0) undoHistory.Push(action);
                deleting = false;
                SetButtons();
                if (closeAfterOperation) View.Close();
            }
            if (closed) return;
            if (!String.IsNullOrEmpty(error) || single) await Scan();
            else
            {
                all.Remove(shot);
                PopulateGames(id, null, index, true);
            }
            Notify(!String.IsNullOrEmpty(error) ? error : shot.Taken.ToString("HH:mm:ss") +
                (single ? " 的当前副本" : " 的截图") + "已移到回收站" +
                (action.Files.Count > 0 ? "，按 Ctrl+Z 撤销" : "，可在 Windows 回收站还原"));
            SetButtons();
        }

        private async Task UndoDelete()
        {
            if (Modifying || scanning || undoHistory.Count == 0) return;
            var action = undoHistory.Peek();
            deleting = true;
            SetButtons();
            string error;
            try { error = await RunSta(() => FileActions.Restore(action.Files)); }
            catch (Exception ex) { error = ex.GetBaseException().Message; }
            finally { deleting = false; }
            if (closeAfterOperation) { View.Close(); return; }
            if (String.IsNullOrEmpty(error))
            {
                undoHistory.Pop();
                var shot = action.Shot;
                rebuilding = true;
                archiveMode.SelectedIndex = shot.ArchiveFolder == null ? 0 : 1;
                platforms.SelectedItem = platforms.Items.Cast<ListBoxItem>().First(p => (string)p.Tag == action.Platform);
                search.Text = action.Query;
                rebuilding = false;
                if (await Scan(null, action.Group, shot.Key))
                    Notify("已还原 " + shot.Taken.ToString("HH:mm:ss") + " 的截图。");
            }
            else
            {
                await Scan();
                Notify(error);
            }
            SetButtons();
        }

        private void Notify(string message)
        {
            status.Text = message;
            if (!fullScreen) return;
            Control<TextBlock>("NoticeText").Text = message;
            Control<Border>("FullScreenNotice").Visibility = Visibility.Visible;
            noticeTimer.Stop();
            noticeTimer.Start();
        }

        private static Task<string> RunSta(Func<string> work)
        {
            var done = new TaskCompletionSource<string>();
            var thread = new Thread(() => {
                try { done.SetResult(work()); }
                catch (Exception ex) { done.SetException(ex); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return done.Task;
        }

        private void CancelReplacement()
        {
            replacement.Cancel();
            status.Text = "正在停止替换，已完成的图片会保留。";
            SetButtons();
        }

        private void CancelImport()
        {
            importing.Cancel();
            status.Text = "正在停止导入，已入库的截图会保留。";
            SetButtons();
        }

        private async Task ImportSelected(ImportRequest request)
        {
            if (Completed || Modifying || scanning) return;
            var operation = new CancellationTokenSource();
            importing = operation;
            SetButtons();
            string device = request.Platform == ImportPlatform.SteamDeck ? "Steam Deck" : "PS5";
            status.Text = "正在查找 " + device + " 截图…";
            var known = all.Where(s => s.Platform != "PS5" && s.GameName != "AppID " + s.GameId)
                           .GroupBy(s => s.GameId).ToDictionary(g => g.Key, g => g.First().GameName);
            var nativeFiles = new HashSet<string>(all.Where(s => s.Platform == "Steam").SelectMany(s => s.Files),
                StringComparer.OrdinalIgnoreCase);
            IProgress<string> progress = new Progress<string>(value => {
                if (importing == operation && !operation.IsCancellationRequested) status.Text = value;
            });
            ImportWorkflow.Result result = null;
            try
            {
                result = await Task.Run(() => ImportWorkflow.Copy(request, managedRoot, steamRoot, known, nativeFiles, progress, operation.Token));
            }
            catch (OperationCanceledException) { status.Text = "已取消导入。"; }
            catch (Exception ex) { status.Text = "导入失败：" + ex.GetBaseException().Message; }
            finally { importing = null; operation.Dispose(); SetButtons(); }
            if (closeAfterOperation) { View.Close(); return; }
            if (result == null) return;
            if ((result.Added > 0 || result.Duplicates > 0) && !await Scan(device)) return;
            status.Text = result.ToString();
        }

        private async Task ChooseArchive()
        {
            var group = Game;
            if (Modifying || scanning || group == null || group.Id.Length == 0) return;
            if (group.Pending)
            {
                await RunArchive(() => ArchiveDialog.ResumePending(View, managedRoot, steamRoot, group.Id),
                    "正在继续上次的归档…", "已归档至：", true);
                return;
            }
            var shots = PlatformShots().Where(s => GroupId(s) == group.Id).ToList();
            if (shots.Count == 0) return;
            bool rename = Completed;
            string platform = shots.Select(s => s.Platform).Distinct().Count() > 1 ? "Steam+Steam Deck" : shots[0].Platform;
            int externalCount = shots.Where(s => s.Platform == "Steam").SelectMany(s => s.Files)
                .Where(f => !IsSteamUserFile(f)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var choice = ArchiveDialog.Choose(View, rename ? group.Name : GalleryArchive.SuggestName(group.Name),
                shots[0].GameName, platform, shots.Count, GalleryArchive.CompletedRoot(managedRoot), rename, externalCount);
            if (choice != null) await ApplyArchive(choice);
        }

        private bool IsSteamUserFile(string path)
        {
            return !String.IsNullOrEmpty(steamRoot) && path.StartsWith(
                Path.Combine(steamRoot, "userdata") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private async Task ApplyArchive(ArchiveChoice choice)
        {
            var group = Game;
            if (Modifying || scanning || group == null || group.Id.Length == 0) return;
            bool rename = Completed;
            var shots = PlatformShots().Where(s => GroupId(s) == group.Id && s.Platform == choice.Platform).ToList();
            if (!rename && shots.Count == 0) return;
            await RunArchive(() => rename ? GalleryArchive.Rename(managedRoot, group.Id, choice.DirectoryName)
                : GalleryArchive.Archive(managedRoot, steamRoot, group.Id, shots[0].GameName, choice.Platform,
                    shots, choice.DirectoryName, choice.IncludeExternal),
                rename ? "正在重命名目录…" : "正在归档「" + group.Name + "」…",
                rename ? "目录已重命名：" : "已归档至：", rename);
        }

        private async Task RunArchive(Func<string> move, string progress, string success, bool selectDestination)
        {
            archiving = true;
            SetButtons();
            status.Text = progress;
            string destination = null, error = null;
            try { destination = await Task.Run(move); }
            catch (Exception ex) { error = ex.Message; }
            finally { archiving = false; SetButtons(); }
            if (closeAfterOperation) { View.Close(); return; }
            if (destination != null)
            {
                // A restore must never recreate files in a game directory that just moved.
                string group = Game.Id;
                var keep = undoHistory.Where(a => GroupId(a.Shot) != group).Reverse().ToList();
                undoHistory.Clear();
                foreach (var entry in keep) undoHistory.Push(entry);
                if (selectDestination)
                {
                    rebuilding = true;
                    search.Clear();
                    rebuilding = false;
                }
            }
            bool refreshed = await Scan(null, selectDestination ? destination : null);
            if (error != null) status.Text = "操作未完成：" + error;
            else if (refreshed) status.Text = success + destination;
        }

        private async Task ReplaceCurrentScope()
        {
            if (replacement != null) { CancelReplacement(); return; }
            var game = Game;
            if (Completed || Modifying || scanning || game == null || game.Count == 0 || String.IsNullOrEmpty(steamRoot)) return;
            var operation = new CancellationTokenSource();
            replacement = operation;
            SetButtons();
            string root = steamRoot, pngFolder = extraFolder;
            var visibleKeys = new HashSet<string>(PlatformShots().Where(s => s.Platform == "Steam" && (game.Id.Length == 0 || game.Id == s.GameId))
                                                     .Select(s => s.Key));
            int selected = film.SelectedIndex;
            status.Text = "正在核对「" + game.Name + "」的 AppID、截图时间和画面…";
            IProgress<string> progress = new Progress<string>(message => {
                if (replacement == operation && !operation.IsCancellationRequested) status.Text = message;
            });
            try
            {
                status.Text = await Task.Run(() => {
                    if (!String.IsNullOrWhiteSpace(pngFolder) && !Directory.Exists(pngFolder))
                        throw new DirectoryNotFoundException("找不到已关联的 PNG 文件夹，请重新选择「关联高清目录」。");
                    var catalog = Catalog.Scan(root, pngFolder);
                    operation.Token.ThrowIfCancellationRequested();
                    var matches = HdMatches.Find(catalog.Shots, game.Id, root, pngFolder, visibleKeys, operation.Token);
                    return ReplaceMatches(matches, operation.Token, progress);
                });
            }
            catch (OperationCanceledException) { status.Text = "已取消匹配。"; }
            catch (Exception ex) { status.Text = "替换未完成：" + ex.GetBaseException().Message; }
            finally
            {
                replacement = null;
                operation.Dispose();
                if (closeAfterOperation) View.Close();
                else
                {
                    nextSelectionIndex = Math.Max(0, selected);
                    PopulateFilm();
                    SetButtons();
                }
            }
        }

        private static string ReplaceMatches(HdMatchResult matches, CancellationToken token, IProgress<string> progress)
        {
            int changed = 0, unchanged = 0, failed = 0, sceneConflicts = 0;
            var errors = new List<string>();
            var timer = Stopwatch.StartNew();
            foreach (var pair in matches.Pairs)
            {
                if (token.IsCancellationRequested) break;
                int position = changed + unchanged + failed + sceneConflicts + 1;
                if (position == 1 || timer.ElapsedMilliseconds >= 180)
                {
                    progress.Report(String.Format("正在替换 {0} / {1}   ·   {2}", position,
                        matches.Pairs.Count, Path.GetFileName(pair.Source)));
                    timer.Restart();
                }
                try
                {
                    if (HdReplace.Apply(pair)) changed++; else unchanged++;
                }
                catch (HdConflictException) { sceneConflicts++; }
                catch (Exception ex)
                {
                    failed++;
                    if (errors.Count < 3) errors.Add(Path.GetFileName(pair.Target) + "：" + ex.Message);
                }
            }
            string summary = String.Format("{0}已替换 {1} 张，已是高清 {2} 张，无匹配 {3} 张，匹配冲突或画面不符 {4} 张，失败 {5} 张。",
                token.IsCancellationRequested ? "已停止。" : "", changed, unchanged, matches.Missing, matches.Ambiguous + sceneConflicts, failed);
            if (matches.Pairs.Count == 0 && matches.Missing > 0)
                summary += " 可用「关联高清目录」指定 PNG 文件夹。";
            if (errors.Count > 0) summary += " " + String.Join("／", errors);
            return summary;
        }

        private async void PickFolder(bool isExternal)
        {
            if (Modifying) return;
            string candidate = isExternal ? extraFolder : folder;
            using (var dialog = new Forms.FolderBrowserDialog())
            {
                dialog.Description = isExternal ? "选择存放 Steam 外部截图（PNG 等原图）的文件夹" : "选择 Steam 安装目录、游戏库目录或单个 Steam 游戏的安装目录";
                dialog.ShowNewFolderButton = false;
                if (String.IsNullOrEmpty(candidate) && !isExternal) candidate = Catalog.DetectSteamRoot();
                if (Directory.Exists(candidate)) dialog.SelectedPath = candidate;
                if (dialog.ShowDialog(new DialogOwner(new WindowInteropHelper(View).Handle)) != Forms.DialogResult.OK) return;
                candidate = dialog.SelectedPath;
            }
            if (isExternal) extraFolder = candidate; else folder = candidate;
            bool saved = true;
            try { Store.Save(folder, extraFolder); }
            catch (Exception ex)
            {
                if (!(ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is IOException)) throw;
                saved = false;
            }
            await Scan();
            if (!saved) status.Text += "  本次目录已切换，但无法记住设置。";
        }

        private sealed class DialogOwner : Forms.IWin32Window
        {
            public IntPtr Handle { get; private set; }
            public DialogOwner(IntPtr handle) { Handle = handle; }
        }

        private void ShowInFolder()
        {
            if (displayedPath == null || !File.Exists(displayedPath)) return;
            try { Process.Start("explorer.exe", "/select,\"" + displayedPath + "\""); }
            catch (Exception ex) { status.Text = ex.Message; }
        }

        private void ResetZoom()
        {
            zoomed = false;
            photo.Width = photo.Height = Double.NaN;
            photo.Stretch = Stretch.Uniform;
            if (viewport != null)
                viewport.HorizontalScrollBarVisibility = viewport.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            if (zoom != null) zoom.Content = "1:1";
        }

        private void ToggleZoom()
        {
            var image = photo.Source as BitmapSource;
            if (image == null || viewport == null) return;
            if (zoomed) { ResetZoom(); return; }
            zoomed = true;
            viewport.HorizontalScrollBarVisibility = viewport.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            var presentation = PresentationSource.FromVisual(View);
            var scale = presentation == null ? Matrix.Identity : presentation.CompositionTarget.TransformToDevice;
            photo.Width = image.PixelWidth / scale.M11;
            photo.Height = image.PixelHeight / scale.M22;
            photo.Stretch = Stretch.Fill;
            if (zoom != null) zoom.Content = "适应";
        }

        private void ToggleFullScreen()
        {
            if (!fullScreen && Current == null) return;
            fullScreen = !fullScreen;
            if (fullScreen) previousState = View.WindowState;
            View.WindowState = WindowState.Normal;
            View.WindowStyle = fullScreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
            View.ResizeMode = fullScreen ? ResizeMode.NoResize : ResizeMode.CanResize;
            var frame = Control<Border>("PhotoFrame");
            Grid.SetRow(frame, fullScreen ? 0 : 1);
            Grid.SetRowSpan(frame, fullScreen ? 5 : 1);
            Control<Grid>("Workspace").Margin = fullScreen ? new Thickness(0) : new Thickness(20,0,20,0);
            Control<ColumnDefinition>("RailWidth").Width = new GridLength(fullScreen ? 0 : 202);
            foreach (var name in new[] { "Rail", "PhotoHeader", "PhotoControls", "Filmstrip", "StatusText" })
                Control<UIElement>(name).Visibility = fullScreen ? Visibility.Collapsed : Visibility.Visible;
            View.WindowState = fullScreen ? WindowState.Maximized : previousState;
            if (fullScreen)
            {
                View.Focus();
                Notify("← → 翻图    ·    Tab 切换版本    ·    Delete 回收    ·    Ctrl+Z 撤销    ·    Esc 退出全屏");
            }
            else
            {
                Control<Border>("FullScreenNotice").Visibility = Visibility.Collapsed;
                noticeTimer.Stop();
                status.Text = scanStatus;
                if (film.SelectedItem != null) film.ScrollIntoView(film.SelectedItem);
            }
        }

        private async void OnKey(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F && !fullScreen && search.IsEnabled)
            {
                e.Handled = true;
                search.Focus();
                search.SelectAll();
                return;
            }
            if (search.IsKeyboardFocusWithin)
            {
                if (e.Key == Key.Escape) { search.Clear(); games.Focus(); e.Handled = true; }
                if (e.Key == Key.Enter)
                {
                    if (games.Items.Count > 1) games.SelectedIndex = 1;
                    games.Focus();
                    e.Handled = true;
                }
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
            {
                e.Handled = true;
                if (!e.IsRepeat) await UndoDelete();
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (!fullScreen && platforms.IsKeyboardFocusWithin && (e.Key == Key.Left || e.Key == Key.Right)) return;
            switch (e.Key)
            {
                case Key.Left: e.Handled = true; Move(-1); break;
                case Key.Right: e.Handled = true; Move(1); break;
                case Key.Delete: e.Handled = true; if (!e.IsRepeat) await DeleteCurrent(); break;
                case Key.F11: e.Handled = true; if (!e.IsRepeat) ToggleFullScreen(); break;
                case Key.Tab:
                    if (version.IsEnabled)
                    { e.Handled = true; if (!e.IsRepeat) await SwitchVersion(); }
                    break;
                case Key.Escape: if (fullScreen) { e.Handled = true; ToggleFullScreen(); } break;
                case Key.F5: e.Handled = true; if (!e.IsRepeat && !scanning) await Scan(); break;
            }
        }
    }
}
