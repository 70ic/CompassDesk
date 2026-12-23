using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class DesktopCardRowViewModel : ObservableObject
{
    private bool _isSelected;
    private bool _isVisible;
    private readonly Action<DesktopCardRowViewModel, bool> _onToggleVisible;

    public DesktopCardItem Item { get; }
    public string Id => Item.Id;
    public string Title => Item.Title;
    public DesktopCardKind Kind => Item.Kind;
    public bool IsProvider => Item.IsProviderCard;
    public bool IsNote => !Item.IsProviderCard;
    public string IconGlyph { get; }
    public string? TargetModuleId { get; }
    public string Subtitle { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (SetProperty(ref _isVisible, value))
            {
                _onToggleVisible(this, value);
            }
        }
    }

    public DesktopCardRowViewModel(
        DesktopCardItem item,
        string iconGlyph,
        string? targetModuleId,
        string subtitle,
        Action<DesktopCardRowViewModel, bool> onToggleVisible)
    {
        Item = item;
        IconGlyph = iconGlyph;
        TargetModuleId = targetModuleId;
        Subtitle = subtitle;
        _isVisible = item.IsVisible;
        _onToggleVisible = onToggleVisible;
    }
}

public sealed class DesktopCardsViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private readonly Action<string> _navigateToModule;
    private bool _suppressEditSync;

    private DesktopCardRowViewModel? _selectedCard;
    private string _selectedCardId = string.Empty;
    private string _editTitle = string.Empty;
    private string _editContent = string.Empty;
    private bool _editIsVisible;
    private bool _editIsTopmost;
    private bool _editIsLocked;
    private double _editGlassOpacity = 0.55;
    private string _providerSummary = string.Empty;
    private string _statusMessage = string.Empty;
    private string _summaryText = string.Empty;

    public BatchObservableCollection<DesktopCardRowViewModel> ProviderCards { get; } = new();
    public BatchObservableCollection<DesktopCardRowViewModel> NoteCards { get; } = new();

    public DesktopCardRowViewModel? SelectedCard
    {
        get => _selectedCard;
        set
        {
            if (SetProperty(ref _selectedCard, value))
            {
                _selectedCardId = value?.Id ?? string.Empty;
                UpdateRowSelectionState();
                LoadEditorFromSelected();
            }
        }
    }

    public bool HasSelection => _selectedCard is not null;
    public bool IsSelectedNote => _selectedCard is { IsProvider: false };
    public bool IsSelectedProvider => _selectedCard is { IsProvider: true };
    public bool HasRelatedModule => !string.IsNullOrWhiteSpace(_selectedCard?.TargetModuleId);
    public string SummaryText { get => _summaryText; set => SetProperty(ref _summaryText, value); }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
    public string ProviderSummary { get => _providerSummary; set => SetProperty(ref _providerSummary, value); }
    public string EditOpacityPercentText => $"{(int)Math.Round(_editGlassOpacity * 100)}%";

    public string EditTitle { get => _editTitle; set => SetProperty(ref _editTitle, value); }

    public string EditContent
    {
        get => _editContent;
        set
        {
            if (SetProperty(ref _editContent, value) && !_suppressEditSync && _selectedCard is { IsProvider: false })
            {
                SaveContentFireAndForget(_selectedCard.Id, value);
            }
        }
    }

    public bool EditIsVisible
    {
        get => _editIsVisible;
        set
        {
            if (SetProperty(ref _editIsVisible, value) && !_suppressEditSync && _selectedCard is not null && _host.DesktopCardService is { } svc)
            {
                _ = svc.SetVisibilityAsync(_selectedCard.Id, value);
            }
        }
    }

    public bool EditIsTopmost
    {
        get => _editIsTopmost;
        set
        {
            if (SetProperty(ref _editIsTopmost, value) && !_suppressEditSync && _selectedCard is not null && _host.DesktopCardService is { } svc)
            {
                _ = svc.SetTopmostAsync(_selectedCard.Id, value);
            }
        }
    }

    public bool EditIsLocked
    {
        get => _editIsLocked;
        set
        {
            if (SetProperty(ref _editIsLocked, value) && !_suppressEditSync && _selectedCard is not null && _host.DesktopCardService is { } svc)
            {
                _ = svc.SetLockedAsync(_selectedCard.Id, value);
            }
        }
    }

    public double EditGlassOpacity
    {
        get => _editGlassOpacity;
        set
        {
            var clamped = Math.Clamp(value, 0.05, 1.0);
            if (SetProperty(ref _editGlassOpacity, clamped))
            {
                OnPropertyChanged(nameof(EditOpacityPercentText));
                if (!_suppressEditSync && _selectedCard is not null)
                {
                    _host.EventBus.Publish(new DesktopCardOpacityPreviewEvent(_selectedCard.Id, clamped));
                }
            }
        }
    }

    public void PreviewGlassOpacity(double value)
    {
        var clamped = Math.Round(Math.Clamp(value, 0.05, 1.0), 2);
        if (_editGlassOpacity != clamped)
        {
            _editGlassOpacity = clamped;
            OnPropertyChanged(nameof(EditGlassOpacity));
            OnPropertyChanged(nameof(EditOpacityPercentText));
        }
        if (_selectedCard is not null)
        {
            _selectedCard.Item.GlassOpacity = clamped;
            _host.EventBus.Publish(new DesktopCardOpacityPreviewEvent(_selectedCard.Id, clamped));
        }
    }

    public void CommitGlassOpacity()
    {
        if (_selectedCard is null || _host.DesktopCardService is not { } svc) return;
        var cardId = _selectedCard.Id;
        var opacity = _editGlassOpacity;
        _ = svc.SetGlassOpacityAsync(cardId, opacity)
            .ContinueWith(t => _host.HostLogger.Warning(t.Exception?.GetBaseException(), "保存桌面卡片不透明度失败。"),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    public AsyncRelayCommand AddNoteCardCommand { get; }
    public RelayCommand SelectCardCommand { get; }
    public AsyncRelayCommand SaveRenameCommand { get; }
    public AsyncRelayCommand DeleteCardCommand { get; }
    public AsyncRelayCommand ShowAllCommand { get; }
    public AsyncRelayCommand HideAllCommand { get; }
    public AsyncRelayCommand ResetPositionCommand { get; }
    public RelayCommand OpenRelatedModuleCommand { get; }

    public DesktopCardsViewModel(WorkspaceHost host, Action<string> navigateToModule)
    {
        _host = host;
        _navigateToModule = navigateToModule;

        AddNoteCardCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.DesktopCardService is not { } svc)
            {
                StatusMessage = Loc.T("desktopcards.msg.moduleStopped");
                return;
            }
            var created = await svc.AddNoteCardAsync();
            _selectedCardId = created.Id;
            StatusMessage = Loc.F("desktopcards.msg.created", created.Title);
            Refresh();
        });

        SelectCardCommand = new RelayCommand(param =>
        {
            if (param is DesktopCardRowViewModel row)
            {
                SelectedCard = row;
            }
        });

        SaveRenameCommand = new AsyncRelayCommand(async () =>
        {
            if (_selectedCard is null || _host.DesktopCardService is not { } svc) return;
            var trimmed = (EditTitle ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                StatusMessage = Loc.T("desktopcards.msg.titleRequired");
                EditTitle = _selectedCard.Title;
                return;
            }
            if (string.Equals(trimmed, _selectedCard.Title, StringComparison.Ordinal))
            {
                return;
            }
            await svc.RenameCardAsync(_selectedCard.Id, trimmed);
            StatusMessage = Loc.F("desktopcards.msg.renamed", trimmed);
        });

        DeleteCardCommand = new AsyncRelayCommand(async param =>
        {
            var target = param as DesktopCardRowViewModel ?? _selectedCard;
            if (target is null || target.IsProvider || _host.DesktopCardService is not { } svc) return;
            var deleted = await svc.DeleteCardAsync(target.Id);
            if (deleted)
            {
                StatusMessage = Loc.F("desktopcards.msg.deleted", target.Title);
            }
        });

        ShowAllCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.DesktopCardService is not { } svc) return;
            await svc.SetAllVisibleAsync(true);
            StatusMessage = Loc.T("desktopcards.msg.shownAll");
        });

        HideAllCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.DesktopCardService is not { } svc) return;
            await svc.SetAllVisibleAsync(false);
            StatusMessage = Loc.T("desktopcards.msg.hiddenAll");
        });

        ResetPositionCommand = new AsyncRelayCommand(async () =>
        {
            if (_selectedCard is null || _host.DesktopCardService is not { } svc) return;
            var provider = _selectedCard.IsProvider
                ? _host.DesktopCardService.GetProvider(_selectedCard.Item.ProviderId ?? _selectedCard.Id)
                : null;
            var defaultWidth = provider?.DefaultWidth ?? 300;
            var defaultHeight = provider?.DefaultHeight ?? 220;
            await svc.UpdateBoundsAsync(_selectedCard.Id, null, null, defaultWidth, defaultHeight);
            StatusMessage = Loc.F("desktopcards.msg.positionReset", _selectedCard.Title);
        });

        OpenRelatedModuleCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(_selectedCard?.TargetModuleId))
            {
                _navigateToModule(_selectedCard.TargetModuleId);
            }
        });

        Refresh();
    }

    public void RefreshLanguage() => Refresh();

    public void Refresh()
    {
        if (_host.DesktopCardService is not { } svc)
        {
            ProviderCards.ReplaceAll(Array.Empty<DesktopCardRowViewModel>());
            NoteCards.ReplaceAll(Array.Empty<DesktopCardRowViewModel>());
            SummaryText = Loc.T("desktopcards.msg.moduleStopped");
            SelectedCard = null;
            return;
        }

        var all = svc.GetAll();
        var visible = all.Count(c => c.IsVisible);
        SummaryText = Loc.F("desktopcards.summary", visible, all.Count);

        var providerRows = new List<DesktopCardRowViewModel>();
        var notes = new List<DesktopCardRowViewModel>();

        foreach (var card in all)
        {
            var provider = card.IsProviderCard ? svc.GetProvider(card.ProviderId ?? card.Id) : null;
            var iconGlyph = provider?.IconGlyph ?? "\uE70B";
            var targetModuleId = provider?.TargetModuleId;
            var subtitle = BuildCardSubtitle(card, provider);
            var row = new DesktopCardRowViewModel(card, iconGlyph, targetModuleId, subtitle, OnRowToggleVisible);
            if (card.IsProviderCard) providerRows.Add(row);
            else notes.Add(row);
        }

        ProviderCards.ReplaceAll(providerRows);
        NoteCards.ReplaceAll(notes);

        var nextSelected = providerRows.Concat(notes)
            .FirstOrDefault(r => string.Equals(r.Id, _selectedCardId, StringComparison.OrdinalIgnoreCase))
            ?? providerRows.FirstOrDefault()
            ?? notes.FirstOrDefault();

        _selectedCard = nextSelected;
        _selectedCardId = nextSelected?.Id ?? string.Empty;
        OnPropertyChanged(nameof(SelectedCard));
        UpdateRowSelectionState();
        LoadEditorFromSelected();
    }

    private void OnRowToggleVisible(DesktopCardRowViewModel row, bool isVisible)
    {
        if (_host.DesktopCardService is not { } svc) return;
        _ = svc.SetVisibilityAsync(row.Id, isVisible);
    }

    private void UpdateRowSelectionState()
    {
        foreach (var r in ProviderCards) r.IsSelected = ReferenceEquals(r, _selectedCard);
        foreach (var r in NoteCards) r.IsSelected = ReferenceEquals(r, _selectedCard);
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsSelectedNote));
        OnPropertyChanged(nameof(IsSelectedProvider));
        OnPropertyChanged(nameof(HasRelatedModule));
    }

    private void LoadEditorFromSelected()
    {
        _suppressEditSync = true;
        try
        {
            if (_selectedCard is null)
            {
                EditTitle = string.Empty;
                EditContent = string.Empty;
                EditIsVisible = false;
                EditIsTopmost = false;
                EditIsLocked = false;
                EditGlassOpacity = 0.55;
                ProviderSummary = string.Empty;
                return;
            }

            var item = _selectedCard.Item;
            EditTitle = item.Title;
            EditContent = item.Content;
            EditIsVisible = item.IsVisible;
            EditIsTopmost = item.IsTopmost;
            EditIsLocked = item.IsLocked;
            EditGlassOpacity = item.GlassOpacity;

            var provider = item.IsProviderCard
                ? _host.DesktopCardService?.GetProvider(item.ProviderId ?? item.Id)
                : null;
            ProviderSummary = BuildCardSubtitle(item, provider);
        }
        finally
        {
            _suppressEditSync = false;
        }
    }

    private string BuildCardSubtitle(DesktopCardItem card, DesktopCardProviderRegistration? provider)
    {
        if (card.IsProviderCard)
        {
            if (provider is null)
            {
                return Loc.T("desktopcards.card.moduleStopped");
            }
            try
            {
                return provider.BuildSnapshot().Summary ?? string.Empty;
            }
            catch (Exception ex)
            {
                _host.HostLogger.Warning(ex, "构建桌面卡片提供方摘要失败: {CardId}", card.Id);
                return Loc.T("desktopcards.card.moduleStopped");
            }
        }

        return string.IsNullOrWhiteSpace(card.Content)
            ? Loc.T("desktopcards.preview.noteEmpty")
            : card.Content.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private void SaveContentFireAndForget(string cardId, string content)
    {
        if (_host.DesktopCardService is not { } svc) return;
        _ = svc.UpdateContentAsync(cardId, content)
            .ContinueWith(t => _host.HostLogger.Warning(t.Exception?.GetBaseException(), "保存桌面卡片内容失败。"),
                TaskContinuationOptions.OnlyOnFaulted);
    }
}
