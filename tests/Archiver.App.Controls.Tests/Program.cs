using System.Text.Json;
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
        Console.WriteLine(JsonSerializer.Serialize(new { passed = true, scope = "Production control objects without showing a window; does not replace actual GUI acceptance", results }));
        application.Shutdown();
        return 0;
    }
    private static void Require(bool passed, string message) { if (!passed) throw new Exception(message); }
}
