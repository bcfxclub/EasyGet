using System.Windows.Input;

namespace EasyGet.Controls;

internal static class UiCommands
{
    internal static bool TryExecute(ICommand? command, object? parameter = null)
    {
        if (command?.CanExecute(parameter) != true)
            return false;
        command.Execute(parameter);
        return true;
    }
}
