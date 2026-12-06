using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GunlukUygulamasi;

public partial class ThemedDialogWindow : Window
{
    private readonly MessageBoxButton _buttons;
    private readonly MessageBoxResult _dismissResult;

    public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;

    public ThemedDialogWindow(
        string message,
        string caption,
        MessageBoxButton buttons,
        MessageBoxImage image,
        MessageBoxResult defaultResult)
    {
        InitializeComponent();
        _buttons = buttons;
        _dismissResult = GetDismissResult(buttons);
        CaptionText.Text = caption;
        MessageText.Text = message;
        ConfigureIcon(image);
        ConfigureButtons(defaultResult);
        Closing += (_, _) =>
        {
            if (Result == MessageBoxResult.None)
            {
                Result = _dismissResult;
            }
        };
    }

    internal static MessageBoxResult GetDismissResult(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.YesNo => MessageBoxResult.No,
        MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
        _ => MessageBoxResult.OK
    };

    private void ConfigureIcon(MessageBoxImage image)
    {
        var (symbol, backgroundKey, foregroundKey) = image switch
        {
            MessageBoxImage.Warning => ("!", "AccentSoftBrush", "AccentHoverBrush"),
            MessageBoxImage.Error => ("X", "DangerSoftBrush", "DangerHoverBrush"),
            MessageBoxImage.Question => ("?", "AccentSoftBrush", "AccentHoverBrush"),
            MessageBoxImage.Information => ("i", "AccentSoftBrush", "AccentHoverBrush"),
            _ => (string.Empty, string.Empty, string.Empty)
        };

        if (symbol.Length == 0)
        {
            IconContainer.Visibility = Visibility.Collapsed;
            return;
        }

        IconText.Text = symbol;
        IconContainer.SetResourceReference(Border.BackgroundProperty, backgroundKey);
        IconText.SetResourceReference(TextBlock.ForegroundProperty, foregroundKey);
    }

    private void ConfigureButtons(MessageBoxResult defaultResult)
    {
        var options = GetButtonOptions(_buttons);
        var defaultOption = options.Find(option => option.Result == defaultResult) ?? options[0];
        foreach (var option in options)
        {
            var button = new Button
            {
                Content = option.Label,
                MinWidth = 88,
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = option.Result == defaultOption.Result,
                IsCancel = option.Result == _dismissResult,
                Tag = option.Result
            };
            button.SetResourceReference(FrameworkElement.StyleProperty, option.StyleKey);
            button.Click += DialogButton_Click;
            ButtonsPanel.Children.Add(button);
        }
    }

    private void DialogButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MessageBoxResult result })
        {
            return;
        }

        Result = result;
        DialogResult = true;
    }

    private static List<DialogButtonOption> GetButtonOptions(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.OK =>
        [
            new(MessageBoxResult.OK, "Tamam", "PrimaryButtonStyle")
        ],
        MessageBoxButton.OKCancel =>
        [
            new(MessageBoxResult.OK, "Tamam", "PrimaryButtonStyle"),
            new(MessageBoxResult.Cancel, "İptal", "SecondaryButtonStyle")
        ],
        MessageBoxButton.YesNo =>
        [
            new(MessageBoxResult.Yes, "Evet", "PrimaryButtonStyle"),
            new(MessageBoxResult.No, "Hayır", "SecondaryButtonStyle")
        ],
        MessageBoxButton.YesNoCancel =>
        [
            new(MessageBoxResult.Yes, "Evet", "PrimaryButtonStyle"),
            new(MessageBoxResult.No, "Hayır", "SecondaryButtonStyle"),
            new(MessageBoxResult.Cancel, "İptal", "SecondaryButtonStyle")
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(buttons))
    };

    private sealed record DialogButtonOption(MessageBoxResult Result, string Label, string StyleKey);
}
