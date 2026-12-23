using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CompassDesk.App.ViewModels;

namespace CompassDesk.App.Views;

public partial class DesktopCardsView : UserControl
{
    private bool _isDraggingOpacity;

    public DesktopCardsView()
    {
        InitializeComponent();
    }

    private void CardRow_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DesktopCardRowViewModel row &&
            DataContext is DesktopCardsViewModel vm)
        {
            vm.SelectCardCommand.Execute(row);
        }
    }

    private void RenameBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is DesktopCardsViewModel vm)
        {
            vm.SaveRenameCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void RenameBox_OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (DataContext is DesktopCardsViewModel vm && vm.SaveRenameCommand.CanExecute(null))
        {
            vm.SaveRenameCommand.Execute(null);
        }
    }

    private void OpacitySlider_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider) return;
        _isDraggingOpacity = true;
        slider.CaptureMouse();
        ApplySliderValueFromPointer(slider, e);
        e.Handled = true;
    }

    private void OpacitySlider_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingOpacity || sender is not Slider slider || e.LeftButton != MouseButtonState.Pressed) return;
        ApplySliderValueFromPointer(slider, e);
        e.Handled = true;
    }

    private void OpacitySlider_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingOpacity || sender is not Slider slider) return;
        ApplySliderValueFromPointer(slider, e);
        _isDraggingOpacity = false;
        if (slider.IsMouseCaptured) slider.ReleaseMouseCapture();
        if (DataContext is DesktopCardsViewModel vm)
        {
            vm.CommitGlassOpacity();
        }
        e.Handled = true;
    }

    private void OpacitySlider_OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_isDraggingOpacity) return;
        _isDraggingOpacity = false;
        if (DataContext is DesktopCardsViewModel vm)
        {
            vm.CommitGlassOpacity();
        }
    }

    private void ApplySliderValueFromPointer(Slider slider, MouseEventArgs e)
    {
        if (slider.ActualWidth <= 0) return;
        const double thumbHalf = 7.0;
        var usableWidth = Math.Max(1.0, slider.ActualWidth - thumbHalf * 2);
        var x = e.GetPosition(slider).X - thumbHalf;
        var ratio = Math.Clamp(x / usableWidth, 0.0, 1.0);
        var val = slider.Minimum + (slider.Maximum - slider.Minimum) * ratio;
        if (DataContext is DesktopCardsViewModel vm)
        {
            vm.PreviewGlassOpacity(val);
        }
    }
}
