using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ShotBrowser
{
    public sealed class ImportRequest
    {
        public ImportPlatform Platform;
        public string[] Paths;
        public string ManualGame;
        public bool MoveSources = true;
        public bool IncludeUnrecognized;
        internal ImportSourceResult Preview;
    }

    public static class ImportDialog
    {
        public static ImportRequest Choose(Window owner)
        {
            Window window;
            using (Stream xaml = typeof(ImportDialog).Assembly.GetManifestResourceStream("ShotBrowser.ImportDialog.xaml"))
            {
                if (xaml == null) throw new InvalidOperationException("无法加载导入窗口。");
                window = (Window)XamlReader.Load(xaml);
            }
            if (owner != null)
            {
                window.Owner = owner;
                window.Icon = owner.Icon;
            }
            var dialog = new Selection(window);
            return window.ShowDialog() == true ? dialog.Result : null;
        }

        private sealed class Selection
        {
            private const string StandardImages = "*.png;*.jpg;*.jpeg";
            private readonly Window view;
            private readonly ListBox list;
            private readonly TextBox manual;
            private readonly TextBlock hint;
            private readonly TextBlock count;
            private readonly TextBlock error;
            private readonly Button confirm;
            private readonly Button clear;
            private readonly TextBlock previewSummary;
            private readonly ListBox previewGames;
            private readonly CheckBox includeUnrecognized;
            private readonly List<string> paths = new List<string>();
            private CancellationTokenSource scanning;
            private ImportSourceResult preview;
            private bool folderSelected;
            private bool deckSelected;
            private string ps5Title = "";
            private string deckAppId = "";
            private string lastFolder;
            public ImportRequest Result { get; private set; }

            public Selection(Window window)
            {
                view = window;
                list = (ListBox)view.FindName("Sources");
                manual = (TextBox)view.FindName("Manual");
                hint = (TextBlock)view.FindName("GameHint");
                count = (TextBlock)view.FindName("Count");
                error = (TextBlock)view.FindName("ErrorMessage");
                confirm = (Button)view.FindName("Confirm");
                var moveSources = (CheckBox)view.FindName("MoveSources");
                moveSources.Checked += delegate { confirm.Content = "移动导入"; };
                moveSources.Unchecked += delegate { confirm.Content = "复制导入"; };
                clear = (Button)view.FindName("Clear");
                previewSummary = (TextBlock)view.FindName("PreviewSummary");
                previewGames = (ListBox)view.FindName("PreviewGames");
                includeUnrecognized = (CheckBox)view.FindName("IncludeUnrecognized");
                includeUnrecognized.Checked += delegate { ShowPreview(); };
                includeUnrecognized.Unchecked += delegate { ShowPreview(); };
                view.Closed += delegate { if (scanning != null) scanning.Cancel(); };
                ((Button)view.FindName("FilePicker")).Click += delegate { PickFiles(); };
                ((Button)view.FindName("FolderPicker")).Click += delegate { PickFolder(); };
                ((RadioButton)view.FindName("Ps5")).Checked += delegate { SwitchPlatform(false); };
                ((RadioButton)view.FindName("Deck")).Checked += delegate { SwitchPlatform(true); };
                clear.Click += delegate { paths.Clear(); folderSelected = false; RefreshPaths(); };
                manual.TextChanged += delegate { Validate(); };
                confirm.Click += delegate
                {
                    Result = new ImportRequest {
                        Platform = deckSelected ? ImportPlatform.SteamDeck : ImportPlatform.PS5,
                        Paths = paths.ToArray(), ManualGame = manual.Text.Trim(),
                        MoveSources = moveSources.IsChecked == true,
                        IncludeUnrecognized = includeUnrecognized.IsChecked == true,
                        Preview = preview
                    };
                    view.DialogResult = true;
                };
                SwitchPlatform(false);
                RefreshPaths();
            }

            private void SwitchPlatform(bool deck)
            {
                if (deckSelected) deckAppId = manual.Text;
                else ps5Title = manual.Text;
                deckSelected = deck;
                manual.Text = deck ? deckAppId : ps5Title;
                ((Label)view.FindName("GameLabel")).Content = deck ? "备用 Steam AppID（可选）" : "指定游戏名称（可选）";
                hint.Text = deck
                    ? "优先使用 Steam 截图目录和文件名中的 AppID，散图可手填以覆盖数字文件夹名。"
                    : "按游戏目录和文件名归类。填写名称后，所选截图将归入同一游戏。";
                Validate();
            }

            private void PickFiles()
            {
                string extensions = deckSelected ? StandardImages + ";*.avif;*.jxr" : StandardImages;
                var picker = new OpenFileDialog {
                    Multiselect = true, CheckFileExists = true, RestoreDirectory = true,
                    Title = deckSelected ? "选择 Steam Deck 截图" : "选择 PS5 截图",
                    Filter = "截图 (" + extensions + ")|" + extensions
                };
                if (Directory.Exists(lastFolder)) picker.InitialDirectory = lastFolder;
                if (picker.ShowDialog(view) != true) return;
                if (folderSelected) paths.Clear();
                folderSelected = false;
                var existing = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
                foreach (string path in picker.FileNames)
                    if (existing.Add(path)) paths.Add(path);
                lastFolder = Path.GetDirectoryName(picker.FileName);
                RefreshPaths();
            }

            private void PickFolder()
            {
                using (var picker = new Forms.FolderBrowserDialog())
                {
                    picker.Description = deckSelected ? "选择 Steam Deck 截图目录，可包含多个游戏" : "选择 PS5 导出目录，可包含多个游戏";
                    picker.ShowNewFolderButton = false;
                    if (Directory.Exists(lastFolder)) picker.SelectedPath = lastFolder;
                    var owner = new NativeOwner(new WindowInteropHelper(view).Handle);
                    if (picker.ShowDialog(owner) != Forms.DialogResult.OK) return;
                    lastFolder = picker.SelectedPath;
                    paths.Clear();
                    paths.Add(lastFolder);
                    folderSelected = true;
                    RefreshPaths();
                }
            }

            private void RefreshPaths()
            {
                list.ItemsSource = paths.Select(p => folderSelected
                    ? (FileSystemInfo)new DirectoryInfo(p) : new FileInfo(p)).ToArray();
                ((TextBlock)view.FindName("EmptySources")).Visibility = paths.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                clear.IsEnabled = paths.Count > 0;
                count.Text = paths.Count == 0 ? "" : folderSelected ? "已选 1 个文件夹（含子文件夹）" : "已选 " + paths.Count + " 个文件";
                Validate();
            }

            private void Validate()
            {
                string value = manual.Text.Trim();
                uint appId;
                if (deckSelected && value.Length > 0 &&
                    (!UInt32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out appId) || appId == 0))
                    error.Text = "AppID 应是大于零的有效数字编号。";
                else if (!deckSelected && !folderSelected && paths.Any(p =>
                    String.Equals(Path.GetExtension(p), ".avif", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(Path.GetExtension(p), ".jxr", StringComparison.OrdinalIgnoreCase)))
                    error.Text = "PS5 仅支持 PNG 和 JPEG。请重新选择文件。";
                else error.Text = "";
                RefreshPreview(value);
            }

            private async void RefreshPreview(string manualGame)
            {
                if (scanning != null) scanning.Cancel();
                preview = null;
                confirm.IsEnabled = false;
                previewGames.ItemsSource = null;
                previewGames.Visibility = Visibility.Collapsed;
                includeUnrecognized.IsChecked = false;
                includeUnrecognized.Visibility = Visibility.Collapsed;
                previewSummary.Text = "";
                if (paths.Count == 0 || error.Text.Length != 0) return;

                var operation = new CancellationTokenSource();
                scanning = operation;
                string[] inputs = paths.ToArray();
                ImportPlatform platform = deckSelected ? ImportPlatform.SteamDeck : ImportPlatform.PS5;
                previewSummary.Text = "正在按游戏统计图片…";
                try
                {
                    await Task.Delay(220, operation.Token);
                    var found = await Task.Run(() => {
                        var files = ImportSources.Find(inputs, platform, manualGame, operation.Token);
                        if (platform == ImportPlatform.SteamDeck && files.Items.Count != 0)
                        {
                            var ids = files.Items.Select(f => f.GameId).Distinct().ToArray();
                            var names = Catalog.ResolveNames(Catalog.DetectSteamRoot(), ids, new Dictionary<string, string>());
                            foreach (var item in files.Items)
                            {
                                string title;
                                if (names.TryGetValue(item.GameId, out title)) item.GameName = title;
                            }
                        }
                        return files;
                    }, operation.Token);
                    if (operation.IsCancellationRequested) return;
                    preview = found;
                    ShowPreview();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!operation.IsCancellationRequested) previewSummary.Text = "预览失败：" + ex.Message;
                }
                finally
                {
                    if (scanning == operation) scanning = null;
                    operation.Dispose();
                }
            }

            private void ShowPreview()
            {
                if (preview == null) return;
                var selected = preview.Selected(includeUnrecognized.IsChecked == true);
                var groups = selected.GroupBy(f => f.GameId).Select(group => new {
                    Title = group.First().GameName, Count = group.Count(),
                    Paths = String.Join(Environment.NewLine, group.Take(10).Select(f => f.Source))
                }).OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
                previewSummary.Text = String.Format("已选 {0} 款游戏的 {1} 个图片文件", groups.Count, selected.Count);
                if (preview.Skipped > 0) previewSummary.Text += "   ·   跳过 " + preview.Skipped + " 项";
                previewGames.ItemsSource = groups;
                previewGames.Visibility = groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                int unknown = preview.Unrecognized.Count;
                if (unknown > 0)
                {
                    includeUnrecognized.Content = "同时导入 " + unknown + " 张未识别图片（可能包含普通照片）";
                    includeUnrecognized.ToolTip = String.Join(Environment.NewLine, preview.Unrecognized.Take(10).Select(f => f.Source));
                    includeUnrecognized.Visibility = Visibility.Visible;
                }
                confirm.IsEnabled = selected.Count > 0;
            }
        }

        private sealed class NativeOwner : Forms.IWin32Window
        {
            public IntPtr Handle { get; private set; }
            public NativeOwner(IntPtr handle) { Handle = handle; }
        }
    }
}
