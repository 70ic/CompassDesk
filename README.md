# CompassDesk α0.2

> 100% C# (.NET 8 + WPF) 编写的**模块化桌面工作台**：集成**日常提醒**、**专注模式**、**本机索引与指路**、**三阶段动态 `plugins/` 加载**、**模块热启停与健康检查**、**外部插件系统**与 **Serilog 开源日志排查系统**。

## 便携发布目录（可移动至其他 Windows x64 设备）

运行 `.\scripts\publish-portable.ps1` 后，会在项目外部生成完全自包含（自带 .NET 8 桌面运行时，无需目标电脑预装 .NET）的目录：

```text
F:\Documents\dsh workspace\compassdesk compiled\
├── CompassDesk.App.exe                   # 本体主程序
├── CompassDesk.Contracts.dll             # 契约 SDK（供第三方插件引用）
├── CompassDesk.Core.dll                  # 模块化内核与三阶段加载器
├── CompassDesk.Diagnostics.dll           # Serilog 日志排查模块
├── Serilog*.dll                          # 开源日志框架及扩展
├── tutorial.html                         # 离线交互式插件与模块开发 API 教程
├── data\                                 # 便携数据与日志目录（首次启动自动生成）
└── plugins\
    ├── CompassDesk.Module.Wayfinder\     # Stage 2 官方本体模块 (BuiltInModule)
    ├── CompassDesk.Module.Reminders\     # Stage 2 官方本体模块 (BuiltInModule)
    ├── CompassDesk.Module.Focus\         # Stage 2 官方本体模块 (BuiltInModule)
    └── QuickGuide\                       # Stage 3 示例用户插件 (UserPlugin v0.2.0)
```

## 三阶段动态加载流程

1. **Stage 1（本体）**：加载 `CompassDesk.App` 核心与 5 个核心管理模块（`工作台总览`、`插件扩展`、`模块中心`、`日志排查`、`自定义与设置`）。
2. **Stage 2（本体模块）**：从 `plugins/` 扫描并加载所有 `tier: BuiltInModule` 的官方模块（`Wayfinder`、`Reminders`、`Focus`），由 `ModuleManager` 按依赖拓扑启动。
3. **Stage 3（用户模块与插件）**：从 `plugins/` 扫描并加载所有用户编写的 `UserModule` 与 `UserPlugin`（如 `QuickGuide` 示例插件），支持运行期热重载而不影响 Stage 2 本体模块。

## 常用脚本

```powershell
# 构建整个解决方案并运行全部单元测试
.\scripts\build.ps1

# 启动开发版桌面应用
.\scripts\run.ps1

# 发布便携自包含版本至 ..\compassdesk compiled
.\scripts\publish-portable.ps1
```

## 插件与模块开发 API 文档

请直接用浏览器打开 `docs/tutorial.html`（或便携目录中的 `compassdesk compiled\tutorial.html`），或在软件的「插件扩展」页面点击 **「📖 开发教程 (tutorial.html)」**。

## 开源日志系统

基于 GitHub 知名开源日志库 [Serilog](https://github.com/serilog/serilog)（`Serilog` 4.2.0、`Serilog.Sinks.File`、`Serilog.Formatting.Compact`、`Serilog.Sinks.Debug`、`Serilog.Enrichers.Thread`），同时输出 `data\logs\compassdesk-.log`（文本）与 `data\logs\compassdesk-.clef`（Compact JSON），支持应用内实时查看、动态级别切换与诊断报告导出。

## 开源协议

本项目采用 **[CC-BY-4.0](LICENSE)**（Creative Commons Attribution 4.0 International，知识共享署名 4.0 国际许可协议）。
