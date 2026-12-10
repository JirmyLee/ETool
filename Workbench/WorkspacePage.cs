using System.Windows;

namespace MyShell.Workbench;

internal interface IWorkspacePage : IAsyncDisposable
{
    string Title { get; }
    FrameworkElement View { get; }
    void Activate();
}
