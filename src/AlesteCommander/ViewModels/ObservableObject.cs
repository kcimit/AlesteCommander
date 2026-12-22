using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace AlesteCommander.ViewModels;

/// <summary>Base of the view models: tells the window which property has changed.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Returns false when the value is the old one.</summary>
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(name);
        return true;
    }
}

/// <summary>Something a button or key can start. Does nothing while it is not available.</summary>
public sealed class RelayCommand(Func<Task> run, Func<bool>? isAvailable = null) : ICommand
{
    public RelayCommand(Action run, Func<bool>? isAvailable = null) : this(() => { run(); return Task.CompletedTask; }, isAvailable) { }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter = null) => isAvailable?.Invoke() != false;

    /// <remarks>Nobody waits for it, so an exception goes to the handler of the program instead of getting lost.</remarks>
    public async void Execute(object? parameter = null)
    {
        if (CanExecute()) await run();
    }

    /// <summary>Call this when the answer of CanExecute may have changed.</summary>
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
