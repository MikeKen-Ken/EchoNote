using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Flora.App.ViewModels;

/// Base observable ViewModel for thin-shell workspaces and inspector panels.
/// Provides safe Task execution helpers so UI callbacks avoid `async void`.
public abstract class WorkspaceViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    protected void Raise([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// Runs an async UI operation safely without `async void`, swallowing cancellation and logging unexpected failures.
    public static async Task SafeRunAsync(Func<Task> action, Action<Exception>? onError = null)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Debug($"ui-vm: {ex.GetType().Name} (0x{ex.HResult:X8})");
            onError?.Invoke(ex);
        }
    }
}
