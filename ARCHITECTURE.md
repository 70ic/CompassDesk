# CompassDesk α0.2 模块化与三阶段加载架构文档

## 1. 三阶段启动流水线

```mermaid
flowchart TD
    S1["Stage 1: 本体核心 (CompassDesk.App / Core / Diagnostics / 5 Core Modules)"]
    S2["Stage 2: plugins/ 中 tier=BuiltInModule 的官方本体模块 (Wayfinder / Reminders / Focus)"]
    S3["Stage 3: plugins/ 中 tier=UserModule & UserPlugin 的用户扩展 (QuickGuide + 自定义)"]
    HC["全模块健康自检 (CheckAllHealthAsync) & 后台指路索引"]

    S1 --> S2 --> S3 --> HC
```

- `CompassDesk.App` 与 3 个官方业务模块（`Reminders`、`Focus`、`Wayfinder`）在运行时**零静态 DLL 引用**：模块 DLL 不出现在程序根目录，全部以独立包形式置于 `plugins/`，通过 `PluginLoadContext`（可回收 `AssemblyLoadContext`）动态加载。
- 所有模块和第三方插件仅需引用 `CompassDesk.Contracts.dll` 与 `Serilog.dll`（`<Private>false</Private>`），共享同一套契约类型、原子化 `JsonFileStore` 和 Serilog 日志管道。

## 2. 分层依赖图

```mermaid
flowchart TD
    Shell["CompassDesk.App (本体壳层 / ModuleViewRegistry / DynamicModuleView / 模块中心)"]
    Core["CompassDesk.Core (ServiceRegistry / ModuleManager / PluginHostService)"]
    Diag["CompassDesk.Diagnostics (Serilog 管道 / 内存 Sink / 诊断导出)"]
    Contracts["CompassDesk.Contracts (IWorkspaceModule / IPlugin / JsonFileStore / 公开事件)"]

    BMod["plugins/ 官方本体模块 (BuiltInModule)"]
    UExt["plugins/ 用户模块与插件 (UserModule / UserPlugin)"]

    Shell --> Core
    Shell --> Diag
    Shell --> Contracts
    Core --> Diag
    Core --> Contracts
    Diag --> Contracts

    BMod -. "AssemblyLoadContext 加载" .-> Contracts
    UExt -. "AssemblyLoadContext 加载" .-> Contracts
```

## 3. 生命周期与热启停保护

- **Kahn 拓扑排序**：`ModuleManager.BootPendingModulesAsync()` 支持分批增量启动，检测缺失强依赖与循环依赖并隔离为 `Faulted`。
- **热启停保护**：核心模块不可停用；被其他运行中模块强依赖的模块禁止停用；停用时自动停止后台线程并注销 `IWayfinderSource`。
- **热重载隔离**：Stage 3 的 `LoadUserExtensionsAsync()` / `ReloadAllAsync()` 仅卸载与重载用户扩展，不会中断 Stage 2 已运行的官方本体模块。
- **动态界面兜底**：用户编写的 `IWorkspaceModule` 无需编写 XAML，自动通过 `DynamicModuleView` 在侧边栏呈现状态、健康摘要与交互卡片。
