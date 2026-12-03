using System.Text.Json;
using System.Reflection;
using System.Windows.Threading;
using Ideorin.Archiver.Core;
using System.Windows;
using System.Windows.Controls;
using Ideorin.Archiver.App;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        // Object-level regression only; no window is shown and no preferences are loaded.
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(application.Dispatcher));
        application.MainWindow = new Window();
        application.MainWindow.Resources["ChoiceGroup"] = new Style(typeof(ListBox));
        var results = new List<object>();
        var formats = AppDialog.Choices(["ZIP", "7z"]);
        formats.SelectedIndex = 1;
        var observed = new List<int>();
        formats.SelectionChanged += (_, _) => observed.Add(formats.SelectedIndex);
        formats.SelectedIndex = -1;
        Require(formats.SelectedIndex == 1 && observed.All(i => i == 1), "A deselection must not silently switch an active 7z format to ZIP.");
        results.Add(new { name = "Format remains selected and callbacks observe a valid choice after deselection", passed = true });
        var conflict = AppDialog.Choices(["Rename", "Skip", "Overwrite"], 2);
        conflict.SelectedIndex = -1;
        Require(conflict.SelectedIndex == 2, "The chosen conflict policy must remain selected.");
        results.Add(new { name = "Conflict policy cannot become an unselected implicit fallback", passed = true });
        Require(AppDialog.Choices(["A", "B"], 99).SelectedIndex == 1, "Invalid initial index must produce a visible valid choice.");
        results.Add(new { name = "Out-of-range initial selection is bounded", passed = true });
        bool rejected = false;
        try { AppDialog.Choices([]); } catch (ArgumentException) { rejected = true; }
        Require(rejected, "Empty choices must be rejected.");
        results.Add(new { name = "Empty required choice is rejected", passed = true });
        TestSelectionAcrossViews(results);
        Console.WriteLine(JsonSerializer.Serialize(new { passed = true, scope = "Production control objects without showing a window; does not replace actual GUI acceptance", results }));
        application.Shutdown();
        return 0;
    }

    private static void TestSelectionAcrossViews(List<object> results)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var window = (MainWindow)typeof(MainWindow).GetConstructor(instance, null, [typeof(Preferences)], null)!
            .Invoke([new Preferences()]);
        typeof(MainWindow).GetField("archive", instance)!.SetValue(window, @"E:\Codex\Temp\selection-fixture.zip");
        typeof(MainWindow).GetField("entries", instance)!.SetValue(window, new ArchiveItem[]
        {
            new(0, "alpha.txt", 9, 9, false, false, null, false),
            new(1, "beta.txt", 5, 5, false, false, null, false),
            new(2, "gamma.txt", 7, 7, false, false, null, false)
        });
        var grid = (DataGrid)window.FindName("Files");
        var search = (TextBox)window.FindName("Search");
        var sort = (ComboBox)window.FindName("Sort");
        var footer = (TextBlock)window.FindName("Footer");
        var refresh = typeof(MainWindow).GetMethod("RefreshFiles", instance)!;
        var selectedIds = typeof(MainWindow).GetMethod("SelectedIds", instance)!;
        void Refresh()
        {
            var task = (Task)refresh.Invoke(window, null)!;
            if (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                var dispatcher = window.Dispatcher;
                _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
        }
        int[]? Selection() => (int[]?)selectedIds.Invoke(window, null);
        bool StillSelected() => Selection() is { } ids && ids.SequenceEqual(new[] { 0, 1 });

        Refresh();
        foreach (var row in grid.Items.Cast<FileRow>().Where(row => row.Id is 0 or 1))
            grid.SelectedItems.Add(row);
        Require(StillSelected(), "Both chosen entries must be recorded by archive ID.");
        foreach (int index in new[] { 1, 2, 3, 0 })
        {
            sort.SelectedIndex = index;
            Refresh();
            Require(StillSelected() && grid.SelectedItems.Count == 2, "Sort must preserve the expected selection.");
        }
        search.Text = "beta";
        Refresh();
        Require(StillSelected() && grid.SelectedItems.Count == 1 &&
            footer.Text.Contains("1 项在当前视图之外"), "Search must retain and disclose the hidden item.");
        search.Text = "";
        Refresh();
        Require(StillSelected() && grid.SelectedItems.Count == 2, "Clearing search restores both selected rows.");
        ((Button)window.FindName("ClearSelectionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(Selection() is null && grid.SelectedItems.Count == 0, "Explicit clear removes both visible and remembered choices.");
        results.Add(new { name = "Main window preserves selected archive IDs across sort and search", passed = true });
    }

    private static void Require(bool passed, string message) { if (!passed) throw new Exception(message); }
}
