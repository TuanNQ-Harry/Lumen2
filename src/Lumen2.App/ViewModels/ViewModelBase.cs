using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Lumen2.App.ViewModels;

/// <summary>Base class providing INotifyPropertyChanged notifications for ViewModels.</summary>
public abstract class ViewModelBase : INotifyPropertyChanged
{
    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raises PropertyChanged for the specified property.</summary>
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>Updates a backing field and raises PropertyChanged if the value changed.</summary>
    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

/// <summary>Simple synchronous ICommand implementation for WPF bindings.</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private EventHandler? _canExecuteChanged;

    /// <summary>Creates a parameterless RelayCommand.</summary>
    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = _ => execute();
        _canExecute = canExecute is null ? null : _ => canExecute();
    }

    /// <summary>Creates a parameterized RelayCommand.</summary>
    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = execute;
        _canExecute = canExecute;
    }

    /// <inheritdoc />
    public event EventHandler? CanExecuteChanged
    {
        add
        {
            _canExecuteChanged += value;
            if (_canExecute is not null)
            {
                CommandManager.RequerySuggested += value;
            }
        }
        remove
        {
            _canExecuteChanged -= value;
            if (_canExecute is not null)
            {
                CommandManager.RequerySuggested -= value;
            }
        }
    }

    /// <inheritdoc />
    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    /// <inheritdoc />
    public void Execute(object? parameter) => _execute(parameter);

    /// <summary>Notifies listeners that command availability may have changed.</summary>
    public void RaiseCanExecuteChanged() => _canExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Typed ICommand implementation for strongly typed command parameters.</summary>
public sealed class RelayCommand<T> : ICommand
{
    private readonly Action<T?> _execute;
    private readonly Func<T?, bool>? _canExecute;
    private EventHandler? _canExecuteChanged;

    /// <summary>Creates a strongly typed command.</summary>
    public RelayCommand(Action<T?> execute, Func<T?, bool>? canExecute = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = execute;
        _canExecute = canExecute;
    }

    /// <inheritdoc />
    public event EventHandler? CanExecuteChanged
    {
        add
        {
            _canExecuteChanged += value;
            if (_canExecute is not null)
            {
                CommandManager.RequerySuggested += value;
            }
        }
        remove
        {
            _canExecuteChanged -= value;
            if (_canExecute is not null)
            {
                CommandManager.RequerySuggested -= value;
            }
        }
    }

    /// <inheritdoc />
    public bool CanExecute(object? parameter) =>
        _canExecute is null || _canExecute(ConvertParameter(parameter));

    /// <inheritdoc />
    public void Execute(object? parameter) => _execute(ConvertParameter(parameter));

    /// <summary>Notifies listeners that command availability may have changed.</summary>
    public void RaiseCanExecuteChanged() => _canExecuteChanged?.Invoke(this, EventArgs.Empty);

    private static T? ConvertParameter(object? parameter)
    {
        if (parameter is T typed)
        {
            return typed;
        }

        if (parameter is null)
        {
            return default;
        }

        return (T?)Convert.ChangeType(parameter, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }
}
