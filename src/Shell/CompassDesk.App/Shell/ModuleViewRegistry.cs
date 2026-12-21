namespace CompassDesk.App.Shell;

public sealed record ModuleViewRegistration(
    string ModuleId,
    Func<object> ViewModelFactory,
    Action<object>? OnActivated = null);

/// <summary>
/// 壳层模块化视图注册表，避免 MainViewModel 硬编码 switch 映射。
/// </summary>
public sealed class ModuleViewRegistry
{
    private readonly Dictionary<string, ModuleViewRegistration> _registrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object> _instances = new(StringComparer.OrdinalIgnoreCase);

    public void Register(string moduleId, Func<object> viewModelFactory, Action<object>? onActivated = null)
    {
        _registrations[moduleId] = new ModuleViewRegistration(moduleId, viewModelFactory, onActivated);
    }

    public object? ResolveAndActivate(string moduleId)
    {
        if (!_registrations.TryGetValue(moduleId, out var reg))
        {
            return null;
        }

        if (!_instances.TryGetValue(moduleId, out var vm))
        {
            vm = reg.ViewModelFactory();
            _instances[moduleId] = vm;
        }

        reg.OnActivated?.Invoke(vm);
        return vm;
    }
}
