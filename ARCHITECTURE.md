# CompassDesk rc0.1.0 架构

```mermaid
flowchart TD
    S1["Stage 1: CompassDesk.App / Core / Diagnostics"]
    S2["Stage 2: plugins/ (BuiltInModule: Wayfinder, Reminders, Focus, DesktopCards)"]
    S3["Stage 3: plugins/ (UserModule, UserPlugin)"]
    S1 --> S2 --> S3
```

- **依赖隔离**：`CompassDesk.App` 不静态引用 `CompassDesk.Module.*`；模块和插件仅依赖 `CompassDesk.Contracts.dll` 与 `Serilog.dll`（`<Private>false</Private>`），各自在可回收 `PluginLoadContext` 中加载。
- **模块内核**：`ModuleManager` 使用 Kahn 算法对强依赖进行拓扑排序，检测缺失与循环依赖；支持运行期热启停（核心模块与被强依赖模块受保护）及 `CheckAllHealthAsync()`。
- **服务发现**：`ServiceRegistry` 提供线程安全单例注册表，调用方通过 `TryGetService` 与 `IsModuleRunning` 配合实现降级。
- **动态界面**：外部 `IWorkspaceModule` 无需编写 XAML，由 `DynamicModuleView` 自动承载其状态与 `ZoneContribution` 卡片。
- **日志**：基于 [Serilog](https://github.com/serilog/serilog)，输出 `data/logs/compassdesk-.log` 与 `.clef`，并接入内存环形缓冲供「日志排查」页面实时查看。
