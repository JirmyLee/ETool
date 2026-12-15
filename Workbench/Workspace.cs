using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyShell.Workbench;

internal sealed record TabHeader(string Title, bool? Connected);
internal enum SplitLayout { Single, SideBySide, Stacked }

internal sealed class Workspace
{
    private sealed record Pane(Border Frame, TabControl Tabs, Grid Body, FrameworkElement Empty)
    {
        public IWorkspacePage? Selected => (Tabs.SelectedItem as TabItem)?.Tag as IWorkspacePage;
    }

    private readonly Grid surface;
    private readonly Pane primary;
    private readonly Pane secondary;
    private readonly Brush line;
    private readonly Brush accent;
    private readonly Func<IWorkspacePage, ContextMenu> createTabMenu;
    private readonly Dictionary<IWorkspacePage, TabItem> tabs = new();
    private readonly GridSplitter splitter;
    private Pane active;
    private bool updating;
    private TabItem? dragTab;
    private Point dragStart;
    private bool dragging;

    public Workspace(Grid surface, Border firstFrame, TabControl firstTabs, Grid firstBody, FrameworkElement firstEmpty,
        Border secondFrame, TabControl secondTabs, Grid secondBody, FrameworkElement secondEmpty,
        GridSplitter splitter, Brush line, Brush accent, Func<IWorkspacePage, ContextMenu> createTabMenu)
    {
        this.surface = surface;
        primary = new Pane(firstFrame, firstTabs, firstBody, firstEmpty);
        secondary = new Pane(secondFrame, secondTabs, secondBody, secondEmpty);
        active = primary;
        this.splitter = splitter;
        this.line = line;
        this.accent = accent;
        this.createTabMenu = createTabMenu;
        ConfigurePane(primary);
        ConfigurePane(secondary);
        UpdatePanes();
    }

    public IWorkspacePage? Current => active.Selected;
    public IEnumerable<IWorkspacePage> Pages => tabs.Keys;
    public SplitLayout Layout { get; private set; }
    public event Action? Changed;

    private void ConfigurePane(Pane pane)
    {
        pane.Tabs.SelectionChanged += (_, args) =>
        {
            if (updating || args.Source != pane.Tabs) return;
            active = pane;
            UpdatePanes(focus: true);
        };
    }

    private Pane? Destination(IWorkspacePage page, MouseEventArgs args)
    {
        if (Layout == SplitLayout.Single || !tabs.ContainsKey(page)) return null;
        var pane = Owner(page) == primary ? secondary : primary;
        var point = args.GetPosition(pane.Frame);
        return pane.Frame.IsVisible && new Rect(pane.Frame.RenderSize).Contains(point) ? pane : null;
    }

    private Pane Owner(IWorkspacePage page) => secondary.Tabs.Items.Contains(tabs[page]) ? secondary : primary;

    public void Add(IWorkspacePage page, bool otherPane = false)
    {
        var tab = new TabItem { Header = new TabHeader(page.Title, null), Tag = page, ContextMenu = createTabMenu(page) };
        tab.PreviewMouseLeftButtonDown += (_, args) =>
        {
            if (Layout == SplitLayout.Single || IsButton(args.OriginalSource as DependencyObject)) return;
            if (!tab.CaptureMouse()) return;
            dragTab = tab;
            dragStart = args.GetPosition(surface);
            dragging = false;
            active = Owner(page);
            active.Tabs.SelectedItem = tab;
            UpdatePanes();
            args.Handled = true;
        };
        tab.PreviewMouseMove += (_, args) =>
        {
            if (dragTab != tab || args.LeftButton != MouseButtonState.Pressed) return;
            var offset = args.GetPosition(surface) - dragStart;
            if (!dragging && Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            dragging = true;
            var destination = Destination(page, args);
            primary.Frame.BorderBrush = destination == primary ? accent : PaneBrush(primary);
            secondary.Frame.BorderBrush = destination == secondary ? accent : PaneBrush(secondary);
        };
        tab.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (dragTab != tab) return;
            var destination = dragging ? Destination(page, args) : null;
            tab.ReleaseMouseCapture();
            if (destination is not null) Move(page, destination, collapseSource: true);
            else UpdatePanes(focus: true);
            args.Handled = true;
        };
        tab.LostMouseCapture += (_, _) =>
        {
            if (dragTab != tab) return;
            dragTab = null;
            dragging = false;
            primary.Frame.BorderBrush = PaneBrush(primary);
            secondary.Frame.BorderBrush = PaneBrush(secondary);
        };
        tabs.Add(page, tab);

        if (Layout == SplitLayout.Single)
            active = primary;
        else if (otherPane || secondary.Tabs.Items.Count == 0 && primary.Tabs.Items.Count > 0)
            active = secondary;
        Attach(page, active);
        UpdatePanes(focus: true);
    }

