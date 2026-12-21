using System.Reflection;
using System.Runtime.Loader;

namespace CompassDesk.Core.Plugins;

/// <summary>
/// 可回收插件程序集加载上下文。
/// 共享契约程序集 (CompassDesk.Contracts) 与 Serilog 以确保类型与日志上下文一致。
/// </summary>
public sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string pluginAssemblyPath)
        : base(name: $"CompassDesk.Plugin.{Path.GetFileNameWithoutExtension(pluginAssemblyPath)}", isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginAssemblyPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var name = assemblyName.Name;
        if (string.Equals(name, "CompassDesk.Contracts", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "Serilog", StringComparison.OrdinalIgnoreCase) ||
            (name?.StartsWith("Serilog.", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return null;
        }

        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (assemblyPath is not null)
        {
            return LoadFromAssemblyPath(assemblyPath);
        }

        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return libraryPath is not null ? LoadUnmanagedDllFromPath(libraryPath) : IntPtr.Zero;
    }
}
