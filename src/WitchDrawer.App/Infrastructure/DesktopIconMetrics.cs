using System.ComponentModel;
using System.Windows;
using WitchDrawer.App.ViewModels;

namespace WitchDrawer.App.Infrastructure;

/// <summary>Publish the box-wide measurements once per list. Realized icon
/// containers share these resources, including after recycling and preset changes.</summary>
public static class DesktopIconMetrics
{
    // Only the list observes the box. Recycled containers inherit these two flags
    // and can use property triggers without looking up their ancestor for each row.
    public static readonly DependencyProperty IsPixelStyleProperty = DependencyProperty.RegisterAttached(
        "IsPixelStyle", typeof(bool), typeof(DesktopIconMetrics),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetIsPixelStyle(DependencyObject element) => (bool)element.GetValue(IsPixelStyleProperty);
    public static void SetIsPixelStyle(DependencyObject element, bool value) => element.SetValue(IsPixelStyleProperty, value);

    public static readonly DependencyProperty CanHoverProperty = DependencyProperty.RegisterAttached(
        "CanHover", typeof(bool), typeof(DesktopIconMetrics),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetCanHover(DependencyObject element) => (bool)element.GetValue(CanHoverProperty);
    public static void SetCanHover(DependencyObject element, bool value) => element.SetValue(CanHoverProperty, value);

    public static readonly DependencyProperty LayoutProperty = DependencyProperty.RegisterAttached(
        "Layout", typeof(DesktopBoxLayoutSettings), typeof(DesktopIconMetrics),
        new PropertyMetadata(null, OnLayoutChanged));

    public static DesktopBoxLayoutSettings? GetLayout(FrameworkElement element) =>
        (DesktopBoxLayoutSettings?)element.GetValue(LayoutProperty);

    public static void SetLayout(FrameworkElement element, DesktopBoxLayoutSettings? value) =>
        element.SetValue(LayoutProperty, value);

    private static void OnLayoutChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var resources = ((FrameworkElement)sender).Resources.MergedDictionaries;
        if (resources.OfType<Metrics>().FirstOrDefault() is { } old)
        {
            old.Detach();
            resources.Remove(old);
        }
        if (args.NewValue is DesktopBoxLayoutSettings layout)
            resources.Add(new Metrics(layout));
    }

    private sealed class Metrics : ResourceDictionary
    {
        private readonly DesktopBoxLayoutSettings _layout;

        internal Metrics(DesktopBoxLayoutSettings layout)
        {
            _layout = layout;
            Update();
            PropertyChangedEventManager.AddHandler(layout, Changed, string.Empty);
        }

        internal void Detach() => PropertyChangedEventManager.RemoveHandler(_layout, Changed, string.Empty);

        private void Changed(object? sender, PropertyChangedEventArgs args) => Update();

        private void Update()
        {
            Set("Grid.ItemSlotWidth", _layout.ItemSlotWidth);
            Set("Grid.ItemSlotHeight", _layout.ItemSlotHeight);
            Set("Grid.ItemPadding", _layout.ItemPadding);
            Set("Grid.ItemMargin", _layout.ItemMargin);
            Set("Grid.ItemCornerRadius", _layout.ItemCornerRadius);
            Set("Grid.IconFrameSize", _layout.IconFrameSize);
            Set("Grid.IconCornerRadius", _layout.IconCornerRadius);
            Set("Grid.IconSize", _layout.IconSize);
            Set("Grid.FallbackIconFontSize", _layout.FallbackIconFontSize);
            Set("Grid.IconTextMaxHeight", _layout.IconTextMaxHeight);
            Set("Grid.IconTextWrapping", _layout.IconTextWrapping);
            Set("Grid.IconFontSize", _layout.IconFontSize);
            Set("Grid.FileNameVisibility", _layout.IsFileNameVisible ? Visibility.Visible : Visibility.Collapsed);
        }

        private void Set(string key, object value)
        {
            if (!Equals(this[key], value)) this[key] = value;
        }
    }
}
