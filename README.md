# CompassDesk rc0.1.0

基于 C#（.NET 8 + WPF）的模块化桌面工作台：日常提醒、专注模式、本机索引指路、三阶段动态插件加载与 Serilog 日志排查。

## 目录结构

```text
src/Core/
  CompassDesk.Contracts/         # 模块、插件、服务、事件契约与 JsonFileStore
  CompassDesk.Diagnostics/       # Serilog 日志系统（.log / .clef / 内存查看 / 导出）
  CompassDesk.Core/              # ServiceRegistry、ModuleManager、PluginHostService
src/Modules/                     # Stage 2 本体模块（发布至 plugins/）
  CompassDesk.Module.Wayfinder/
  CompassDesk.Module.Reminders/
  CompassDesk.Module.Focus/
  CompassDesk.Module.DesktopCards/
src/Shell/
  CompassDesk.App/               # WPF 宿主壳层
plugins/
  CompassDesk.Plugin.QuickGuide/ # Stage 3 示例用户插件
docs/
  tutorial.html                  # 插件与模块 API 文档（离线单文件）
tests/
  CompassDesk.Tests/             # xUnit 测试
scripts/
  build.ps1                      # 构建与测试
  run.ps1                        # 运行与自检
  publish-portable.ps1           # 发布自包含便携版至 ..\compassdesk compiled
```

## 构建与运行

```powershell
.\scripts\build.ps1
.\scripts\run.ps1
.\scripts\publish-portable.ps1
```

## 启动流程

1. **Stage 1**：加载本体与 5 个核心模块（总览、插件扩展、模块中心、日志排查、设置）。
2. **Stage 2**：从 `plugins/` 加载 `tier: BuiltInModule` 的官方模块（Wayfinder / Reminders / Focus / DesktopCards）。
3. **Stage 3**：从 `plugins/` 加载 `UserModule` 与 `UserPlugin`。

## 插件开发

见 `docs/tutorial.html`（便携版根目录同步包含 `tutorial.html`）。

## 开源协议

- CompassDesk 原创代码与文档：[CC-BY-4.0](LICENSE)
- 第三方组件（包括按原样引用的 [Serilog](https://github.com/serilog/serilog) 及其扩展，Apache-2.0；以及自包含发布附带的 .NET 8 运行时，MIT）的版权声明与许可证原文：[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)（便携版同步附带）
