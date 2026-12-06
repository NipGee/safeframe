using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace SafeFrame.App.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        // RelayCommand.CanExecute often depends on view-model state (busy, measuring, selection).
        // WPF only re-queries on user input, so state changed by background work (scan finished,
        // capture done) would leave buttons disabled until the mouse moves. Requery is coalesced
        // by WPF, so this is cheap.
        RefreshCommands();
        return true;
    }

    /// <summary>CommandManager is per-thread: always requery on the UI thread.</summary>
    protected static void RefreshCommands()
    {
        var ui = System.Windows.Application.Current?.Dispatcher;
        if (ui is null || ui.CheckAccess()) CommandManager.InvalidateRequerySuggested();
        else ui.BeginInvoke(CommandManager.InvalidateRequerySuggested);
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
}
