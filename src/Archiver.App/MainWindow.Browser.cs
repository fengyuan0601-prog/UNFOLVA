// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Ideorin.Archiver.Core;

namespace Ideorin.Archiver.App;

public sealed partial class MainWindow
{
    private sealed record ViewportAnchor((string? Folder, int Id) Key, double Y);
    private sealed record BrowsePosition(string Folder, string Query, int Sort, double Offset,
        (string? Folder, int Id)? Row, ViewportAnchor? Anchor = null);
    private ArchiveCatalog catalog = new([]);
    private readonly Dictionary<string, BrowsePosition> folderPositions = new(StringComparer.Ordinal);
    private BrowsePosition? returnFromOverview;
    private bool changingView;
    private bool switchingOverview;
    private CancellationTokenSource? listing;
    private FileRow? expanded;
    private double beforeDetailOffset;

    private sealed class VerificationRun(ArchiveRequest request)
    {
        public ArchiveRequest Request { get; } = request;
        public ConcurrentDictionary<int, byte> Completed { get; } = new();
        public HashSet<int>? Selected { get; } = request.Selected?.ToHashSet();
        public WorkerEvent? Result { get; set; }
    }

    private VerificationRun? verification;

    private ScrollViewer? FileScroll => Files.Template?.FindName("DG_ScrollViewer", Files) as ScrollViewer
        ?? FindVisual<ScrollViewer>(Files);

    private BrowsePosition CurrentPosition()
    {
        var row = Files.CurrentItem as FileRow;
        return new(folder, Search.Text, Sort.SelectedIndex, expanded == null ? FileScroll?.VerticalOffset ?? 0 : beforeDetailOffset,
            row == null ? null : SelectionKey(row), expanded == null ? GetViewportAnchor() : null);
    }

