using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace ShotBrowser
{
    public sealed class ArchiveChoice
    {
        public string DirectoryName;
        public bool IncludeExternal;
        public string Platform;
    }

    public static class ArchiveDialog
    {
        public static ArchiveChoice Choose(Window owner, string initialName, string gameName, string platform,
            int shotCount, string completedRoot, bool renaming, int externalCount)
        {
            var dialog = CreateDialog(owner);
            var prompt = new Prompt(dialog, initialName, gameName, platform, shotCount, completedRoot, renaming, externalCount);
            return dialog.ShowDialog() == true ? prompt.Result : null;
        }

        public static string ResumePending(Window owner, string workingRoot, string steamRoot, string archiveFolder)
        {
            return GalleryArchive.ResumePending(workingRoot, steamRoot, archiveFolder,
                missing => owner.Dispatcher.Invoke(() => ConfirmMissing(owner, archiveFolder, missing)));
        }

        private static bool ConfirmMissing(Window owner, string folder, string[] missing)
        {
            var dialog = CreateDialog(owner);
            dialog.Title = "确认缺失的归档图片";
            ((TextBlock)dialog.FindName("Heading")).Text = "有 " + missing.Length + " 份图片缺失";
            ((TextBlock)dialog.FindName("Context")).Text = folder;
            ((StackPanel)dialog.FindName("NameFields")).Visibility = Visibility.Collapsed;
            ((StackPanel)dialog.FindName("ArchiveDetails")).Visibility = Visibility.Collapsed;
            ((StackPanel)dialog.FindName("MissingDetails")).Visibility = Visibility.Visible;
            ((TextBox)dialog.FindName("MissingPaths")).Text = String.Join(Environment.NewLine, missing);
            var confirm = (Button)dialog.FindName("Confirm");
            confirm.Content = "跳过缺失项并继续";
            confirm.Click += delegate { dialog.DialogResult = true; };
            return dialog.ShowDialog() == true;
        }

        private static Window CreateDialog(Window owner)
        {
            Window dialog;
            using (var stream = typeof(ArchiveDialog).Assembly.GetManifestResourceStream("ShotBrowser.ArchiveDialog.xaml"))
            {
                if (stream == null) throw new InvalidOperationException("无法加载归档窗口。");
                dialog = (Window)XamlReader.Load(stream);
            }
            if (owner != null)
            {
                dialog.Owner = owner;
                dialog.Icon = owner.Icon;
            }
            dialog.MaxHeight = Math.Max(200, SystemParameters.WorkArea.Height - 20);
            return dialog;
        }

        private sealed class Prompt
        {
            private readonly Window view;
            private readonly string originalName;
            private readonly string root;
            private readonly string platform;
            private readonly bool renaming;
            private readonly bool mixed;
            private readonly int externalCount;
            private readonly TextBox name;
            private readonly TextBox destination;
            private readonly TextBlock error;
            private readonly Button confirm;
            private readonly CheckBox external;
            private readonly RadioButton deck;
            public ArchiveChoice Result { get; private set; }

            public Prompt(Window view, string initialName, string gameName, string platform, int shotCount,
                string completedRoot, bool renaming, int externalCount)
            {
                this.view = view;
                this.root = completedRoot;
                this.platform = platform;
                this.renaming = renaming;
                this.externalCount = externalCount;
                this.originalName = initialName ?? "";
                mixed = !renaming && platform == "Steam+Steam Deck";
                name = Get<TextBox>("DirectoryName");
                destination = Get<TextBox>("Destination");
                error = Get<TextBlock>("Error");
                confirm = Get<Button>("Confirm");
                external = Get<CheckBox>("External");
                external.Content = "同时移动 " + externalCount + " 份关联的外部图片";
                external.Checked += delegate { ShowScope(); };
                external.Unchecked += delegate { ShowScope(); };
                deck = Get<RadioButton>("DeckOption");
                view.Title = renaming ? "重命名目录" : "归档当前游戏";
                Get<TextBlock>("Heading").Text = view.Title;
                var context = Get<TextBlock>("Context");
                context.Text = mixed ? gameName : gameName + "   ·   " + platform + "   ·   " + shotCount + " 张截图";
                context.Visibility = renaming ? Visibility.Collapsed : Visibility.Visible;
                Get<StackPanel>("PlatformOptions").Visibility = mixed ? Visibility.Visible : Visibility.Collapsed;
                Get<StackPanel>("ArchiveDetails").Visibility = renaming ? Visibility.Collapsed : Visibility.Visible;
                confirm.Content = renaming ? "保存名称" : "移动并归档";
                confirm.IsDefault = renaming;
                Get<RadioButton>("SteamOption").Checked += delegate { ShowScope(); };
                deck.Checked += delegate { ShowScope(); };
                name.TextChanged += delegate { ShowDestination(); };
                name.Text = originalName;
                view.ContentRendered += delegate { name.Focus(); name.SelectAll(); };
                confirm.Click += delegate
                {
                    Result = new ArchiveChoice {
                        DirectoryName = name.Text,
                        Platform = SelectedPlatform,
                        IncludeExternal = !renaming && SelectedPlatform == "Steam" && externalCount > 0 && external.IsChecked == true
                    };
                    view.DialogResult = true;
                };
                ShowScope();
                ShowDestination();
            }

            private T Get<T>(string controlName) where T : FrameworkElement
            {
                return (T)view.FindName(controlName);
            }

            private string SelectedPlatform
            {
                get { return mixed ? (deck.IsChecked == true ? "Steam Deck" : "Steam") : platform; }
            }

            private void ShowScope()
            {
                if (renaming) return;
                bool steam = SelectedPlatform == "Steam";
                Get<TextBlock>("Scope").Text = steam
                    ? @"移动相关 Steam 账户下此游戏的整个 760\remote\AppID 文件夹，包括 screenshots、缩略图以及同目录内的其他文件。"
                    : "将「整理中」内属于此游戏的 " + SelectedPlatform + " 截图移入下面的归档目录。";
                var consequence = Get<TextBlock>("Consequence");
                consequence.Text = steam ? "移动后，Steam 在原位置将找不到这些本地截图，可能无法在客户端查看或上传。归档后的图片可在「已完成」中查看。" : "";
                consequence.Visibility = steam ? Visibility.Visible : Visibility.Collapsed;
                external.Visibility = steam && externalCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                var hint = Get<TextBlock>("ExternalHint");
                hint.Visibility = external.Visibility;
                hint.Text = external.IsChecked == true
                    ? "这 " + externalCount + " 份外部图片会一起移入归档目录。"
                    : "这 " + externalCount + " 份外部图片会留在原位置，归档后仍显示在「整理中」。";
            }

            private void ShowDestination()
            {
                string directory = name.Text;
                string problem = String.IsNullOrWhiteSpace(directory) ? "请输入目录名称。" :
                    GalleryArchive.IsValidName(directory) ? null : "请输入有效的单个文件夹名，避免路径、保留名、首尾空格和首尾句点。";
                string path = null;
                if (problem == null)
                {
                    try { path = Path.Combine(root, directory); }
                    catch (ArgumentException) { problem = "目标目录名称无效。"; }
                }
                bool unchanged = renaming && String.Equals(directory, originalName, StringComparison.Ordinal);
                // An existing directory can be a resumable archive. Let the archive
                // transaction verify its pending manifest and platform selection.
                if (problem == null && renaming && !String.Equals(directory, originalName, StringComparison.OrdinalIgnoreCase) &&
                    (Directory.Exists(path) || File.Exists(path)))
                    problem = "已完成目录中已有这个名称，请换一个名称。";
                destination.Text = path ?? "";
                destination.ToolTip = path;
                error.Text = problem ?? "";
                error.Visibility = problem == null ? Visibility.Collapsed : Visibility.Visible;
                confirm.IsEnabled = problem == null && !unchanged;
            }

        }
    }
}
