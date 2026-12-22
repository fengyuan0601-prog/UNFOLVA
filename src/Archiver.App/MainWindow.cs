// SPDX-License-Identifier: MIT
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ideorin.Archiver.Core;
using Microsoft.Win32;

namespace Ideorin.Archiver.App;

public sealed class TaskRow : INotifyPropertyChanged
{
    public string Title { get; init; } = "";
    public string Destination { get; init; } = "";
    public ArchiveRequest Request { get; init; } = new(); // Always stripped of the password.
    public WorkerEvent? Result { get; set; }
    // Entries already written by this task and the archive they came from, so a retry does not write them again.
    public HashSet<int> Done { get; } = [];
    public string? DoneStamp { get; set; }
    public ArchiveRequest Resume(string? secret) => Done.Count == 0 || DoneStamp == null || Request.Operation != "extract" ? Request with { Password = secret }
        : Request with { Password = secret, Done = [.. Done], ExpectedArchiveStamp = DoneStamp };
    private string status = "等待中";
    public string Status { get => status; set { status = value; PropertyChanged?.Invoke(this, new(nameof(Status))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class MainWindow : Window
{
    // "1.1" for a minor release, "1.1.1" for a maintenance release.
    private static string DisplayVersion
    {
        get
        {
            var v = typeof(MainWindow).Assembly.GetName().Version;
            return v == null ? "" : v.ToString(v.Build > 0 ? 3 : 2);
        }
    }
    private readonly ObservableCollection<TaskRow> taskRows = [];
    private readonly Queue<(ArchiveRequest Request, TaskRow Row)> queue = new();
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private ArchiveItem[] entries = [];
    private readonly Dictionary<(string? Folder, int Id), FileRow> selectedRows = new();
    private bool restoringRows;
    private string archive = "", folder = "", lastOutput = "";
    private string? password;
    private bool busy, loading, closing, closeReady, changingEncoding, interactionActive;
    private CancellationTokenSource? active;
    private Task activeOperation = Task.CompletedTask;
    private Preferences preferences;
    private string? archiveStamp;
    private int loadedEncoding;

    private static readonly string[] ConflictNames = ["保留两者，自动重命名", "跳过已有文件", "校验完成后覆盖"];

    public MainWindow() : this(AppStorage.Load()) { }

    internal MainWindow(Preferences preferences) : this(preferences, Task.FromResult(Array.Empty<string>())) { }

    internal MainWindow(Preferences preferences, Task<string[]> startupCommand)
    {
        this.preferences = preferences;
        InitializeComponent();
        // Size before WPF centres the window so smaller work areas keep the title bar visible.
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(760, workArea.Width - 30);
        MinHeight = Math.Min(500, workArea.Height - 35);
        Width = Math.Min(1180, workArea.Width - 30);
        Height = Math.Min(760, workArea.Height - 35);
        Icon = BitmapFrame.Create(new Uri(Path.Combine(AppContext.BaseDirectory, "unfolva.ico")));
        BrandIcon.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png")));
        EmptyBrandIcon.Source = BrandIcon.Source;
        VersionText.Text = $"{DisplayVersion}\nIDEORIN";
        Title = Program.AppTitle;
        TaskList.ItemsSource = taskRows;
        Sort.ItemsSource = new[] { "名称 ↑", "名称 ↓", "大小 ↓", "时间 ↓" }; Sort.SelectedIndex = 0;
        Encoding.ItemsSource = new[] { "编码：自动", "旧中文 GB18030", "日文 Shift-JIS", "西文 CP437" }; Encoding.SelectedIndex = 0;
        ApplyTheme();
        SourceInitialized += (_, _) => WindowAppearance.Apply(this, preferences.Light);
        if (AppStorage.StorageStatus != null) Footer.Text = AppStorage.StorageStatus;
        OpenButton.Click += async (_, _) => await Guard(PickArchive);
        EmptyOpenButton.Click += async (_, _) => await Guard(PickArchive);
        CreateButton.Click += async (_, _) => await Guard(() => CreateDialog());
        SettingsButton.Click += async (_, _) => await Guard(Settings);
        RecentButton.Click += async (_, _) => await Guard(Recent);
        OpenButton.ToolTip = "打开压缩包（Ctrl+O）";
        CreateButton.ToolTip = "新建压缩包（Ctrl+N）";
        SettingsButton.ToolTip = "设置与关于（Ctrl+,）";
        ExtractButton.Click += async (_, _) => await Guard(() => ExtractDialog());
        TestButton.Click += async (_, _) => await Guard(TestArchive);
        ClearSelectionButton.IsEnabled = false;
        ClearSelectionButton.Click += (_, _) => ClearSelections();
        UpButton.Click += async (_, _) => await Guard(GoUp);
        OverviewButton.Click += async (_, _) => await Guard(ToggleOverview);
        Files.LoadingRow += (_, e) => ApplyDetailsVisibility(e.Row);
        CancelButton.Click += (_, _) => { active?.Cancel(); TaskState.Text = "正在取消…"; };
        CancelAllButton.Click += (_, _) => CancelAll();
        OutputButton.Click += (_, _) => { if (lastOutput.Length > 0) OpenFolder(lastOutput); };
        TaskInfoButton.Click += async (_, _) => await Guard(TaskInfo);
        CompactTasksButton.Click += async (_, _) => await Guard(CompactTasks);
        TaskList.MouseDoubleClick += async (_, _) => await Guard(TaskInfo);
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); _ = RefreshFiles(); };
        Search.TextChanged += (_, _) => { if (!changingView) { searchTimer.Stop(); searchTimer.Start(); } };
        Sort.SelectionChanged += async (_, _) => { if (!changingView) { searchTimer.Stop(); await RefreshFiles(); } };
        Encoding.SelectionChanged += async (_, _) =>
        {
            if (changingEncoding || loading || archive.Length == 0) return;
            if (busy) { RevertEncoding(); Info("任务进行中", "请等待当前任务完成，再预览另一种文件名编码。"); return; }
            bool ok = await OpenArchive(archive, password, true);
            if (!ok) RevertEncoding();
        };
        Files.SelectionChanged += (_, e) =>
        {
            if (restoringRows) return;
            foreach (FileRow row in e.RemovedItems) selectedRows.Remove(SelectionKey(row));
            foreach (FileRow row in e.AddedItems) selectedRows[SelectionKey(row)] = row;
            UpdateFooter();
        };
        Files.MouseDoubleClick += async (_, e) =>
        {
            if (HasVisibleDialog() || e.OriginalSource is not DependencyObject source ||
                FindRow(source)?.Item is not FileRow row) return;
            while (source != null && source is not DataGridRow)
            {
                if (source is Button or TextBox or DataGridDetailsPresenter) return;
                source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
            }
            e.Handled = true;
            await Guard(() => OpenRow(row));
        };
        Files.PreviewKeyDown += async (_, e) =>
        {
            if (HasVisibleDialog() || Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is TextBox) return;
            if (e.Key == Key.F4 && Files.CurrentItem is FileRow current)
            { e.Handled = true; ToggleDetails(current); }
            else if (e.Key == Key.Enter && e.OriginalSource is not Button && Files.CurrentItem is FileRow row)
            { e.Handled = true; await Guard(() => OpenRow(row)); }
            else if (e.Key == Key.Back && e.OriginalSource is not Button)
            { e.Handled = true; await Guard(GoUp); }
        };
        PreviewKeyDown += async (_, e) =>
        {
            if (HasVisibleDialog()) return;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { Search.Focus(); Search.SelectAll(); e.Handled = true; }
            else if (key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; await Guard(PickArchive); }
            else if (key == Key.N && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; await Guard(() => CreateDialog()); }
            else if (key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; await Guard(Settings); }
            else if (key == Key.Up && Keyboard.Modifiers == ModifierKeys.Alt) { e.Handled = true; await Guard(GoUp); }
            else if (key == Key.Home && Keyboard.Modifiers == ModifierKeys.Control && e.OriginalSource is not TextBox)
            { e.Handled = true; await Guard(ToggleOverview); }
        };
        DragOver += (_, e) => { e.Effects = !loading && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += async (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) await Guard(() => HandlePaths(paths)); };
        Closing += OnClosing;
        SizeChanged += (_, _) => ResponsiveLayout();
        Files.SizeChanged += (_, _) => FitFileColumns();
        Loaded += async (_, _) =>
        {
            ResponsiveLayout();
            await RefreshFiles();
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await Guard(async () => await HandleCommand(await startupCommand));
        };
    }
    private Task OpenRow(FileRow row)
    {
        if (row.Folder) return NavigateFolder(row.Key + "/");
        ToggleDetails(row);
        return Task.CompletedTask;
    }

    private Task GoUp()
    {
        if (folder.Length == 0) return Task.CompletedTask;
        string parent = folder.TrimEnd('/');
        int slash = parent.LastIndexOf('/');
        return NavigateFolder(slash < 0 ? "" : parent[..(slash + 1)]);
    }
    private static DataGridRow? FindRow(DependencyObject? source)
    {
        while (source != null && source is not DataGridRow)
            source = source is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        return source as DataGridRow;
    }
    private void ResponsiveLayout()
    {
        if (RailColumn == null || TaskPane == null) return;
        RailColumn.Width = new GridLength(ActualWidth < 950 ? 146 : 164);
        bool showTasks = (busy || queue.Count > 0) && ActualWidth >= 1180;
        TaskColumn.Width = new GridLength(showTasks ? 264 : 0);
        TaskPane.Visibility = showTasks ? Visibility.Visible : Visibility.Collapsed;
        CompactTasksButton.Visibility = Visibility.Visible;
        CompactTasksButton.Content = taskRows.Count == 0 ? "任务" : $"任务 · {taskRows.Count}";
        ModifiedColumn.Visibility = ActualWidth - RailColumn.Width.Value - TaskColumn.Width.Value < 720 ? Visibility.Collapsed : Visibility.Visible;
        Search.Width = ActualWidth < 950 ? 142 : 192;
        FitFileColumns();
    }
    private void FitFileColumns()
    {
        if (Files.ActualWidth <= 0) return;
        // Keep metadata readable when a resize also hides the timestamp column.
        // Recompute against the arranged grid instead of retaining its old star allocation.
        double metadataWidth = Files.Columns.Skip(1).Where(column => column.Visibility == Visibility.Visible)
            .Sum(column => Math.Max(column.MinWidth, column.Width.Value));
        NameColumn.Width = new DataGridLength(Math.Max(140, Files.ActualWidth - metadataWidth - SystemParameters.VerticalScrollBarWidth - 2));
    }
    private bool HasVisibleDialog() => OwnedWindows.Cast<Window>().Any(window => window.IsVisible);
    private async Task Guard(Func<Task> action)
    {
        // A modal dialog runs a nested dispatcher loop. Ignore repeated owner
        // commands until the current interaction has returned.
        if (interactionActive || HasVisibleDialog()) return;
        interactionActive = true;
        try { await action(); }
        catch (ArchiveProblem e) { if (!closing) Info("操作未完成", e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Security.SecurityException)
        { if (!closing) Info("操作未完成", "请检查文件路径、访问权限与任务状态，然后重试。未确认成功。"); }
        finally { interactionActive = false; }
    }
    private void Info(string title, string text)
    {
        if (closing) return;
        var dialog = new AppDialog(this, title, "知道了", ""); dialog.Note(text, false); dialog.ShowDialog();
    }
    private string? AskPassword(string title, string message = "密码只用于本次操作，不保存。取消会跳过此任务的重试。")
    {
        if (closing) return null;
        var dialog = new AppDialog(this, title, "重试"); var box = new PasswordBox(); dialog.Note(message); dialog.Field("密码", box);
        dialog.Loaded += (_, _) => box.Focus(); bool ok = dialog.ShowDialog() == true; string? result = ok ? box.Password : null; box.Clear(); return result;
    }
    private void RevertEncoding() { changingEncoding = true; Encoding.SelectedIndex = loadedEncoding; changingEncoding = false; }
    private int? CodePage => Encoding.SelectedIndex switch { 1 => 54936, 2 => 932, 3 => 437, _ => null };
    private int? LoadedCodePage => loadedEncoding switch { 1 => 54936, 2 => 932, 3 => 437, _ => null };
    private static ConflictPolicy Conflict(int index) => index switch { 1 => ConflictPolicy.Skip, 2 => ConflictPolicy.Overwrite, _ => ConflictPolicy.Rename };
    private string DefaultParent(string path) => preferences.OutputFolder.Length > 0 ? preferences.OutputFolder : Path.GetDirectoryName(path)!;
    private string DefaultDestination(string path) => Path.Combine(DefaultParent(path), VolumeSet.OutputName(path));
    private async Task PickArchive()
    {
        if (loading) return;
        var picker = new OpenFileDialog { Title = "打开压缩包", Multiselect = true, Filter = ArchiveFormats.OpenFilter, CheckFileExists = true };
        if (picker.ShowDialog(this) == true) await HandlePaths(picker.FileNames);
    }
    private async Task HandlePaths(string[] paths)
    {
        if (loading || paths.Length == 0) return;
        if (paths.Any(Directory.Exists)) { await CreateDialog(paths); return; }
        var distinct = VolumeSet.GroupForBatch(paths);
        if (distinct.Length == 1) await OpenArchive(distinct[0]); else await BatchDialog(distinct);
    }
    private async Task<bool> OpenArchive(string path, string? secret = null, bool preserveView = false)
    {
        if (busy || loading) { Info("任务正在进行", "请等待当前任务完成后再打开压缩包。"); return false; }
        int desiredEncoding = Encoding.SelectedIndex;
        while (!closing)
        {
            loading = true; ExtractButton.IsEnabled = TestButton.IsEnabled = false; TaskState.Text = "读取目录…"; EmptyText.Text = "正在读取目录…";
            Footer.Text = "正在读取压缩包目录…";
            ArchiveNotice.Visibility = Visibility.Collapsed;
            OverviewButton.IsEnabled = false;
            active = new(); CancelButton.IsEnabled = true; Progress.IsIndeterminate = true;
            WorkerEvent result;
            ArchiveCatalog? loadedCatalog = null;
            try
            {
                var operation = WorkerClient.Run(new() { Archive = path, Password = secret, CodePage = CodePage, MaxBytes = preferences.MaxGiB * 1024L * 1024 * 1024, MaxEntries = preferences.MaxEntries }, _ => { }, active.Token);
                activeOperation = operation; result = await operation;
                if (result.Success)
                {
                    var token = active.Token;
                    var indexing = Task.Run(() => new ArchiveCatalog(result.Items ?? [], token), token);
                    activeOperation = indexing;
                    loadedCatalog = await indexing;
                }
            }
            catch (OperationCanceledException) { result = new() { Code = "cancelled", Message = "已取消读取目录。" }; }
            catch { result = new() { Code = "worker", Message = "读取进程异常退出，未确认成功。" }; }
            finally { active.Dispose(); active = null; loading = false; CancelButton.IsEnabled = false; Progress.IsIndeterminate = false; }
            if (closing) return false;
            if (!result.Success)
            {
                TaskState.Text = result.Code == "cancelled" ? "已取消读取" : "读取未完成"; TaskDetail.Text = result.Message;
                Footer.Text = TaskState.Text + " · " + result.Message;
                ExtractButton.IsEnabled = TestButton.IsEnabled = archive.Length > 0; EmptyText.Text = "打开或拖入压缩包";
                if (result.Code == "password")
                {
                    secret = AskPassword("输入密码重试", result.Message + "\n\n密码仅用于本次操作，不会保存。请确认密码后重试，或取消返回。");
                    if (secret != null) continue;
                }
                ArchiveNotice.Text = $"{TaskState.Text} · {Path.GetFileName(path)}{Environment.NewLine}{result.Message}";
                ArchiveNotice.Visibility = Visibility.Visible;
                UpdateOverview();
                return false;
            }
            archive = result.Path ?? path; password = secret; loadedEncoding = desiredEncoding; entries = result.Items ?? [];
            archiveStamp = result.ArchiveStamp;
            // A reopened or re-decoded archive supplies a new directory snapshot.
            ClearSelections();
            Files.ItemsSource = Array.Empty<FileRow>();
            ResetBrowser(loadedCatalog!, preserveView);
            Heading.Text = Path.GetFileName(archive); Subheading.Text = archive; Subheading.ToolTip = archive;
            Title = Heading.Text + " · " + Program.AppTitle;
            TaskState.Text = "准备就绪"; TaskDetail.Text = preserveView ? "目录编码预览已更新。解压将使用当前显示的编码。" : result.Message;
            Remember(archive);
            await RefreshFiles();
            if (!loading && !closing) ExtractButton.IsEnabled = TestButton.IsEnabled = true;
            return true;
        }
        return false;
    }
    private static (string? Folder, int Id) SelectionKey(FileRow row) =>
        row.Folder ? (row.Key, -1) : (null, row.Id);

    private void ClearSelections()
    {
        selectedRows.Clear();
        Files.UnselectAll();
        UpdateFooter();
    }

    private void UpdateFooter()
    {
        ClearSelectionButton.IsEnabled = selectedRows.Count > 0;
        if (archive.Length == 0) return;
        var selected = selectedRows.Values;
        decimal bytes = selected.Count == 0 ? catalog.Root.Bytes : selected.Sum(x => (decimal)Math.Max(0, x.Bytes));
        string size = bytes > long.MaxValue ? "> 8 EB" : Display.Bytes((long)bytes);
        int hidden = selected.Count - Files.SelectedItems.Count;
        string detail = selected.Any(row => row.Folder) ? "包含所选文件夹的子项" : size;
        Footer.Text = selected.Count == 0 ? $"{entries.Length:N0} 个条目 · {size} · 原压缩包保留"
            : hidden == 0 ? $"已选 {selected.Count:N0} 项 · {detail}"
            : $"已选 {selected.Count:N0} 项 · {hidden:N0} 项在当前视图之外 · {detail}";
    }
    private int[]? SelectedIds()
    {
        var selected = selectedRows.Values; if (selected.Count == 0) return null;
        var ids = selected.Where(x => !x.Folder).Select(x => x.Id).ToHashSet(); var folders = selected.Where(x => x.Folder).Select(x => x.Key.TrimEnd('/')).ToArray();
        return entries.Where(x => ids.Contains(x.Id) || folders.Any(f => x.Key.TrimEnd('/') == f || x.Key.StartsWith(f + "/", StringComparison.Ordinal))).Select(x => x.Id).ToArray();
    }
    private TextBox AddFolder(AppDialog dialog, string label, string initial)
    {
        var text = AppDialog.TextInput(initial);
        text.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(nameof(TextBox.Text)) { Source = text });
        text.Loaded += (_, _) => { text.CaretIndex = text.Text.Length; text.ScrollToHorizontalOffset(double.MaxValue); };
        dialog.Field(label, text);
        var button = new Button { Content = "选择文件夹…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, -5, 0, 12) };
        button.Click += (_, _) => { var picker = new OpenFolderDialog { Title = label, Multiselect = false }; if (Directory.Exists(text.Text)) picker.InitialDirectory = text.Text; if (picker.ShowDialog(dialog) == true) text.Text = picker.FolderName; };
        dialog.Add(button); return text;
    }
    private static bool ValidDestination(string value)
    {
        try { return Path.IsPathFullyQualified(value) && Path.GetFullPath(value).Length >= 3; } catch { return false; }
    }
    // The worker writes to local disks only. Say so in the dialog rather than when the task starts.
    private static string? DestinationProblem(string value, string invalid) =>
        !ValidDestination(value) ? invalid : SafeOutput.IsNetworkPath(Path.GetFullPath(value)) ? "暂不支持网络位置，包括映射的网络驱动器。请选择本地磁盘中的文件夹。" : null;
    private Task ExtractDialog(bool askDestination = false)
    {
        if (archive.Length == 0) return Task.CompletedTask;
        var selected = SelectedIds();
        int hidden = selectedRows.Count - Files.SelectedItems.Count;
        var action = selected is null ? $"解压全部 {entries.Length:N0} 项" : $"解压所选 {selected.Length:N0} 项";
        var dialog = new AppDialog(this, "解压文件", action);
        if (hidden > 0) dialog.Note($"本次范围包含 {hidden:N0} 个在当前视图之外的所选项目。");
        var destination = AddFolder(dialog, "解压到", DefaultDestination(archive));
        var conflict = AppDialog.Choices(ConflictNames, preferences.Conflict); dialog.Field("遇到同名文件（应用于本次任务）", conflict);
        var secret = new PasswordBox { Password = password ?? "" }; dialog.Field("密码（不保存）", secret);
        var max = AppDialog.TextInput(preferences.MaxGiB.ToString()); dialog.Field("本次解压体积上限（GiB，可调整）", max);
        dialog.Note(selected is null ? "解压全部条目。保留原压缩包。" : $"解压 {selected.Length:N0} 个所选条目，保留目录结构与原压缩包。");
        dialog.Validate = () =>
        {
            if (DestinationProblem(destination.Text, "请选择有效的绝对目录路径。") is { } problem) return dialog.Error(problem, destination);
            if (!long.TryParse(max.Text, out long gib) || gib is < 1 or > 1_000_000) return dialog.Error("请输入 1–1000000 之间的整数 GiB。", max);
            if (conflict.SelectedIndex == 2)
            {
                var confirm = new AppDialog(dialog, "确认覆盖同名文件", "校验后覆盖", "返回", 500);
                confirm.Note("目标目录中同名文件会在对应条目校验成功后替换。");
                return confirm.ShowDialog() == true;
            }
            return true;
        };
        // Folder fields position their caret when loaded; select the custom
        // destination only after all child Loaded handlers have completed.
        if (askDestination) dialog.ContentRendered += (_, _) => { destination.Focus(); destination.SelectAll(); };
        if (dialog.ShowDialog() == true) Enqueue(new() { Operation = "extract", Archive = archive, Destination = destination.Text, Password = secret.Password, CodePage = LoadedCodePage, Selected = selected, ExpectedArchiveStamp = archiveStamp ?? throw new ArchiveProblem("archive-changed", "请重新打开压缩包，再选择要解压的内容。"), Conflict = Conflict(conflict.SelectedIndex), MaxBytes = long.Parse(max.Text) * 1024L * 1024 * 1024, MaxEntries = preferences.MaxEntries });
        secret.Clear(); return Task.CompletedTask;
    }
    private Task TestArchive()
    {
        if (archive.Length == 0) return Task.CompletedTask;
        string? secret = password;
        if (entries.Any(x => x.Encrypted) && string.IsNullOrEmpty(secret)) { secret = AskPassword("测试压缩包密码"); if (secret == null) return Task.CompletedTask; }
        Enqueue(new() { Operation = "test", Archive = archive, Password = secret, CodePage = LoadedCodePage, ExpectedArchiveStamp = archiveStamp, MaxBytes = preferences.MaxGiB * 1024L * 1024 * 1024, MaxEntries = preferences.MaxEntries }); return Task.CompletedTask;
    }
    private Task BatchDialog(string[] paths)
    {
        var dialog = new AppDialog(this, "批量解压", "加入队列"); dialog.Note($"已归并为 {paths.Length:N0} 个独立压缩包。每个包解压到自己的文件夹。单个失败后继续后续任务。");
        var destination = AddFolder(dialog, "输出父目录", DefaultParent(paths[0]));
        var secret = new PasswordBox(); dialog.Field("本批密码（可留空，不保存）", secret);
        var conflict = AppDialog.Choices(ConflictNames, preferences.Conflict); dialog.Field("遇到同名文件", conflict);
        dialog.Note("密码失败时会针对当前包提示重试；取消密码框会继续后续任务。可随时取消全部任务。");
        dialog.Validate = () => DestinationProblem(destination.Text, "请选择有效的绝对目录路径。") is not { } problem || dialog.Error(problem, destination);
        if (dialog.ShowDialog() == true)
        {
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                string name = VolumeSet.OutputName(path), target = Path.Combine(destination.Text, name);
                for (int suffix = 2; !reserved.Add(Path.GetFullPath(target)); suffix++) target = Path.Combine(destination.Text, $"{name} ({suffix})");
                Enqueue(new() { Operation = "extract", Archive = path, Destination = target, Password = secret.Password, CodePage = CodePage, Conflict = Conflict(conflict.SelectedIndex), MaxBytes = preferences.MaxGiB * 1024L * 1024 * 1024, MaxEntries = preferences.MaxEntries }, false);
            }
            StartQueue();
        }
        secret.Clear(); return Task.CompletedTask;
    }
    private Task CreateDialog(string[]? sources = null, bool zipOnly = false)
    {
        if (loading) return Task.CompletedTask;
        if (sources == null)
        {
            var choose = new AppDialog(this, "选择要压缩的内容", "选择文件"); choose.Note("可选择多个文件，也可以选择文件夹。右键支持混合选择文件与文件夹。");
            var folders = new Button { Content = "选择文件夹…" }; string[]? selectedFolders = null;
            folders.Click += (_, _) => { var picker = new OpenFolderDialog { Title = "选择要压缩的文件夹", Multiselect = true }; if (picker.ShowDialog(choose) == true) { selectedFolders = picker.FolderNames; choose.DialogResult = true; } }; choose.Add(folders);
            if (choose.ShowDialog() != true) return Task.CompletedTask;
            if (selectedFolders != null) sources = selectedFolders;
            else { var picker = new OpenFileDialog { Title = "选择要压缩的文件", Multiselect = true, Filter = "所有文件|*.*" }; if (picker.ShowDialog(this) != true) return Task.CompletedTask; sources = picker.FileNames; }
        }
        if (sources.Length == 0) return Task.CompletedTask;
        var dialog = new AppDialog(this, "新建压缩包", "创建"); dialog.Note($"已选择 {sources.Length:N0} 个源项目，保留全部源文件。");
        var destination = AppDialog.TextInput(Path.Combine(Path.GetDirectoryName(sources[0])!, Path.GetFileName(sources[0]).TrimEnd('.') + ".zip"));
        dialog.Field("保存路径", destination);
        var format = AppDialog.Choices(["ZIP", "7z"]); format.IsEnabled = !zipOnly;
        var browse = new Button { Content = "选择保存位置…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, -5, 0, 12) };
        browse.Click += (_, _) => { var picker = new SaveFileDialog { Title = "保存压缩包", Filter = format.SelectedIndex == 1 ? "7z 压缩包|*.7z" : "ZIP 压缩包|*.zip", FileName = Path.GetFileName(destination.Text), OverwritePrompt = false }; if (picker.ShowDialog(dialog) == true) destination.Text = picker.FileName; }; dialog.Add(browse);
        dialog.Field("格式", format);
        var level = AppDialog.Choices(["快速（1）", "标准（5）", "高压缩（9）"], 1); dialog.Field("压缩档位", level);
        var secret = new PasswordBox(); dialog.Field("密码（可留空）", secret);
        var confirmation = new PasswordBox(); dialog.Field("再次输入密码", confirmation);
        var headers = new CheckBox { Content = "加密 7z 文件名", IsChecked = true, IsEnabled = false }; dialog.Add(headers);
        void SelectArchiveName()
        {
            int start = Math.Max(destination.Text.LastIndexOf('\\'), destination.Text.LastIndexOf('/')) + 1;
            destination.Select(start, destination.Text.Length - start);
        }
        destination.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(nameof(TextBox.Text)) { Source = destination });
        dialog.Loaded += (_, _) => { destination.Focus(); SelectArchiveName(); };
        format.SelectionChanged += (_, _) => { headers.IsEnabled = format.SelectedIndex == 1; destination.Text = Path.ChangeExtension(destination.Text, format.SelectedIndex == 1 ? ".7z" : ".zip"); SelectArchiveName(); };
        dialog.Note("ZIP 密码支持 1–99 位可打印 ASCII；中文密码请选 7z。创建时先在系统临时位置复制源文件，系统盘与目标盘都需留有足够空间。已有压缩包不会被覆盖。");
        dialog.Validate = () =>
        {
            if (DestinationProblem(destination.Text, "请输入完整的目标文件路径。") is { } problem) return dialog.Error(problem, destination);
            if (File.Exists(destination.Text) || Directory.Exists(destination.Text)) return dialog.Error("目标已存在，请使用新的压缩包名称。", destination);
            if (secret.Password != confirmation.Password)
                return dialog.Error("两次输入的密码不一致。", confirmation);
            if (format.SelectedIndex == 0 && secret.Password.Length > 0 && (secret.Password.Length > 99 || secret.Password.Any(c => c is < ' ' or > '~'))) { return dialog.Error("ZIP 密码需为 1–99 位可打印 ASCII；中文或 emoji 请选 7z。", secret); }
            return true;
        };
        if (dialog.ShowDialog() == true) Enqueue(new() { Operation = "create", Sources = sources, Destination = destination.Text, Format = format.SelectedIndex == 1 ? "7z" : "zip", Level = level.SelectedIndex switch { 0 => 1, 2 => 9, _ => 5 }, Password = secret.Password, EncryptHeaders = headers.IsChecked == true, MaxBytes = preferences.MaxGiB * 1024L * 1024 * 1024, MaxEntries = preferences.MaxEntries });
        secret.Clear(); confirmation.Clear(); return Task.CompletedTask;
    }
    private void Enqueue(ArchiveRequest request, bool start = true)
    {
        var row = new TaskRow { Title = request.Operation == "create" ? "压缩 · " + Path.GetFileName(request.Destination) : (request.Operation == "test" ? "测试 · " : "解压 · ") + Path.GetFileName(request.Archive), Destination = request.Destination, Request = request with { Password = null } }; if (request.Done is { } done && request.ExpectedArchiveStamp != null) { row.DoneStamp = request.ExpectedArchiveStamp; row.Done.UnionWith(done); }
        taskRows.Insert(0, row); queue.Enqueue((request, row)); CancelAllButton.IsEnabled = true; ResponsiveLayout(); if (start) StartQueue();
    }
    private void StartQueue() { if (!busy && queue.Count > 0 && !closing) { busy = true; activeOperation = RunQueue(); } }
    private async Task RunQueue()
    {
        try
        {
            while (queue.Count > 0 && !closing)
            {
                var (request, row) = queue.Dequeue();
                while (!closing)
                {
                    row.Status = "进行中"; TaskState.Text = row.Title; TaskDetail.Text = request.Destination;
                    active = new(); CancelButton.IsEnabled = true; Progress.IsIndeterminate = true; WorkerEvent result;
                    var runCancellation = active;
                    var checkedRows = BeginVerification(request);
                    long lastUpdate = 0;
                    try
                    {
                        result = await WorkerClient.Run(request, update =>
                        {
                            if (update.VerifiedEntryId is int id) checkedRows?.Completed.TryAdd(id, 0);
                            if (update.ArchiveStamp != null || update.CommittedEntryId != null)
                                lock (row.Done)
                                {
                                    if (update.ArchiveStamp != null && update.ArchiveStamp != row.DoneStamp) { row.Done.Clear(); row.DoneStamp = update.ArchiveStamp; }
                                    if (update.CommittedEntryId is int written) row.Done.Add(written);
                                }
                            long now = Environment.TickCount64;
                            if (now - lastUpdate < 120) return;
                            lastUpdate = now;
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (closing || !ReferenceEquals(active, runCancellation)) return;
                                TaskDetail.Text = $"{update.Message}{Environment.NewLine}{Display.Bytes(update.Bytes)}{(update.Completed > 0 ? $" · 已完成 {update.Completed:N0} 个" : "")}{(update.Percent is int shown ? $" · {shown}%" : "")}";
                                if (update.Percent is int percent) { Progress.IsIndeterminate = false; Progress.Value = percent; }
                                else Progress.IsIndeterminate = true;
                                UpdateOpenDetails();
                            });
                        }, active.Token);
                    }
                    catch { result = new() { Code = "worker", Message = "任务进程意外退出，未确认成功。" }; }
                    finally { active.Dispose(); active = null; CancelButton.IsEnabled = false; }
                    if (checkedRows != null)
                    {
                        checkedRows.Result = result;
                        if (result.Success) checkedRows.Completed.Clear();
                        UpdateOpenDetails();
                    }
                    row.Result = result; row.Status = result.Message;
                    if (result.Code == "archive-changed") lock (row.Done) { row.Done.Clear(); row.DoneStamp = null; }
                    TaskState.Text = result.Success ? "任务完成" : result.Code == "cancelled" ? "任务已取消" : "任务未完成";
                    Footer.Text = TaskState.Text + " · " + result.Message + " · 可在任务中查看详情";
                    TaskDetail.Text = result.Message + (result.Success ? "\n" + result.Path : "\n已完成文件会保留，可查看任务详情。");
                    Progress.IsIndeterminate = false; Progress.Value = result.Success ? 100 : 0;
                    if (result.Success && result.Path != null)
                    {
                        string? output = Directory.Exists(result.Path) ? result.Path : Path.GetDirectoryName(result.Path);
                        if (output != null && Directory.Exists(output)) { lastOutput = output; OutputButton.IsEnabled = true; }
                    }
                    if (!closing && !result.Success && result.Code == "password" && request.Operation is "extract" or "test")
                    {
                        string? retry = AskPassword("当前任务需要重试", row.Title + "\n" + result.Message + "\n已完成条目会保留，重试时不再重复写入；其余条目沿用本次冲突策略。");
                        if (retry != null) { lock (row.Done) request = row.Resume(retry); continue; }
                    }
                    request = request with { Password = null }; break;
                }
            }
        }
        finally { busy = false; CancelAllButton.IsEnabled = queue.Count > 0; CancelButton.IsEnabled = false; Progress.IsIndeterminate = false; ResponsiveLayout(); }
    }
    private void CancelAll()
    {
        active?.Cancel();
        while (queue.Count > 0)
        {
            var (_, row) = queue.Dequeue(); row.Status = "已取消（尚未开始）"; row.Result = new() { Code = "cancelled", Message = row.Status };
        }
        CancelAllButton.IsEnabled = false; if (active != null) TaskState.Text = "正在取消…";
    }
    private Task TaskInfo()
    {
        if (loading) { Info("正在读取目录", "请等待读取完成或取消读取后，再查看和重试任务。"); return Task.CompletedTask; }
        if (TaskList.SelectedItem is not TaskRow row) { Info("选择一个任务", "在任务列表中选择任务后，可查看详情、输出目录或重新排队。"); return Task.CompletedTask; }
        var dialog = new AppDialog(this, row.Title, "重试任务", "关闭");
        var result = row.Result; dialog.Note($"状态：{row.Status}\n输出位置：{row.Destination}\n成功条目：{result?.Completed ?? 0:N0}\n跳过条目：{result?.Skipped ?? 0:N0}\n失败或中断条目：{result?.FailedEntry ?? "—"}\n已处理数据：{Display.Bytes(result?.Bytes ?? 0)}\n结果代码：{result?.Code ?? "—"}", false);
        dialog.Note("失败或取消可能保留已完成条目。重试时跳过这些条目，其余条目使用原任务冲突策略。密码需重新输入。");
        dialog.Primary.IsEnabled = result != null && !result.Success;
        if (dialog.ShowDialog() == true)
        {
            string? secret = AskPassword("重试任务", "无密码可留空继续。密码不保存。");
            if (secret != null) { ArchiveRequest retry; lock (row.Done) retry = row.Resume(secret); Enqueue(retry); }
        }
        return Task.CompletedTask;
    }
    private async Task CompactTasks()
    {
        if (taskRows.Count == 0 && !loading && !busy) { Info("任务", "还没有任务。解压、创建或测试压缩包后，可以在这里查看进度、结果和输出位置。"); return; }
        var dialog = new AppDialog(this, "任务", "查看所选任务", "关闭");
        var status = new TextBlock { Text = TaskState.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) }; dialog.Add(status);
        var cancel = new Button { Content = "取消当前任务", Margin = new Thickness(0, 0, 0, 8), IsEnabled = active != null };
        cancel.Click += (_, _) => active?.Cancel(); dialog.Add(cancel);
        var cancelAll = new Button { Content = "取消全部任务", Margin = new Thickness(0, 0, 0, 8), IsEnabled = active != null || queue.Count > 0 };
        cancelAll.Click += (_, _) => CancelAll(); dialog.Add(cancelAll);
        var output = new Button { Content = "打开输出文件夹", Margin = new Thickness(0, 0, 0, 12), IsEnabled = lastOutput.Length > 0 };
        output.Click += (_, _) => OpenFolder(lastOutput); dialog.Add(output);
        var list = new ListBox { ItemsSource = taskRows, ItemTemplate = TaskList.ItemTemplate, MinHeight = 80, MaxHeight = 240 }; dialog.Add(list);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => { status.Text = TaskState.Text + "\n" + TaskDetail.Text; cancel.IsEnabled = active != null; cancelAll.IsEnabled = active != null || queue.Count > 0; output.IsEnabled = lastOutput.Length > 0; };
        dialog.Loaded += (_, _) => timer.Start(); dialog.Closed += (_, _) => timer.Stop();
        dialog.Validate = () => list.SelectedItem != null || dialog.Error("请先选择一个任务。", list);
        if (dialog.ShowDialog() == true) { TaskList.SelectedItem = list.SelectedItem; await TaskInfo(); }
    }
    private void Remember(string path)
    {
        try { preferences = AppStorage.RememberArchive(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.SecurityException)
        { Footer.Text = "文件已打开；最近记录无法保存，请检查设置目录权限。"; }
    }
    private async Task Recent()
    {
        preferences = AppStorage.Load();
        if (!preferences.RememberRecent) { Info("最近记录已关闭", "可在设置中启用最近打开记录。记录仅保存在本机，不包含密码。"); return; }
        var dialog = new AppDialog(this, "最近打开", "打开");
        var list = new ListBox { MinHeight = 100, MaxHeight = 320 };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        foreach (string path in preferences.Recent)
        {
            var name = new TextBlock { Text = Path.GetFileName(path), FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            var directory = new TextBlock { Text = Path.GetDirectoryName(path) ?? "", FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
            directory.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; content.Children.Add(name); content.Children.Add(directory);
            var item = new ListBoxItem { Content = content, Tag = path, ToolTip = path, MinHeight = 60, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            System.Windows.Automation.AutomationProperties.SetName(item, name.Text);
            System.Windows.Automation.AutomationProperties.SetHelpText(item, path);
            list.Items.Add(item);
        }
        dialog.Add(list); dialog.Note("仅记录本机路径，不记录密码。可在设置中清空或关闭。"); dialog.Primary.IsEnabled = false;
        list.SelectionChanged += (_, _) => dialog.Primary.IsEnabled = list.SelectedItem is ListBoxItem;
        list.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is ListBoxItem { Tag: string })
            { e.Handled = true; dialog.DialogResult = true; }
        };
        dialog.Validate = () => list.SelectedItem is ListBoxItem;
        if (dialog.ShowDialog() == true && list.SelectedItem is ListBoxItem { Tag: string pathToOpen }) await OpenArchive(pathToOpen);
    }
    private void ApplyTheme()
    {
        var palette = preferences.Light
            ? new Dictionary<string, string> { ["Canvas"] = "#F5F7F8", ["Rail"] = "#EFF3F3", ["Surface"] = "#FFFFFF", ["Panel"] = "#F0F4F4", ["Input"] = "#FFFFFF", ["Border"] = "#D8E1E4", ["Text"] = "#142E36", ["Muted"] = "#566C75", ["Accent"] = "#80DDC4", ["AccentText"] = "#167762", ["Selection"] = "#DDF3EC", ["Danger"] = "#A83032" }
            : new Dictionary<string, string> { ["Canvas"] = "#101A22", ["Rail"] = "#0C141B", ["Surface"] = "#15222C", ["Panel"] = "#14212B", ["Input"] = "#1B2B37", ["Border"] = "#2B3C49", ["Text"] = "#EFF6F7", ["Muted"] = "#A7BAC4", ["Accent"] = "#74DDC5", ["AccentText"] = "#7FE4CE", ["Selection"] = "#244D50", ["Danger"] = "#FFB0A6" };
        foreach (var pair in palette) Resources[pair.Key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(pair.Value));
        SetResourceReference(BackgroundProperty, "Canvas"); SetResourceReference(ForegroundProperty, "Text");
        WindowAppearance.Apply(this, preferences.Light);
    }
    private async Task Settings()
    {
        var initial = preferences = AppStorage.Load();
        var dialog = new AppDialog(this, "设置与关于", "应用", "关闭", 600);
        dialog.Page("常规");
        var darkTheme = new RadioButton { Content = "深海石墨", GroupName = "Appearance", IsChecked = !preferences.Light, Style = (Style)FindResource("ThemeChoice"), Margin = new Thickness(0, 0, 8, 0) };
        var lightTheme = new RadioButton { Content = "浅色", GroupName = "Appearance", IsChecked = preferences.Light, Style = (Style)FindResource("ThemeChoice") };
        var theme = new WrapPanel(); theme.Children.Add(darkTheme); theme.Children.Add(lightTheme); dialog.Field("外观", theme);
        var reduceMotion = new CheckBox { Content = "减少动态效果", IsChecked = preferences.ReduceMotion };
        dialog.Add(reduceMotion);
        var output = AddFolder(dialog, "默认输出父目录（留空：压缩包所在目录）", preferences.OutputFolder);
        var conflict = AppDialog.Choices(ConflictNames, preferences.Conflict); dialog.Field("默认同名文件策略", conflict);
        dialog.Page("安全与记录");
        var gib = AppDialog.TextInput(preferences.MaxGiB.ToString()); dialog.Field("默认解压体积上限（GiB）", gib);
        var count = AppDialog.TextInput(preferences.MaxEntries.ToString()); dialog.Field("默认条目数量安全上限", count);
        var recent = new CheckBox { Content = "记住最近打开的文件（仅本机路径，不保存密码）", IsChecked = preferences.RememberRecent }; dialog.Add(recent);
        bool clearRecent = false; var clear = new Button { Content = "清空最近记录", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 15) };
        clear.Click += (_, _) => { clearRecent = true; clear.Content = "应用后清空"; }; dialog.Add(clear);
        dialog.Page("系统集成");
        dialog.Note(Program.IsBrowserCandidate ? "浏览候选版 · 系统集成已停用" : "Windows 集成", false);
        IntegrationState state = IntegrationManager.Inspect();
        if (Win11Menu.Supported && !Program.IsBrowserCandidate) AddWin11MenuRow(dialog);
        var menu = new CheckBox { Content = Win11Menu.Supported ? "在“显示更多选项”中添加传统右键菜单" : "添加右键菜单", IsChecked = state.MenuOwned };
        var openWith = new CheckBox { Content = "添加到打开方式与默认应用候选", IsChecked = state.OpenWithOwned };
        dialog.Add(menu); dialog.Add(openWith);
        menu.IsEnabled = openWith.IsEnabled = !Program.IsBrowserCandidate;
        var extPanel = new WrapPanel { Margin = new Thickness(0, 3, 0, 12) }; var extensions = new List<(string Extension, CheckBox Box)>();
        foreach (string extension in IntegrationManager.Extensions)
        {
            var box = new CheckBox { Content = extension, IsChecked = state.Extensions.Contains(extension), Margin = new Thickness(0, 4, 16, 4) }; extensions.Add((extension, box)); extPanel.Children.Add(box);
        }
        extPanel.IsEnabled = !Program.IsBrowserCandidate; dialog.Add(extPanel);
        dialog.Note("GZip、BZ2、XZ、Zstandard 可以是压缩的 TAR，也可以是单个压缩文件。创建格式为 ZIP 和 7z。");
        // Windows lists an application as a default only once it is registered, so this button registers at once.
        // Closing the dialog keeps that registration: the default may already have been chosen in Windows Settings.
        var defaults = new Button { Content = "设为默认压缩软件（立即生效）", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        defaults.Click += (_, _) =>
        {
            defaults.IsEnabled = false;
            defaults.Content = "正在准备…";
            try
            {
                string[] chosen = extensions.Where(x => x.Box.IsChecked == true).Select(x => x.Extension).ToArray();
                if (chosen.Length == 0) { Info("选择文件类型", "请先选择要用启匣打开的格式。"); return; }
                IntegrationManager.Apply(IntegrationManager.Inspect().MenuOwned, true, chosen);
                openWith.IsChecked = true;
                Footer.Text = "已加入打开方式（已生效），请在 Windows 设置中确认默认应用。";
                Process.Start(new ProcessStartInfo(IntegrationManager.DefaultAppsSettingsUri()) { UseShellExecute = true });
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or IOException)
            { Info("无法打开默认应用设置", e.Message); }
            finally { defaults.Content = "设为默认压缩软件（立即生效）"; defaults.IsEnabled = true; }
        };
        defaults.IsEnabled = !Program.IsBrowserCandidate; dialog.Add(defaults);
        dialog.Note("此按钮立即把所选格式加入打开方式，不受“应用”或“关闭”影响。随后在 Windows 设置中选择“启匣 UNFOLVA 公开版”，为 ZIP、7z 等格式确认默认应用。要移除，取消勾选“添加到打开方式与默认应用候选”后点“应用”。");
        dialog.Page("关于");
        dialog.Note($"{Program.AppTitle} {DisplayVersion} · IDEORIN\n本地处理 · 免费 · 无广告 · 无账号\n启匣源码 MIT · 图标 CC0\n第三方许可见安装目录中的 THIRD-PARTY-NOTICES.md。\n设置目录：{AppStorage.Path}");
        if (AppStorage.StorageStatus != null) dialog.Note(AppStorage.StorageStatus);
        dialog.Validate = () =>
        {
            if (output.Text.Length > 0 && DestinationProblem(output.Text, "留空或填写有效的绝对目录路径。") is { } problem) return dialog.Error(problem, output);
            if (!long.TryParse(gib.Text, out long max) || max is < 1 or > 1_000_000 || !int.TryParse(count.Text, out int limit) || limit is < 1 or > 10_000_000) { Info("请检查安全上限", "体积为 1–1000000 GiB，条目数为 1–10000000。"); return false; }
            return true;
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            Footer.Text = "正在保存设置并核对菜单…";
            string[] chosenExtensions = extensions.Where(x => x.Box.IsChecked == true).Select(x => x.Extension).ToArray();
            var actual = IntegrationManager.Inspect();
            if (!Program.IsBrowserCandidate && (menu.IsChecked == true || actual.MenuOwned != (menu.IsChecked == true) || actual.OpenWithOwned != (openWith.IsChecked == true) || openWith.IsChecked == true && !actual.Extensions.Order().SequenceEqual(chosenExtensions.Order())))
                IntegrationManager.Apply(menu.IsChecked == true, openWith.IsChecked == true, chosenExtensions);
            bool light = lightTheme.IsChecked == true, remember = recent.IsChecked == true;
            long maxGiB = long.Parse(gib.Text);
            int maxEntries = int.Parse(count.Text);
            preferences = AppStorage.Update(current =>
            {
                bool keepRecent = remember != initial.RememberRecent ? remember : current.RememberRecent;
                return current with
                {
                    Light = light != initial.Light ? light : current.Light,
                    ReduceMotion = (reduceMotion.IsChecked == true) != initial.ReduceMotion
                        ? reduceMotion.IsChecked == true : current.ReduceMotion,
                    OutputFolder = output.Text != initial.OutputFolder ? output.Text : current.OutputFolder,
                    Conflict = conflict.SelectedIndex != initial.Conflict ? conflict.SelectedIndex : current.Conflict,
                    MaxGiB = maxGiB != initial.MaxGiB ? maxGiB : current.MaxGiB,
                    MaxEntries = maxEntries != initial.MaxEntries ? maxEntries : current.MaxEntries,
                    RememberRecent = keepRecent,
                    Recent = clearRecent || !keepRecent ? [] : current.Recent
                };
            });
            ApplyTheme(); Footer.Text = "设置已保存。默认关联仍由 Windows 设置管理。";
        }
        catch (InvalidOperationException e) { Footer.Text = "设置未保存，请检查 Windows 集成后重试。"; Info("Windows 集成未更改", e.Message); }
        await Task.CompletedTask;
    }
    // Windows 11 top-level menu: state line plus one button. Enabling and removing take effect at once, like the defaults button.
    private void AddWin11MenuRow(AppDialog dialog)
    {
        var status = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var action = new Button { MinWidth = 96, VerticalAlignment = VerticalAlignment.Center };
        void Show()
        {
            var current = Win11Menu.Inspect();
            status.Text = current switch
            {
                Win11MenuState.Enabled => "已启用：右键文件或文件夹即可看到启匣公开版。",
                Win11MenuState.OtherFolder => "已由另一个安装目录启用。请先在那里移除。",
                _ => "未启用。启用时 Windows 会请求一次管理员确认。"
            };
            status.SetResourceReference(TextBlock.ForegroundProperty, current == Win11MenuState.Enabled ? "AccentText" : "Muted");
            action.Content = current == Win11MenuState.Enabled ? "移除" : "启用";
            action.IsEnabled = current != Win11MenuState.OtherFolder;
            System.Windows.Automation.AutomationProperties.SetName(action, (current == Win11MenuState.Enabled ? "移除" : "启用") + " Windows 11 右键菜单");
        }
        action.Click += async (_, _) =>
        {
            bool enabled = Win11Menu.Inspect() == Win11MenuState.Enabled;
            action.IsEnabled = false; action.Content = enabled ? "正在移除…" : "等待确认…";
            int result = await Task.Run(() => enabled ? Win11Menu.Remove() : Win11Menu.Enable());
            Show();
            if (result == 0) Footer.Text = enabled ? "已移除 Windows 11 右键菜单。" : "已启用 Windows 11 右键菜单。";
            else if (result == 1) Footer.Text = "未获得管理员确认，Windows 11 右键菜单保持未启用。";
            else Info(enabled ? "未能移除右键菜单" : "未能启用右键菜单", result == 4 ? "安装目录缺少菜单组件，请重新安装启匣公开版。" : "Windows 没有完成登记，请稍后重试。现有设置未更改。");
        };
        Show();
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(action, Dock.Right); row.Children.Add(action); row.Children.Add(status);
        dialog.Field("Windows 11 右键菜单", row);
    }
    private static void OpenFolder(string path)
    {
        // Full path: a bare name would let CreateProcess pick up an explorer.exe from the working directory.
        string explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (Directory.Exists(path) && File.Exists(explorer))
            Process.Start(new ProcessStartInfo(explorer) { UseShellExecute = false, ArgumentList = { path } });
    }
    internal static async Task<string[]> ReadStartupCommandAsync(string[] commandArgs)
    {
        if (commandArgs.Length == 2 && commandArgs[0] == "--shell-pipe" && Guid.TryParse(commandArgs[1], out var id))
        {
            // Selection paths arrive only through an ephemeral, local pipe. The shell
            // restricts its ACL and verifies this process ID before sending any data.
            using var pipe = new NamedPipeClientStream(".", "Unfolva-Public-Shell-" + id.ToString("D"), PipeDirection.In, PipeOptions.Asynchronous);
            try
            {
                using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
                using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var content = new MemoryStream(); byte[] buffer = new byte[16 * 1024]; int count;
                while ((count = await pipe.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (content.Length + count > 32 * 1024 * 1024) throw new IOException("右键请求大小异常。");
                    content.Write(buffer, 0, count);
                }
                commandArgs = new UnicodeEncoding(false, false, true).GetString(content.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.TrimEnd('\r')).ToArray();
            }
            catch (OperationCanceledException) { throw new ArchiveProblem("shell-timeout", "右键请求已超时。请从资源管理器重新发起操作。"); }
            if (commandArgs.Length == 0 || commandArgs[0] is not ("--open" or "--extract-here" or "--extract-to" or "--create" or "--create-zip")) throw new IOException("右键请求类型无效。");
        }
        else if (commandArgs.FirstOrDefault() is "--shell-request" or "--shell-pipe")
            throw new ArchiveProblem("shell-request", "右键请求版本或标识无效。请使用当前安装的资源管理器菜单。");
        return commandArgs;
    }

    private async Task HandleCommand(string[] commandArgs)
    {
        if (commandArgs.Length == 0) return;
        string mode = commandArgs[0];
        string[] paths = mode.StartsWith("--", StringComparison.Ordinal) ? commandArgs.Skip(1).ToArray() : commandArgs;
        if (paths.Length == 0) return;
        if (mode is "--create" or "--create-zip") await CreateDialog(paths, mode == "--create-zip");
        else if (mode is "--extract-here" or "--extract-to")
        {
            var resolved = VolumeSet.GroupForBatch(paths);
            if (resolved.Length == 1) { if (await OpenArchive(resolved[0])) await ExtractDialog(mode == "--extract-to"); }
            else await BatchDialog(resolved);
        }
        else await HandlePaths(paths);
    }
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closeReady) return;
        if (!busy && !loading) { closing = true; password = null; return; }
        e.Cancel = true;
        if (closing) return;
        closing = true; CancelAll(); password = null; TaskState.Text = "正在停止任务并关闭…"; IsEnabled = false;
        try { await activeOperation; } catch { }
        closeReady = true; Close();
    }
}
