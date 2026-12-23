using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using Serilog;

namespace CompassDesk.Module.DesktopCards;

public sealed class DesktopCardService : IDesktopCardService, IDisposable
{
    public const double MinWidth = 220;
    public const double MaxWidth = 1200;
    public const double MinHeight = 150;
    public const double MaxHeight = 900;
    public const double MinGlassOpacity = 0.05;
    public const double MaxGlassOpacity = 1.0;
    public const double DefaultGlassOpacity = 0.55;

    private static readonly HashSet<string> LegacyDefaultTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "日常提醒", "Reminders", "常用路标", "Waypoints"
    };

    private readonly string _storagePath;
    private readonly IEventBus _eventBus;
    private readonly ILogger _logger;
    private readonly ILocalizationService? _localization;
    private readonly IDesktopCardRegistry _providerRegistry;
    private readonly IDisposable _providersSub;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private List<DesktopCardItem> _cards = new();
    private int _disposed;

    public bool HasVisibleCards
    {
        get
        {
            lock (_lock)
            {
                return _cards.Any(c => c.IsVisible && IsCardActiveLocked(c));
            }
        }
    }

    public DesktopCardService(
        string dataDirectory,
        IEventBus eventBus,
        ILogger logger,
        ILocalizationService? localization = null,
        IDesktopCardRegistry? providerRegistry = null)
    {
        Directory.CreateDirectory(dataDirectory);
        _storagePath = Path.Combine(dataDirectory, "desktop-cards.json");
        _eventBus = eventBus;
        _logger = logger;
        _localization = localization;
        _providerRegistry = providerRegistry ?? new LocalProviderRegistry(eventBus);
        _providersSub = _eventBus.Subscribe<DesktopCardProvidersChangedEvent>(OnProvidersChanged);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            var loaded = await JsonFileStore.LoadAsync<List<DesktopCardItem>>(_storagePath, ct).ConfigureAwait(false);
            if (loaded is null)
            {
                var initial = CreateInitialCards();
                lock (_lock)
                {
                    _cards = initial;
                    SyncRegisteredProvidersLocked();
                }
                await SaveAsync(ct).ConfigureAwait(false);
                _logger.Information("已初始化 {Count} 张默认桌面卡片（当前已挂载 {Active} 张）。",
                    initial.Count, GetAll().Count);
                return;
            }

            var needsSave = false;
            var removed = loaded.RemoveAll(c => c is null || string.IsNullOrWhiteSpace(c.Id));
            if (removed > 0) needsSave = true;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deduped = new List<DesktopCardItem>(loaded.Count);
            foreach (var card in loaded)
            {
                if (!seen.Add(card.Id))
                {
                    needsSave = true;
                    continue;
                }
                if (MigrateLegacyCard(card)) needsSave = true;
                if (SanitizeCard(card)) needsSave = true;
                deduped.Add(card);
            }

            lock (_lock)
            {
                _cards = deduped;
                if (SyncRegisteredProvidersLocked())
                {
                    needsSave = true;
                }
            }

            if (needsSave)
            {
                await SaveAsync(ct).ConfigureAwait(false);
            }

            var active = GetAll();
            _logger.Information("已加载 {Count} 张桌面卡片（显示中 {Visible} 张）。",
                active.Count, active.Count(c => c.IsVisible));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Error(ex, "读取桌面卡片数据失败: {Path}，将回退至默认卡片。", _storagePath);
            var fallback = CreateInitialCards();
            lock (_lock)
            {
                _cards = fallback;
                SyncRegisteredProvidersLocked();
            }
        }
    }

    public IReadOnlyList<DesktopCardProviderRegistration> GetRegisteredProviders() =>
        _providerRegistry.GetProviders();

    public DesktopCardProviderRegistration? GetProvider(string cardId) =>
        _providerRegistry.GetProvider(cardId);

    public void RegisterProvider(DesktopCardProviderRegistration registration) =>
        _providerRegistry.RegisterProvider(registration);

    public void UnregisterProvider(string cardId) =>
        _providerRegistry.UnregisterProvider(cardId);

    public void NotifyProviderUpdated(string cardId) =>
        _providerRegistry.NotifyProviderUpdated(cardId);

    public IReadOnlyList<DesktopCardItem> GetAll()
    {
        var providers = _providerRegistry.GetProviders();
        var providerMap = providers.ToDictionary(p => p.CardId, StringComparer.OrdinalIgnoreCase);
        bool addedNew;
        List<DesktopCardItem> result;

        lock (_lock)
        {
            addedNew = SyncRegisteredProvidersLocked(providers);
            result = _cards
                .Where(c => !c.IsProviderCard || providerMap.ContainsKey(c.ProviderId ?? c.Id))
                .Select(c =>
                {
                    var clone = c.Clone();
                    if (clone.IsProviderCard &&
                        providerMap.TryGetValue(clone.ProviderId ?? clone.Id, out var reg) &&
                        !clone.IsCustomTitle)
                    {
                        clone.Title = ResolveProviderTitle(reg, clone.Title);
                    }
                    return clone;
                })
                .OrderByDescending(c => c.IsProviderCard)
                .ThenBy(c => c.IsProviderCard && providerMap.TryGetValue(c.ProviderId ?? c.Id, out var p) ? p.DisplayOrder : int.MaxValue)
                .ThenBy(c => c.Order)
                .ThenBy(c => c.CreatedAt)
                .ToList();
        }

        if (addedNew)
        {
            SaveFireAndForget();
        }

        return result;
    }

    public DesktopCardItem? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return GetAll().FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<DesktopCardItem> AddNoteCardAsync(string? title = null, string? content = null, CancellationToken ct = default)
    {
        DesktopCardItem created;
        lock (_lock)
        {
            var resolvedTitle = string.IsNullOrWhiteSpace(title)
                ? GenerateNextNoteTitleLocked()
                : title.Trim();
            var nextOrder = _cards.Count == 0 ? 0 : _cards.Max(c => c.Order) + 1;
            var now = DateTimeOffset.Now;
            created = new DesktopCardItem
            {
                Id = $"card.note.{Guid.NewGuid():N}",
                Title = resolvedTitle,
                Kind = DesktopCardKind.Note,
                IsCustomTitle = true,
                Content = content ?? string.Empty,
                IsVisible = true,
                IsTopmost = false,
                IsLocked = false,
                Left = null,
                Top = null,
                Width = 300,
                Height = 220,
                GlassOpacity = DefaultGlassOpacity,
                Order = nextOrder,
                CreatedAt = now,
                UpdatedAt = now
            };
            _cards.Add(created);
        }

        await SaveAsync(ct).ConfigureAwait(false);
        _logger.Information("新增桌面卡片: {Title} ({Id})", created.Title, created.Id);
        _eventBus.Publish(new DesktopCardsChangedEvent(created.Id));
        return created.Clone();
    }

    public async Task<bool> UpdateCardAsync(DesktopCardItem card, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (string.IsNullOrWhiteSpace(card.Id)) return false;

        var clone = card.Clone();
        SanitizeCard(clone);
        clone.UpdatedAt = DateTimeOffset.Now;

        bool updated = false;
        lock (_lock)
        {
            var idx = _cards.FindIndex(c => string.Equals(c.Id, clone.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                clone.Kind = _cards[idx].Kind;
                clone.ProviderId = _cards[idx].ProviderId;
                clone.Id = _cards[idx].Id;
                _cards[idx] = clone;
                updated = true;
            }
        }

        if (updated)
        {
            await SaveAsync(ct).ConfigureAwait(false);
            _eventBus.Publish(new DesktopCardsChangedEvent(clone.Id));
        }
        return updated;
    }

    public async Task<bool> RenameCardAsync(string id, string newTitle, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newTitle))
        {
            throw new ArgumentException("卡片名称不能为空。", nameof(newTitle));
        }

        var trimmed = newTitle.Trim();
        return await MutateCardAsync(id, card =>
        {
            card.Title = trimmed;
            card.IsCustomTitle = true;
        }, ct).ConfigureAwait(false);
    }

    public Task<bool> UpdateContentAsync(string id, string content, CancellationToken ct = default) =>
        MutateCardAsync(id, card => card.Content = content ?? string.Empty, ct);

    public Task<bool> SetVisibilityAsync(string id, bool isVisible, CancellationToken ct = default) =>
        MutateCardAsync(id, card => card.IsVisible = isVisible, ct);

    public Task<bool> SetTopmostAsync(string id, bool isTopmost, CancellationToken ct = default) =>
        MutateCardAsync(id, card => card.IsTopmost = isTopmost, ct);

    public Task<bool> SetLockedAsync(string id, bool isLocked, CancellationToken ct = default) =>
        MutateCardAsync(id, card => card.IsLocked = isLocked, ct);

    public Task<bool> SetGlassOpacityAsync(string id, double opacity, CancellationToken ct = default)
    {
        var clamped = double.IsFinite(opacity) ? Math.Clamp(opacity, MinGlassOpacity, MaxGlassOpacity) : DefaultGlassOpacity;
        return MutateCardAsync(id, card => card.GlassOpacity = clamped, ct);
    }

    public Task<bool> UpdateBoundsAsync(string id, double? left, double? top, double width, double height, CancellationToken ct = default)
    {
        double? safeLeft = left.HasValue && double.IsFinite(left.Value) ? left.Value : null;
        double? safeTop = top.HasValue && double.IsFinite(top.Value) ? top.Value : null;
        var safeWidth = double.IsFinite(width) ? Math.Clamp(width, MinWidth, MaxWidth) : 300;
        var safeHeight = double.IsFinite(height) ? Math.Clamp(height, MinHeight, MaxHeight) : 240;

        return MutateCardAsync(id, card =>
        {
            card.Left = safeLeft;
            card.Top = safeTop;
            card.Width = safeWidth;
            card.Height = safeHeight;
        }, ct);
    }

    public async Task<bool> SetAllVisibleAsync(bool isVisible, CancellationToken ct = default)
    {
        var changed = false;
        var now = DateTimeOffset.Now;
        lock (_lock)
        {
            foreach (var card in _cards)
            {
                if (!IsCardActiveLocked(card)) continue;
                if (card.IsVisible != isVisible)
                {
                    card.IsVisible = isVisible;
                    card.UpdatedAt = now;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            await SaveAsync(ct).ConfigureAwait(false);
            _logger.Information("批量切换桌面卡片显示状态: IsVisible={IsVisible}", isVisible);
            _eventBus.Publish(new DesktopCardsChangedEvent());
        }

        return changed;
    }

    public async Task<bool> DeleteCardAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        string? removedTitle = null;
        lock (_lock)
        {
            var idx = _cards.FindIndex(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;
            if (_cards[idx].IsProviderCard) return false;
            removedTitle = _cards[idx].Title;
            _cards.RemoveAt(idx);
        }

        await SaveAsync(ct).ConfigureAwait(false);
        _logger.Information("删除桌面卡片: {Title} ({Id})", removedTitle, id);
        _eventBus.Publish(new DesktopCardsChangedEvent(id));
        return true;
    }

    private void OnProvidersChanged(DesktopCardProvidersChangedEvent evt)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        bool added;
        lock (_lock)
        {
            added = SyncRegisteredProvidersLocked();
        }
        if (added)
        {
            SaveFireAndForget();
        }

        _eventBus.Publish(new DesktopCardsChangedEvent(evt.CardId));
    }

    private bool SyncRegisteredProvidersLocked(IReadOnlyList<DesktopCardProviderRegistration>? providers = null)
    {
        providers ??= _providerRegistry.GetProviders();
        var added = false;
        var now = DateTimeOffset.Now;

        foreach (var reg in providers)
        {
            var existing = _cards.FirstOrDefault(c =>
                string.Equals(c.Id, reg.CardId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.ProviderId, reg.CardId, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                if (existing.Kind != DesktopCardKind.Provider)
                {
                    existing.Kind = DesktopCardKind.Provider;
                    added = true;
                }
                if (!string.Equals(existing.ProviderId, reg.CardId, StringComparison.OrdinalIgnoreCase))
                {
                    existing.ProviderId = reg.CardId;
                    added = true;
                }
                continue;
            }

            _cards.Add(new DesktopCardItem
            {
                Id = reg.CardId,
                ProviderId = reg.CardId,
                Title = ResolveProviderTitle(reg, reg.CardId),
                Kind = DesktopCardKind.Provider,
                IsCustomTitle = false,
                Content = string.Empty,
                IsVisible = false,
                IsTopmost = false,
                IsLocked = false,
                Left = null,
                Top = null,
                Width = Math.Clamp(double.IsFinite(reg.DefaultWidth) ? reg.DefaultWidth : 300, MinWidth, MaxWidth),
                Height = Math.Clamp(double.IsFinite(reg.DefaultHeight) ? reg.DefaultHeight : 280, MinHeight, MaxHeight),
                GlassOpacity = DefaultGlassOpacity,
                Order = reg.DisplayOrder,
                CreatedAt = now,
                UpdatedAt = now
            });
            added = true;
        }

        return added;
    }

    private bool IsCardActiveLocked(DesktopCardItem card) =>
        !card.IsProviderCard || _providerRegistry.GetProvider(card.ProviderId ?? card.Id) is not null;

    private string ResolveProviderTitle(DesktopCardProviderRegistration reg, string fallback)
    {
        try
        {
            var title = reg.GetTitle();
            return string.IsNullOrWhiteSpace(title) ? fallback : title.Trim();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取桌面卡片提供方标题失败: {CardId}", reg.CardId);
            return fallback;
        }
    }

    private async Task<bool> MutateCardAsync(string id, Action<DesktopCardItem> mutator, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        string? matchedId = null;
        lock (_lock)
        {
            var card = _cards.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
            if (card is null) return false;
            mutator(card);
            card.UpdatedAt = DateTimeOffset.Now;
            matchedId = card.Id;
        }

        await SaveAsync(ct).ConfigureAwait(false);
        _eventBus.Publish(new DesktopCardsChangedEvent(matchedId));
        return true;
    }

    private void SaveFireAndForget()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _ = SaveAsync(CancellationToken.None)
            .ContinueWith(
                t => _logger.Warning(t.Exception?.GetBaseException(), "保存桌面卡片配置失败。"),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        await _saveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<DesktopCardItem> snapshot;
            lock (_lock)
            {
                snapshot = _cards.Select(c => c.Clone()).ToList();
            }
            await JsonFileStore.SaveAsync(_storagePath, snapshot, ct).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private List<DesktopCardItem> CreateInitialCards()
    {
        var now = DateTimeOffset.Now;
        return new List<DesktopCardItem>
        {
            new()
            {
                Id = "card.note.1",
                Title = LocFormat("desktopcards.default.noteName", "卡片 {0}", 1),
                Kind = DesktopCardKind.Note,
                IsCustomTitle = true,
                Content = string.Empty,
                IsVisible = false,
                IsTopmost = false,
                IsLocked = false,
                Width = 300,
                Height = 220,
                GlassOpacity = DefaultGlassOpacity,
                Order = 0,
                CreatedAt = now,
                UpdatedAt = now
            }
        };
    }

    private static bool MigrateLegacyCard(DesktopCardItem card)
    {
        if (card.Kind is DesktopCardKind.Reminders or DesktopCardKind.Wayfinder)
        {
            card.Kind = DesktopCardKind.Provider;
            if (string.IsNullOrWhiteSpace(card.ProviderId))
            {
                card.ProviderId = card.Id;
            }
            if (!card.IsCustomTitle &&
                !string.IsNullOrWhiteSpace(card.Title) &&
                !LegacyDefaultTitles.Contains(card.Title.Trim()))
            {
                card.IsCustomTitle = true;
            }
            return true;
        }

        if (card.Kind == DesktopCardKind.Provider && string.IsNullOrWhiteSpace(card.ProviderId))
        {
            card.ProviderId = card.Id;
            return true;
        }

        return false;
    }

    private static bool SanitizeCard(DesktopCardItem card)
    {
        var changed = false;
        if (card.Title is null)
        {
            card.Title = string.Empty;
            changed = true;
        }
        if (card.Content is null)
        {
            card.Content = string.Empty;
            changed = true;
        }
        if (!double.IsFinite(card.Width) || card.Width < MinWidth || card.Width > MaxWidth)
        {
            card.Width = double.IsFinite(card.Width) ? Math.Clamp(card.Width, MinWidth, MaxWidth) : 300;
            changed = true;
        }
        if (!double.IsFinite(card.Height) || card.Height < MinHeight || card.Height > MaxHeight)
        {
            card.Height = double.IsFinite(card.Height) ? Math.Clamp(card.Height, MinHeight, MaxHeight) : 240;
            changed = true;
        }
        if (!double.IsFinite(card.GlassOpacity) || card.GlassOpacity < MinGlassOpacity || card.GlassOpacity > MaxGlassOpacity)
        {
            card.GlassOpacity = double.IsFinite(card.GlassOpacity) ? Math.Clamp(card.GlassOpacity, MinGlassOpacity, MaxGlassOpacity) : DefaultGlassOpacity;
            changed = true;
        }
        if (card.Left.HasValue && !double.IsFinite(card.Left.Value))
        {
            card.Left = null;
            changed = true;
        }
        if (card.Top.HasValue && !double.IsFinite(card.Top.Value))
        {
            card.Top = null;
            changed = true;
        }
        return changed;
    }

    private string GenerateNextNoteTitleLocked()
    {
        var existingTitles = _cards
            .Select(c => c.Title.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int n = 1; n < 10000; n++)
        {
            var candidate = LocFormat("desktopcards.default.noteName", "卡片 {0}", n);
            if (!existingTitles.Contains(candidate))
            {
                return candidate;
            }
        }
        return LocFormat("desktopcards.default.noteName", "卡片 {0}", _cards.Count + 1);
    }

    private string LocFormat(string key, string fallback, params object[] args)
    {
        var template = _localization is not null && _localization.TryGet(key, out var val) ? val : fallback;
        try { return string.Format(template, args); }
        catch (FormatException) { return fallback; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _providersSub.Dispose();
        _saveGate.Dispose();
    }

    private sealed class LocalProviderRegistry : IDesktopCardRegistry
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, DesktopCardProviderRegistration> _map = new(StringComparer.OrdinalIgnoreCase);
        private readonly IEventBus _bus;

        public LocalProviderRegistry(IEventBus bus) => _bus = bus;

        public void RegisterProvider(DesktopCardProviderRegistration registration)
        {
            ArgumentNullException.ThrowIfNull(registration);
            lock (_gate) _map[registration.CardId] = registration;
            _bus.Publish(new DesktopCardProvidersChangedEvent(registration.CardId));
        }

        public void UnregisterProvider(string cardId)
        {
            bool removed;
            lock (_gate) removed = _map.Remove(cardId);
            if (removed) _bus.Publish(new DesktopCardProvidersChangedEvent(cardId));
        }

        public void UnregisterByOwner(string ownerId)
        {
            var removed = false;
            lock (_gate)
            {
                var keys = _map.Where(kv => string.Equals(kv.Value.OwnerId, ownerId, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList();
                foreach (var k in keys) removed |= _map.Remove(k);
            }
            if (removed) _bus.Publish(new DesktopCardProvidersChangedEvent(null));
        }

        public void NotifyProviderUpdated(string cardId)
        {
            bool exists;
            lock (_gate) exists = _map.ContainsKey(cardId);
            if (exists) _bus.Publish(new DesktopCardProviderContentChangedEvent(cardId));
        }

        public IReadOnlyList<DesktopCardProviderRegistration> GetProviders()
        {
            lock (_gate)
            {
                return _map.Values.OrderBy(p => p.DisplayOrder).ThenBy(p => p.CardId, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        public DesktopCardProviderRegistration? GetProvider(string cardId)
        {
            if (string.IsNullOrWhiteSpace(cardId)) return null;
            lock (_gate) return _map.TryGetValue(cardId, out var r) ? r : null;
        }
    }
}
