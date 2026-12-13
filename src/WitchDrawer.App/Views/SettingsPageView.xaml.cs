using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.App.Views;

public partial class SettingsPageView : UserControl
{
    public SettingsPageView() => InitializeComponent();

    private void OnThemeTransparencyInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox input)
        {
            return;
        }

        var binding = input.GetBindingExpression(TextBox.TextProperty);
        binding?.UpdateSource();
        binding?.UpdateTarget();
        e.Handled = true;
    }

    private void OnThemeTransparencyInputLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox input)
        {
            return;
        }

        var binding = input.GetBindingExpression(TextBox.TextProperty);
        binding?.UpdateSource();
        binding?.UpdateTarget();
    }
}
