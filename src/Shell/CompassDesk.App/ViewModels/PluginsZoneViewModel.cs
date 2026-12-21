using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class PluginsZoneViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private string _actionFeedback = "点击任意插件动作按钮以执行插件能力，或点击「开发教程」查阅完整 API 文档。";

    public ObservableCollection<ZoneContribution> Contributions { get; } = new();
    public ObservableCollection<PluginRuntimeInfo> AllPackages { get; } = new();
    public string ActionFeedback { get => _actionFeedback; set => SetProperty(ref _actionFeedback, value); }

    public AsyncRelayCommand RunActionCommand { get; }
    public RelayCommand OpenTargetPathCommand { get; }
    public AsyncRelayCommand ReloadPluginsCommand { get; }
    public RelayCommand OpenPluginFolderCommand { get; }
    public RelayCommand OpenTutorialCommand { get; }

    public PluginsZoneViewModel(WorkspaceHost host)
    {
        _host = host;

        RunActionCommand = new AsyncRelayCommand(async param =>
        {
            if (param is PluginActionDescriptor action)
            {
                try
                {
                    var result = await action.ExecuteAsync(CancellationToken.None);
                    ActionFeedback = $"[{action.Label}] {result}";
                    Refresh();
                }
                catch (Exception ex)
                {
                    _host.HostLogger.Error(ex, "执行插件动作 {ActionId} 失败", action.ActionId);
                    ActionFeedback = $"执行失败: {ex.Message}（详情已记录至 Serilog 日志）";
                }
            }
        });

        OpenTargetPathCommand = new RelayCommand(param =>
        {
            if (param is PluginCardItem item && !string.IsNullOrWhiteSpace(item.TargetPath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(item.TargetPath) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    ActionFeedback = $"打开路径失败: {ex.Message}";
                }
            }
        });

        ReloadPluginsCommand = new AsyncRelayCommand(async () =>
        {
            await _host.PluginHost.LoadUserExtensionsAsync();
            Refresh();
            ActionFeedback = $"已热重载 Stage 3 用户模块与插件，当前共 {AllPackages.Count} 个 plugins 包 / {Contributions.Count} 个扩展卡片。";
        });

        OpenPluginFolderCommand = new RelayCommand(() =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.PluginDirectory}\"") { UseShellExecute = true });
        });

        OpenTutorialCommand = new RelayCommand(() =>
        {
            var tutorialPath = Path.Combine(_host.BaseDirectory, "tutorial.html");
            if (File.Exists(tutorialPath))
            {
                Process.Start(new ProcessStartInfo(tutorialPath) { UseShellExecute = true });
                ActionFeedback = $"已打开插件开发 API 文档：{tutorialPath}";
            }
            else
            {
                ActionFeedback = $"未找到 tutorial.html：{tutorialPath}";
            }
        });

        Refresh();
    }

    public void Refresh()
    {
        Contributions.Clear();
        foreach (var c in _host.ZoneContributions.GetContributions())
        {
            Contributions.Add(c);
        }

        AllPackages.Clear();
        foreach (var p in _host.PluginHost.Plugins)
        {
            AllPackages.Add(p);
        }
    }
}