    private static bool IsButton(DependencyObject? element)
    {
        while (element is Visual)
        {
            if (element is Button) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }

    private void Attach(IWorkspacePage page, Pane pane)
    {
        updating = true;
        try
        {
            var tab = tabs[page];
            pane.Body.Children.Add(page.View);
            pane.Tabs.Items.Add(tab);
            pane.Tabs.SelectedItem = tab;
        }
        finally { updating = false; }
    }

    private void Move(IWorkspacePage page, Pane destination, bool collapseSource = false)
    {
        var source = Owner(page);
        Transfer(page, source, destination);
        active = destination;
        if (collapseSource && source.Tabs.Items.Count == 0)
            SetLayout(SplitLayout.Single);
        else
            UpdatePanes(focus: true);
    }

    private void Transfer(IWorkspacePage page, Pane source, Pane destination)
    {
        var tab = tabs[page];
        updating = true;
        try
        {
            source.Tabs.Items.Remove(tab);
            source.Body.Children.Remove(page.View);
            if (source.Selected is null && source.Tabs.Items.Count > 0) source.Tabs.SelectedIndex = 0;
        }
        finally { updating = false; }
        Attach(page, destination);
    }

    public void ShowInOtherPane(IWorkspacePage page)
    {
        if (!tabs.ContainsKey(page)) return;
        if (Layout == SplitLayout.Single)
        {
            Layout = SplitLayout.SideBySide;
            Arrange();
        }
        Move(page, Owner(page) == primary ? secondary : primary);
    }

    public void SetConnectionState(IWorkspacePage page, bool connected)
    {
        if (tabs.TryGetValue(page, out var tab) && tab.Header is TabHeader header && header.Connected != connected)
            tab.Header = header with { Connected = connected };
    }

    public void SetLayout(SplitLayout layout)
    {
        if (Layout == layout) return;
        var current = Current;
        var previous = Layout;
        Layout = layout;
        Arrange();
        if (layout == SplitLayout.Single)
        {
            foreach (var page in secondary.Tabs.Items.Cast<TabItem>().Select(tab => (IWorkspacePage)tab.Tag).ToArray())
                Transfer(page, secondary, primary);
            active = primary;
            if (current is not null) primary.Tabs.SelectedItem = tabs[current];
        }
        else if (previous == SplitLayout.Single)
        {
            var companion = primary.Tabs.Items.Cast<TabItem>().Select(tab => (IWorkspacePage)tab.Tag)
                .FirstOrDefault(page => !ReferenceEquals(page, current));
            if (companion is not null) Transfer(companion, primary, secondary);
            active = primary;
        }
        UpdatePanes(focus: true);
    }

    public void SelectFromView(IWorkspacePage page)
    {
        if (!tabs.ContainsKey(page)) return;
        var pane = Owner(page);
        if (ReferenceEquals(pane.Selected, page) && pane != active)
        {
            active = pane;
            UpdatePanes();
        }
    }

    private void Arrange()
    {
        surface.RowDefinitions.Clear();
        surface.ColumnDefinitions.Clear();
        Grid.SetColumn(secondary.Frame, Layout == SplitLayout.SideBySide ? 2 : 0);
        Grid.SetRow(secondary.Frame, Layout == SplitLayout.Stacked ? 2 : 0);
        Grid.SetColumn(splitter, Layout == SplitLayout.SideBySide ? 1 : 0);
        Grid.SetRow(splitter, Layout == SplitLayout.Stacked ? 1 : 0);
        if (Layout == SplitLayout.SideBySide)
        {
            surface.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 160 });
            surface.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
            surface.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 160 });
            splitter.ResizeDirection = GridResizeDirection.Columns;
        }
        else if (Layout == SplitLayout.Stacked)
        {
            surface.RowDefinitions.Add(new RowDefinition { MinHeight = 100 });
            surface.RowDefinitions.Add(new RowDefinition { Height = new GridLength(7) });
            surface.RowDefinitions.Add(new RowDefinition { MinHeight = 100 });
            splitter.ResizeDirection = GridResizeDirection.Rows;
        }
    }

    private Brush PaneBrush(Pane pane) => pane == active && pane.Selected is not null ? accent : line;

    private void UpdatePanes(bool focus = false)
    {
        var split = Layout != SplitLayout.Single;
        splitter.Visibility = secondary.Frame.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        foreach (var pane in new[] { primary, secondary })
        {
            pane.Frame.BorderBrush = PaneBrush(pane);
            pane.Empty.Visibility = pane.Selected is null ? Visibility.Visible : Visibility.Collapsed;
            foreach (TabItem item in pane.Tabs.Items)
            {
                var page = (IWorkspacePage)item.Tag;
                page.View.Visibility = ReferenceEquals(page, pane.Selected) ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        if (focus) Current?.Activate();
        Changed?.Invoke();
    }

    public async Task CloseAsync(IWorkspacePage page)
    {
        if (!tabs.TryGetValue(page, out var tab)) return;
        var pane = Owner(page);
        tabs.Remove(page);
        updating = true;
        try
        {
            pane.Tabs.Items.Remove(tab);
            page.View.Visibility = Visibility.Collapsed;
            if (pane.Selected is null && pane.Tabs.Items.Count > 0) pane.Tabs.SelectedIndex = 0;
        }
        finally { updating = false; }
        if (active.Selected is null)
            active = Layout != SplitLayout.Single && primary.Selected is null && secondary.Selected is not null
                ? secondary : primary;
        if (Layout != SplitLayout.Single && pane.Tabs.Items.Count == 0)
            SetLayout(SplitLayout.Single);
        else
            UpdatePanes();
        try { await page.DisposeAsync(); }
        finally { pane.Body.Children.Remove(page.View); }
    }
}
