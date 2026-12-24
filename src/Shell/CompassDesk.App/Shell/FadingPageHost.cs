using System.Windows;
using System.Windows.Controls;
using CompassDesk.App.Themes;

namespace CompassDesk.App.Shell;

public sealed class FadingPageHost : ContentControl
{
    public static readonly DependencyProperty PageProperty = DependencyProperty.Register(
        nameof(Page), typeof(object), typeof(FadingPageHost),
        new PropertyMetadata(null, (target, args) => ((FadingPageHost)target).SwitchPage(args.NewValue)));

    public object? Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    private readonly FadeTransition _fade;

    public FadingPageHost()
    {
        _fade = new FadeTransition(this);
        Unloaded += (_, _) =>
        {
            _fade.Stop();
            Opacity = 1;
            IsHitTestVisible = true;
        };
    }

    private async void SwitchPage(object? next)
    {
        if (!IsLoaded || !IsVisible || Content is null)
        {
            _fade.Stop();
            Opacity = 1;
        }
        else if (!ReferenceEquals(Content, next))
        {
            // 连续切换时只创建最后选中的页面，不缓存旧视图。
            IsHitTestVisible = false;
            if (!await _fade.HideAsync(65) || !ReferenceEquals(next, Page)) return;
        }

        Content = next;
        IsHitTestVisible = true;
        _fade.Show(120);
    }
}
