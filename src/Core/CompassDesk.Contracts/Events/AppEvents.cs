using CompassDesk.Contracts.Models;

namespace CompassDesk.Contracts.Events;

public interface IAppEvent
{
}

public sealed record ReminderTriggeredEvent(ReminderItem Reminder, bool SuppressedByFocus) : IAppEvent;

public sealed record RemindersChangedEvent() : IAppEvent;

public sealed record FocusStateChangedEvent(FocusSnapshot Snapshot) : IAppEvent;

public sealed record FocusSessionCompletedEvent(FocusSessionRecord Record) : IAppEvent;

public sealed record WayfinderIndexUpdatedEvent(WayfinderIndexStatus Status) : IAppEvent;

public sealed record ConfigChangedEvent(WorkspaceConfig Config) : IAppEvent;

public sealed record PluginsReloadedEvent(IReadOnlyList<PluginRuntimeInfo> Plugins) : IAppEvent;

public sealed record ModuleStateChangedEvent(
    string ModuleId,
    ModuleLifecycleState PreviousState,
    ModuleLifecycleState CurrentState,
    string? Reason = null) : IAppEvent;

public sealed record ModulesOrderChangedEvent() : IAppEvent;

public sealed record LanguageChangedEvent(string LanguageCode) : IAppEvent;

public sealed record DesktopCardsChangedEvent(string? ChangedCardId = null) : IAppEvent;

public sealed record DesktopCardProvidersChangedEvent(string? CardId = null) : IAppEvent;

public sealed record DesktopCardProviderContentChangedEvent(string CardId) : IAppEvent;

public sealed record DesktopCardOpacityPreviewEvent(string CardId, double Opacity) : IAppEvent;
