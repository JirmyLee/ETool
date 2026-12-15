using System.Windows;

namespace MyShell.Workbench;

internal interface IWorkspacePage : IAsyncDisposable
{
    string Title { get; }
    FrameworkElement View { get; }
    void Activate();
}

internal interface IConnectionWorkspacePage : IWorkspacePage
{
    bool Connected { get; }
    event Action? Changed;
    event Action? Focused;
}
