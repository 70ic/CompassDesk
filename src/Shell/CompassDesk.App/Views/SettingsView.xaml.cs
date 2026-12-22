using System.Windows;
using System.Windows.Controls;

namespace CompassDesk.App.Views;

public partial class SettingsView : UserControl
{
    private readonly (Button Button, FrameworkElement Section)[] _tocEntries;

    public SettingsView()
    {
        InitializeComponent();
        _tocEntries = new (Button, FrameworkElement)[]
        {
            (TocGeneral, SecGeneral),
            (TocAppearance, SecAppearance),
            (TocBehavior, SecBehavior),
            (TocModules, SecModules),
            (TocPlugins, SecPlugins)
        };
    }

    private void TocButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;

        var entry = _tocEntries.FirstOrDefault(t => ReferenceEquals(t.Button, btn));
        if (entry.Section is null) return;

        var transform = entry.Section.TransformToAncestor(SectionsPanel);
        var position = transform.Transform(new Point(0, 0));
        SettingsScroll.ScrollToVerticalOffset(Math.Max(0, position.Y - 4));
        SetActiveToc(btn);
    }

    private void SettingsScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (SettingsScroll.ExtentHeight <= SettingsScroll.ViewportHeight)
        {
            SetActiveToc(TocGeneral);
            return;
        }

        if (SettingsScroll.VerticalOffset >= SettingsScroll.ScrollableHeight - 8)
        {
            SetActiveToc(TocPlugins);
            return;
        }

        var currentOffset = SettingsScroll.VerticalOffset + 32;
        Button active = TocGeneral;

        foreach (var (button, section) in _tocEntries)
        {
            var top = section.TransformToAncestor(SectionsPanel).Transform(new Point(0, 0)).Y;
            if (top <= currentOffset)
            {
                active = button;
            }
        }

        SetActiveToc(active);
    }

    private void SetActiveToc(Button active)
    {
        foreach (var (button, _) in _tocEntries)
        {
            button.Tag = ReferenceEquals(button, active) ? "Active" : null;
        }
    }
}