    private ViewportAnchor? GetViewportAnchor()
    {
        if (FindVisual<DataGridRowsPresenter>(Files) is not { } presenter) return null;
        double header = FindVisual<DataGridColumnHeadersPresenter>(Files)?.ActualHeight ?? 0;
        ViewportAnchor? first = null;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(presenter); i++)
        {
            if (VisualTreeHelper.GetChild(presenter, i) is not DataGridRow { Item: FileRow row } container) continue;
            double y = container.TranslatePoint(new Point(), Files).Y;
            if (y + container.ActualHeight <= header || y >= Files.ActualHeight || first != null && first.Y <= y) continue;
            first = new(SelectionKey(row), y);
        }
        return first;
    }
    private void ResetBrowser(ArchiveCatalog next, bool preserveView)
    {
        catalog = next;
        verification = null;
        folderPositions.Clear();
        returnFromOverview = null;
        CloseDetails(false);
        FileScroll?.ScrollToTop();
        if (!preserveView) ApplyPosition(new("", "", Sort.SelectedIndex, 0, null));
        UpdateOverview();
    }

    private void ApplyPosition(BrowsePosition place)
    {
        changingView = true;
        try
        {
            searchTimer.Stop();
            folder = place.Folder;
            Search.Text = place.Query;
            Sort.SelectedIndex = place.Sort;
        }
        finally { changingView = false; }
    }

    private async Task NavigateFolder(string target)
    {
        if (loading || archive.Length == 0) return;
        if (returnFromOverview == null) folderPositions[folder] = CurrentPosition();
        returnFromOverview = null;
        ClearSelections();
        CloseDetails(false);
        var next = folderPositions.GetValueOrDefault(target) ?? new(target, "", Sort.SelectedIndex, 0, null);
        ApplyPosition(next);
        UpdateOverview();
        await RefreshFiles(next, true);
    }

    private async Task ToggleOverview()
    {
        if (loading || switchingOverview || archive.Length == 0) return;
        switchingOverview = true;
        OverviewButton.IsEnabled = false;
        try
        {
            var restore = returnFromOverview;
            if (restore == null)
            {
                returnFromOverview = CurrentPosition();
                ApplyPosition(new("", "", Sort.SelectedIndex, 0, null));
            }
            else
            {
                returnFromOverview = null;
                ApplyPosition(restore);
            }
            CloseDetails(false);
            UpdateOverview();
            await RefreshFiles(restore, restore != null);
        }
        finally
        {
            switchingOverview = false;
            UpdateOverview();
        }
    }
    private void UpdateOverview()
    {
        OverviewButton.IsEnabled = archive.Length > 0 && !loading && !switchingOverview;
        OverviewButton.Content = returnFromOverview == null ? "包内总览" : "返回原位";
        OverviewSummary.Visibility = returnFromOverview == null ? Visibility.Collapsed : Visibility.Visible;
        if (returnFromOverview == null) return;
        var root = catalog.Root;
        string size = Display.Bytes(root.Bytes);
        OverviewCounts.Text = $"{catalog.DirectoryCount:N0} 个目录 · {root.FileCount:N0} 个文件 · {size}{(root.UnknownSizes > 0 ? " 已知大小" : "")}";
    }

    private async Task RefreshFiles(BrowsePosition? restore = null, bool focusRow = false)
    {
        if (Files == null || closing || changingView) return;
        listing?.Cancel();
        using var cancellation = new CancellationTokenSource();
        listing = cancellation;
        string query = Search.Text.Trim(), currentFolder = folder;
        int sort = Sort.SelectedIndex;
        var index = catalog;
        FileRow[] rows;
        try { rows = await Task.Run(() => index.Read(currentFolder, query, sort, cancellation.Token)); }
        catch (OperationCanceledException) { return; }
        finally { if (ReferenceEquals(listing, cancellation)) listing = null; }
        if (cancellation.IsCancellationRequested || closing) return;
        CloseDetails(false);
        FileRow? focus = null, anchor = null;
        restoringRows = true;
        try
        {
            Files.ItemsSource = rows;
            if (selectedRows.Count != 0 || restore?.Row != null || restore?.Anchor != null)
            {
                foreach (var row in rows)
                {
                    var key = SelectionKey(row);
                    if (restore?.Row == key) focus = row;
                    if (restore?.Anchor?.Key == key) anchor = row;
                    if (!selectedRows.ContainsKey(key)) continue;
                    Files.SelectedItems.Add(row);
                    selectedRows[key] = row;
                }
            }
        }
        finally { restoringRows = false; }
        EmptyPanel.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Files.HeadersVisibility = archive.Length == 0 ? DataGridHeadersVisibility.None : DataGridHeadersVisibility.Column;
        EmptyText.Text = archive.Length == 0 ? "把压缩包拖到这里" : query.Length > 0 ? "没有找到匹配的文件" : "这个目录是空的";
        EmptyHint.Text = archive.Length == 0 ? "ZIP · 7z · RAR · GZip · TAR 系列" : query.Length > 0 ? "试试其他名称，或清空搜索后查看全部文件。" : "可以返回上层，查看压缩包中的其他内容。";
        EmptyOpenButton.Visibility = archive.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        string place = folder.Length == 0 ? "根目录" : folder;
        PathText.Text = query.Length > 0 ? $"{place} · 全包搜索" : place;
        PathText.ToolTip = PathText.Text;
        UpButton.IsEnabled = folder.Length > 0;
        UpdateFooter();
        if (restore == null)
        {
            FileScroll?.ScrollToTop();
            return;
        }

        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (!ReferenceEquals(Files.ItemsSource, rows) || closing) return;
        if (focusRow && focus != null) Files.CurrentCell = new(focus, NameColumn);

        // Recycled rows initially reuse the old view's extent. Realize an
        // anchor in the new view before restoring a pixel offset against it.
        if (anchor != null || focus != null) Files.ScrollIntoView(anchor ?? focus!);
        Files.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (!ReferenceEquals(Files.ItemsSource, rows) || closing || FileScroll is not { } scroll) return;
        double offset = restore.Offset;
        if (anchor != null && Files.ItemContainerGenerator.ContainerFromItem(anchor) is DataGridRow anchorContainer)
            offset = scroll.VerticalOffset + anchorContainer.TranslatePoint(new Point(), Files).Y - restore.Anchor!.Y;
        scroll.ScrollToVerticalOffset(Math.Max(0, offset));
        Files.UpdateLayout();
        if (focusRow && focus != null &&
            Files.ItemContainerGenerator.ContainerFromItem(focus) is DataGridRow container &&
            FindVisual<DataGridCell>(container) is { } cell &&
            container.TranslatePoint(new Point(), Files).Y < Files.ActualHeight &&
            container.TranslatePoint(new Point(0, container.ActualHeight), Files).Y > 0)
        {
            cell.Focus();
            scroll.ScrollToVerticalOffset(Math.Max(0, offset));
        }
    }
    private void DetailsButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FileRow row }) ToggleDetails(row);
        e.Handled = true;
    }

    private void ToggleDetails(FileRow row)
    {
        if (ReferenceEquals(expanded, row)) { CloseDetails(true); return; }
        CloseDetails(false);
        beforeDetailOffset = FileScroll?.VerticalOffset ?? 0;
        expanded = row;
        UpdateOpenDetails();
        row.Expanded = true;
        if (Files.ItemContainerGenerator.ContainerFromItem(row) is DataGridRow container) ApplyDetailsVisibility(container);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => RevealDetails(row)));
    }

    private void CloseDetails(bool restoreFocus)
    {
        if (expanded is not { } row) return;
        expanded = null;
        if (Files.ItemContainerGenerator.ContainerFromItem(row) is DataGridRow realized &&
            FindVisual<DataGridDetailsPresenter>(realized) is { } panel)
            panel.BeginAnimation(OpacityProperty, null);
        row.Expanded = false;
        if (Files.ItemContainerGenerator.ContainerFromItem(row) is DataGridRow container) ApplyDetailsVisibility(container);
        if (!restoreFocus) return;
        double offset = beforeDetailOffset;
        FocusFileRow(row);
        FileScroll?.ScrollToVerticalOffset(offset);
    }

    private void FocusFileRow(FileRow row)
    {
        Files.CurrentCell = new(row, NameColumn);
        if (Files.ItemContainerGenerator.ContainerFromItem(row) is DataGridRow container &&
            FindVisual<DataGridCell>(container) is { } cell)
            cell.Focus();
        else Files.Focus();
    }

    // The DataGrid owns the default details policy. Set the container value
    // explicitly and reapply it whenever a virtualized row is recycled.
    private void ApplyDetailsVisibility(DataGridRow container) =>
        container.DetailsVisibility = expanded != null && ReferenceEquals(container.Item, expanded)
            ? Visibility.Visible : Visibility.Collapsed;

    private void RevealDetails(FileRow row)
    {
        if (!ReferenceEquals(expanded, row) ||
            Files.ItemContainerGenerator.ContainerFromItem(row) is not DataGridRow container ||
            FindVisual<DataGridDetailsPresenter>(container) is not { IsVisible: true } panel)
            return;

        // A recycled row can still own a clock from its previous expansion.
        panel.BeginAnimation(OpacityProperty, null);
        if (!preferences.ReduceMotion && SystemParameters.ClientAreaAnimation && SystemParameters.UIEffects && !SystemParameters.HighContrast)
        {
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)) { FillBehavior = FillBehavior.Stop };
            panel.BeginAnimation(OpacityProperty, fade);
        }
        panel.BringIntoView();
    }
    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindVisual<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void UpdateOpenDetails()
    {
        if (expanded is not { } row) return;
        if (row.Folder) { row.SetCheck("目录项无独立校验"); return; }
        if (row.Link) { row.SetCheck("链接条目不校验"); return; }
        var test = verification;
        if (test == null || test.Selected != null && !test.Selected.Contains(row.Id))
        {
            row.SetCheck("未校验");
            return;
        }
        var result = test.Result;
        if (result?.Success == true || test.Completed.ContainsKey(row.Id)) row.SetCheck("校验通过");
        else if (result == null) row.SetCheck("校验中");
        else if (result.Code == "cancelled") row.SetCheck("校验已取消");
        else if (result.Code == "archive-changed") row.SetCheck("压缩包已变更 · 请重新打开", true);
        else if (result.FailedEntryId == row.Id)
            row.SetCheck(result.Code == "integrity" ? $"校验失败 · {result.Message}" : $"无法校验 · {result.Message}", true);
        else if (result.FailedEntryId == null) row.SetCheck($"校验未完成 · {result.Message}", true);
        else row.SetCheck("未校验 · 本次任务在其他条目中断");
    }

    private VerificationRun? BeginVerification(ArchiveRequest request)
    {
        if (request.Operation != "test" || archiveStamp == null || request.ExpectedArchiveStamp != archiveStamp ||
            !string.Equals(request.Archive, archive, StringComparison.OrdinalIgnoreCase) || request.CodePage != LoadedCodePage)
            return null;
        verification = new(request);
        UpdateOpenDetails();
        return verification;
    }
}
