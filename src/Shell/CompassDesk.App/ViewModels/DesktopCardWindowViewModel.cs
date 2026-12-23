using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class DesktopCardActionItemVm
{
    public string Label { get; }
    public bool IsPrimary { get; }
    public AsyncRelayCommand ExecuteCommand { get; }

    public DesktopCardActionItemVm(DesktopCardRowAction action, Action<Exception> onError)
    {
        Label = action.Label;
        IsPrimary = action.IsPrimary;
        ExecuteCommand = new AsyncRelayCommand(async () =>
        {
            if (action.ExecuteAsync is null) return;
            try
            {
                await action.ExecuteAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                onError(ex);
            }
        });
    }
}

public sealed class DesktopCardRowItemVm
{
    public string Title { get; }
    public string Subtitle { get; }
    public IReadOnlyList<DesktopCardActionItemVm> Actions { get; }

    public DesktopCardRowItemVm(DesktopCardRow row, Action<Exception> onError)
    {
        Title = row.Title;
        Subtitle = row.Subtitle;
        Actions = row.Actions.Select(a => new DesktopCardActionItemVm(a, onError)).ToList();
    }
}

public sealed class DesktopCardWindowViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private readonly Action<string> _openModule;
    private bool _suppressPersist;

    private string _title = string.Empty;
    private DesktopCardKind _kind;
    private string? _providerId;
    private bool _isCustomTitle;
    private string _iconGlyph = "\uE70B";
    private string? _targetModuleId;
    private string _noteContent = string.Empty;
    private string _emptyText = string.Empty;
    private string? _footerLinkText;
    private bool _isTopmost;
    private bool _isLocked;
    private double _glassOpacity = 0.55;
    private bool _isSourceModuleAvailable = true;

    public string CardId { get; }
    public string? ProviderId => _providerId;
    public string IconGlyph { get => _iconGlyph; private set => SetProperty(ref _iconGlyph, value); }
    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public DesktopCardKind Kind
    {
        get => _kind;
        private set
        {
            if (SetProperty(ref _kind, value))
            {
                OnPropertyChanged(nameof(IsNote));
                OnPropertyChanged(nameof(IsProvider));
            }
        }
    }
    public bool IsNote => _kind == DesktopCardKind.Note && string.IsNullOrWhiteSpace(_providerId);
    public bool IsProvider => !IsNote;
    public double GlassOpacity { get => _glassOpacity; private set => SetProperty(ref _glassOpacity, value); }
    public bool IsSourceModuleAvailable { get => _isSourceModuleAvailable; private set => SetProperty(ref _isSourceModuleAvailable, value); }
    public string EmptyText { get => _emptyText; private set => SetProperty(ref _emptyText, value); }
    public string? FooterLinkText
    {
        get => _footerLinkText;
        private set
        {
            if (SetProperty(ref _footerLinkText, value))
            {
                OnPropertyChanged(nameof(HasFooterLink));
            }
        }
    }
    public bool HasFooterLink => !string.IsNullOrWhiteSpace(_footerLinkText) && !string.IsNullOrWhiteSpace(_targetModuleId);
    public string LockGlyph => _isLocked ? "\uE72E" : "\uE785";
    public string LockTooltip => Loc.T(_isLocked ? "desktopcards.card.unlockTip" : "desktopcards.card.lockTip");

    public string NoteContent
    {
        get => _noteContent;
        set
        {
            if (SetProperty(ref _noteContent, value) && !_suppressPersist && IsNote)
            {
                SaveNoteContent();
            }
        }
    }

    public bool IsTopmost
    {
        get => _isTopmost;
        set
        {
            if (SetProperty(ref _isTopmost, value) && !_suppressPersist && _host.DesktopCardService is { } svc)
            {
                _ = svc.SetTopmostAsync(CardId, value);
            }
        }
    }

    public bool IsLocked
    {
        get => _isLocked;
        set
        {
            if (SetProperty(ref _isLocked, value))
            {
                OnPropertyChanged(nameof(LockGlyph));
                OnPropertyChanged(nameof(LockTooltip));
                if (!_suppressPersist && _host.DesktopCardService is { } svc)
                {
                    _ = svc.SetLockedAsync(CardId, value);
                }
            }
        }
    }

    public BatchObservableCollection<DesktopCardRowItemVm> ProviderRows { get; } = new();

    public RelayCommand ToggleLockCommand { get; }
    public AsyncRelayCommand HideCardCommand { get; }
    public RelayCommand OpenSourceModuleCommand { get; }

    public DesktopCardWindowViewModel(WorkspaceHost host, DesktopCardItem initial, Action<string> openModule)
    {
        _host = host;
        _openModule = openModule;
        CardId = initial.Id;

        ToggleLockCommand = new RelayCommand(() => IsLocked = !IsLocked);
        HideCardCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.DesktopCardService is { } svc)
            {
                await svc.SetVisibilityAsync(CardId, false);
            }
        });
        OpenSourceModuleCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(_targetModuleId))
            {
                _openModule(_targetModuleId);
            }
        });

        ApplyModel(initial);
        RefreshDynamicContent();
    }

    public void ApplyModel(DesktopCardItem item)
    {
        _suppressPersist = true;
        try
        {
            _providerId = item.ProviderId;
            _isCustomTitle = item.IsCustomTitle;
            Kind = item.Kind;
            OnPropertyChanged(nameof(IsNote));
            OnPropertyChanged(nameof(IsProvider));
            Title = item.Title;
            GlassOpacity = item.GlassOpacity;
            IsTopmost = item.IsTopmost;
            IsLocked = item.IsLocked;
            if (IsNote && !string.Equals(_noteContent, item.Content, StringComparison.Ordinal))
            {
                _noteContent = item.Content;
                OnPropertyChanged(nameof(NoteContent));
            }
        }
        finally
        {
            _suppressPersist = false;
        }
    }

    public void SaveNoteContent()
    {
        if (!IsNote || _host.DesktopCardService is not { } svc) return;
        var current = _noteContent;
        _ = svc.UpdateContentAsync(CardId, current)
            .ContinueWith(t => _host.HostLogger.Warning(t.Exception?.GetBaseException(), "保存桌面卡片内容失败。"),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    public void SaveBounds(double left, double top, double width, double height)
    {
        if (_host.DesktopCardService is not { } svc) return;
        _ = svc.UpdateBoundsAsync(CardId, left, top, width, height)
            .ContinueWith(t => _host.HostLogger.Warning(t.Exception?.GetBaseException(), "保存桌面卡片位置失败。"),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    public void RefreshDynamicContent()
    {
        if (IsNote)
        {
            IconGlyph = "\uE70B";
            _targetModuleId = null;
            IsSourceModuleAvailable = true;
            EmptyText = string.Empty;
            FooterLinkText = null;
            OnPropertyChanged(nameof(HasFooterLink));
            return;
        }

        var provider = _host.DesktopCardService?.GetProvider(_providerId ?? CardId);
        if (provider is null)
        {
            IsSourceModuleAvailable = false;
            ProviderRows.ReplaceAll(Array.Empty<DesktopCardRowItemVm>());
            EmptyText = string.Empty;
            FooterLinkText = null;
            OnPropertyChanged(nameof(HasFooterLink));
            return;
        }

        IconGlyph = string.IsNullOrWhiteSpace(provider.IconGlyph) ? "\uE80A" : provider.IconGlyph;
        _targetModuleId = provider.TargetModuleId;

        if (!_isCustomTitle)
        {
            try
            {
                var nextTitle = provider.GetTitle();
                if (!string.IsNullOrWhiteSpace(nextTitle))
                {
                    Title = nextTitle.Trim();
                }
            }
            catch (Exception ex)
            {
                _host.HostLogger.Warning(ex, "读取桌面卡片标题失败: {CardId}", CardId);
            }
        }

        try
        {
            var snapshot = provider.BuildSnapshot();
            IsSourceModuleAvailable = true;
            EmptyText = snapshot.EmptyText ?? string.Empty;
            FooterLinkText = snapshot.FooterLinkText;
            OnPropertyChanged(nameof(HasFooterLink));

            var rows = snapshot.Rows.Select(r => new DesktopCardRowItemVm(r, ex =>
                _host.HostLogger.Warning(ex, "执行桌面卡片动作失败: {CardId}", CardId))).ToList();
            ProviderRows.ReplaceAll(rows);
        }
        catch (Exception ex)
        {
            _host.HostLogger.Warning(ex, "构建桌面卡片快照失败: {CardId}", CardId);
            IsSourceModuleAvailable = false;
            ProviderRows.ReplaceAll(Array.Empty<DesktopCardRowItemVm>());
            FooterLinkText = null;
            OnPropertyChanged(nameof(HasFooterLink));
        }
    }

    public void RefreshLanguage()
    {
        OnPropertyChanged(nameof(LockTooltip));
        RefreshDynamicContent();
    }
}
