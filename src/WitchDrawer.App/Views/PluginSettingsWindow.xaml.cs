using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace WitchDrawer.App.Views;

internal partial class PluginSettingsWindow : Window
{
    internal PluginSettingsWindow(string title, FrameworkElement view)
    {
        InitializeComponent();
        Title = title;

        // Scope the implicit style to simple option lists. Keep the plugin's controls,
        // bindings and Click handlers, and leave custom settings layouts alone.
        if (view is StackPanel { Orientation: Orientation.Vertical } panel &&
            panel.Children.Cast<UIElement>().All(child =>
                child is CheckBox { Content: string, IsThreeState: false, ContentTemplate: null } option &&
                option.ReadLocalValue(StyleProperty) == DependencyProperty.UnsetValue &&
                option.ReadLocalValue(Control.TemplateProperty) == DependencyProperty.UnsetValue))
        {
            SettingsHost.Resources[typeof(CheckBox)] = Resources["OptionSwitch"];
        }

        SettingsHost.Content = view;
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    protected override void OnClosed(EventArgs e)
    {
        SettingsHost.Content = null;
        base.OnClosed(e);
    }
}
