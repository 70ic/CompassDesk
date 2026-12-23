using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class PluginsZoneViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private string _actionFeedback = string.Empty;

    public BatchObservableCollection<ZoneContribution> Contributions { get; } = new();
    public BatchObservableCollection<PluginRowViewModel> AllPackages { get; } = new();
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
                    ActionFeedback = Loc.F("plugins.msg.actionResult", action.Label, result);
                    Refresh();
                }
                catch (Exception ex)
                {
                    _host.HostLogger.Error(ex, "执行插件动作 {ActionId} 失败", action.ActionId);
                    ActionFeedback = Loc.F("plugins.msg.actionFailed", ex.Message);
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
                    ActionFeedback = Loc.F("plugins.msg.openPathFailed", ex.Message);
                }
            }
        });

        ReloadPluginsCommand = new AsyncRelayCommand(async () =>
        {
            await _host.PluginHost.LoadUserExtensionsAsync();
            Refresh();
            ActionFeedback = Loc.F("plugins.msg.reloaded", AllPackages.Count, Contributions.Count);
        });

        OpenPluginFolderCommand = new RelayCommand(() =>
        {
            try
            {
                Directory.CreateDirectory(_host.PluginDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.PluginDirectory}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _host.HostLogger.Warning(ex, "打开插件目录失败: {Path}", _host.PluginDirectory);
                ActionFeedback = Loc.F("plugins.msg.openPathFailed", ex.Message);
            }
        });

        OpenTutorialCommand = new RelayCommand(() =>
        {
            var tutorialPath = Path.Combine(_host.BaseDirectory, "tutorial.html");
            if (File.Exists(tutorialPath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(tutorialPath) { UseShellExecute = true });
                    ActionFeedback = Loc.F("plugins.msg.docsOpened", tutorialPath);
                }
                catch (Exception ex)
                {
                    _host.HostLogger.Warning(ex, "打开插件文档失败: {Path}", tutorialPath);
                    ActionFeedback = Loc.F("plugins.msg.openPathFailed", ex.Message);
                }
            }
            else
            {
                ActionFeedback = Loc.F("plugins.msg.docsMissing", tutorialPath);
            }
        });

        Refresh();
    }

    public void Refresh()
    {
        Contributions.ReplaceAll(_host.ZoneContributions.GetContributions());
        AllPackages.ReplaceAll(_host.PluginHost.Plugins.Select(p => new PluginRowViewModel(p)));
    }
}
