using System.Windows.Input;

namespace RAMChecker.Helpers
{
    // Связывает кнопки WPF с действиями программы и определяет, когда кнопки доступны
    public class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }

        public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

        public void Execute(object? parameter) => execute();

        public static void Refresh() => CommandManager.InvalidateRequerySuggested();
    }
}
