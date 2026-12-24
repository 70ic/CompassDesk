using System.Windows;
using System.Windows.Media.Animation;

namespace CompassDesk.App.Themes;

/// <summary>反向切换时从当前透明度接着播放，旧的完成回调不能再关闭窗口。</summary>
internal sealed class FadeTransition(UIElement target)
{
    private TaskCompletionSource<bool>? _pending;
    public bool IsHiding { get; private set; }

    public void Show(int milliseconds = 160) => _ = AnimateAsync(true, milliseconds);
    public Task<bool> HideAsync(int milliseconds = 120) => AnimateAsync(false, milliseconds);

    public void Stop()
    {
        IsHiding = false;
        var pending = _pending;
        if (pending is null) return;
        _pending = null;
        target.BeginAnimation(UIElement.OpacityProperty, null);
        pending.TrySetResult(false);
    }

    private Task<bool> AnimateAsync(bool show, int milliseconds)
    {
        var hiding = !show;
        if (_pending is not null && IsHiding == hiding) return _pending.Task;

        var from = target.Opacity;
        var to = show ? 1d : 0d;
        Stop();
        IsHiding = hiding;
        target.Opacity = to;
        if (!SystemParameters.ClientAreaAnimation || !target.IsVisible ||
            target is Window { WindowState: WindowState.Minimized } || Math.Abs(from - to) < 0.001)
            return Task.FromResult(true);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = completion;
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            DecelerationRatio = show ? 0.85 : 0.4,
            FillBehavior = FillBehavior.Stop
        };
        animation.Completed += (_, _) =>
        {
            if (_pending != completion) return;
            _pending = null;
            target.BeginAnimation(UIElement.OpacityProperty, null);
            completion.TrySetResult(true);
        };
        target.BeginAnimation(UIElement.OpacityProperty, animation);
        return completion.Task;
    }
}
