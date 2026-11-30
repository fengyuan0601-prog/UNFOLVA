// SPDX-License-Identifier: MIT
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
using System.Windows.Input;

namespace Ideorin.Archiver.App;

public sealed class AppDialog : Window
{
    private static long nextFocusOrder;
    private readonly long focusOrder = System.Threading.Interlocked.Increment(ref nextFocusOrder);
    private readonly StackPanel root = new();
    private readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 14) };
    private TabControl? pages;
    public StackPanel Body { get; private set; }
    public Button Primary { get; }
    public Func<bool>? Validate { get; set; }

    public AppDialog(Window owner, string title, string accept = "确定", string cancel = "取消", double width = 560)
    {
        Body = root;
        Owner = owner; Title = title; Width = Math.Min(width, SystemParameters.WorkArea.Width - 32); SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 48); WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize; ShowInTaskbar = false; MinWidth = Math.Min(400, Width);
        Resources = owner.Resources; Icon = owner.Icon;
        SetResourceReference(BackgroundProperty, "Canvas"); SetResourceReference(ForegroundProperty, "Text");
        FontFamily = owner.FontFamily; FontSize = 13; UseLayoutRounding = true; SnapsToDevicePixels = true;
        SourceInitialized += (_, _) => WindowAppearance.Apply(this, WindowAppearance.IsLight(owner));
        Loaded += (_, _) => WindowAppearance.KeepDialogVisible(this);
        SizeChanged += (_, _) => WindowAppearance.KeepDialogVisible(this);
        // Restoring the owner from the taskbar or an accessibility client must
        // return keyboard input to its modal dialog and the last focused field.
        // Detach the owner event when closed so finished dialogs are not retained.
        IInputElement? lastFocus = null;
        bool restoringFocus = false;
        PreviewGotKeyboardFocus += (_, e) => lastFocus = e.NewFocus;
        bool IsFrontDialog() => owner.OwnedWindows.OfType<AppDialog>().Where(window => window.IsVisible)
            .OrderByDescending(window => window.focusOrder).FirstOrDefault() == this;
        void RestoreModalFocus(object? sender, EventArgs e)
        {
            if (!IsVisible || IsActive || restoringFocus || !IsFrontDialog()) return;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (!IsVisible || !owner.IsActive || restoringFocus || !IsFrontDialog() || !WindowAppearance.CanActivateDialog(this)) return;
                restoringFocus = true;
                try
                {
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                    if (lastFocus is DependencyObject element && Window.GetWindow(element) == this)
                        Keyboard.Focus(lastFocus);
                }
                finally { restoringFocus = false; }
            }));
        }
        owner.Activated += RestoreModalFocus;
        Closed += (_, _) => owner.Activated -= RestoreModalFocus;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; } };
        var grid = new Grid();
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var heading = new DockPanel { Margin = new Thickness(28, 25, 28, 22) };
        if (owner.Icon != null) heading.Children.Add(new Image { Source = owner.Icon, Width = 25, Height = 25, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
        heading.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        grid.Children.Add(heading);
        var scroll = new ScrollViewer { Content = root, Margin = new Thickness(28, 0, 28, 15), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = Math.Max(150, MaxHeight - 185) };
        Grid.SetRow(scroll, 1); grid.Children.Add(scroll);
        var footer = new Border { Padding = new Thickness(28, 18, 28, 20), BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BackgroundProperty, "Panel"); footer.SetResourceReference(Border.BorderBrushProperty, "Border");
        var footerBody = new StackPanel();
        error.SetResourceReference(TextBlock.ForegroundProperty, "Danger"); footerBody.Children.Add(error);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (cancel.Length > 0)
        {
            var close = new Button { Content = cancel, IsCancel = true, MinWidth = 88, Margin = new Thickness(0, 0, 10, 0), Style = (Style)FindResource("Quiet") };
            close.Click += (_, _) => DialogResult = false; actions.Children.Add(close);
        }
        Primary = new Button { Content = accept, IsDefault = true, MinWidth = 104, Style = (Style)FindResource("Primary") };
        Primary.Click += (_, _) => { error.Visibility = Visibility.Collapsed; if (Validate?.Invoke() != false) DialogResult = true; };
        actions.Children.Add(Primary); footerBody.Children.Add(actions); footer.Child = footerBody;
        Grid.SetRow(footer, 2); grid.Children.Add(footer); Content = grid;
    }

    public void Page(string title)
    {
        if (pages == null) { pages = new TabControl(); root.Children.Add(pages); }
        Body = new StackPanel();
        var page = new TabItem { Header = title, Content = Body };
        AutomationProperties.SetName(page, title); pages.Items.Add(page);
        if (pages.Items.Count == 1) pages.SelectedIndex = 0;
    }
    public bool Error(string message, Control? focus = null)
    {
        error.Text = message; error.Visibility = Visibility.Visible; focus?.Focus(); return false;
    }
    public void Add(UIElement child) => Body.Children.Add(child);
    public void Note(string text, bool muted = true)
    {
        var note = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 16), FontSize = 12, LineHeight = 20 };
        if (muted) note.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); Add(note);
    }
    public void Field(string label, FrameworkElement element)
    {
        Add(new TextBlock { Text = label, Margin = new Thickness(0, 3, 0, 8), FontWeight = FontWeights.SemiBold, FontSize = 12 });
        AutomationProperties.SetName(element, label); element.Margin = new Thickness(0, 0, 0, 18); Add(element);
    }
    public new static TextBox TextInput(string text = "") => new() { Text = text, MinWidth = 180 };
    public static ListBox Choices(string[] choices, int selected = 0)
    {
        if (choices.Length == 0) throw new ArgumentException("At least one choice is required.", nameof(choices));
        int last = Math.Clamp(selected, 0, choices.Length - 1);
        var field = new ListBox { ItemsSource = choices, SelectedIndex = last, HorizontalAlignment = HorizontalAlignment.Stretch, Style = (Style)Application.Current.MainWindow.FindResource("ChoiceGroup") };
        field.SelectionChanged += (_, _) => { if (field.SelectedIndex < 0) field.SelectedIndex = last; else last = field.SelectedIndex; };
        return field;
    }
}
