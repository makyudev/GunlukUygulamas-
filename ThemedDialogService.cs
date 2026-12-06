using System.Windows;

namespace GunlukUygulamasi;

public static class ThemedDialogService
{
    private static ThemedDialogWindow? _activeDialog;

    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string caption,
        MessageBoxButton buttons,
        MessageBoxImage image,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var application = Application.Current;
        if (application is null ||
            application.Dispatcher.HasShutdownStarted ||
            application.Dispatcher.HasShutdownFinished)
        {
            return ThemedDialogWindow.GetDismissResult(buttons);
        }

        if (!application.Dispatcher.CheckAccess())
        {
            return application.Dispatcher.Invoke(() =>
                Show(owner, message, caption, buttons, image, defaultResult));
        }

        if (_activeDialog is not null)
        {
            return ThemedDialogWindow.GetDismissResult(buttons);
        }

        var dialog = new ThemedDialogWindow(message, caption, buttons, image, defaultResult);
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        _activeDialog = dialog;
        try
        {
            dialog.ShowDialog();
            return dialog.Result;
        }
        finally
        {
            if (ReferenceEquals(_activeDialog, dialog))
            {
                _activeDialog = null;
            }
        }
    }
}
