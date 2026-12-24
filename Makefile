.DEFAULT_GOAL := publish

CONFIG ?= Release
OUT_DIR ?= ..\compassdesk compiled
PWSH := powershell.exe -NoProfile -ExecutionPolicy Bypass -Command
FIND_DOTNET := $$d = if (Get-Command dotnet -ErrorAction SilentlyContinue) { (Get-Command dotnet).Source } else { Join-Path $$env:USERPROFILE '.dotnet\dotnet.exe' }

APP_PROJ := src\Shell\CompassDesk.App\CompassDesk.App.csproj
TEST_PROJ := tests\CompassDesk.Tests\CompassDesk.Tests.csproj
MOD_WAYFINDER := src\Modules\CompassDesk.Module.Wayfinder\CompassDesk.Module.Wayfinder.csproj
MOD_REMINDERS := src\Modules\CompassDesk.Module.Reminders\CompassDesk.Module.Reminders.csproj
MOD_FOCUS := src\Modules\CompassDesk.Module.Focus\CompassDesk.Module.Focus.csproj
MOD_DESKTOPCARDS := src\Modules\CompassDesk.Module.DesktopCards\CompassDesk.Module.DesktopCards.csproj
PLUGIN_QUICKGUIDE := plugins\CompassDesk.Plugin.QuickGuide\CompassDesk.Plugin.QuickGuide.csproj

.PHONY: help modules plugins app publish release test stress stress-cards smoke audit clean

help:
	@echo CompassDesk Makefile targets:
	@echo   make publish   - Slim compressed portable Release build (default)
	@echo   make modules      - Build only Stage 2 built-in modules (Wayfinder, Reminders, Focus, DesktopCards)
	@echo   make plugins      - Build only Stage 3 sample plugin (QuickGuide)
	@echo   make app          - Build host app + required modules/plugins (no tests)
	@echo   make test         - Build and run unit tests
	@echo   make stress       - Run repeatable stress tests (unit + exe + GUI + desktop cards)
	@echo   make stress-cards - Run desktop cards and tutorial sample stress tests
	@echo   make smoke     - Run zero-.NET --smoke-test on published exe
	@echo   make audit     - Show file count, total size, and largest files in output dir
	@echo   make clean     - Remove bin/ and obj/ directories

modules:
	@$(PWSH) "$(FIND_DOTNET); foreach ($$p in @('$(MOD_WAYFINDER)','$(MOD_REMINDERS)','$(MOD_FOCUS)','$(MOD_DESKTOPCARDS)')) { & $$d build $$p -c $(CONFIG) -p:DebugType=none -p:DebugSymbols=false; if ($$LASTEXITCODE -ne 0) { exit $$LASTEXITCODE } }"

plugins:
	@$(PWSH) "$(FIND_DOTNET); & $$d build '$(PLUGIN_QUICKGUIDE)' -c $(CONFIG) -p:DebugType=none -p:DebugSymbols=false; exit $$LASTEXITCODE"

app: modules plugins
	@$(PWSH) "$(FIND_DOTNET); & $$d build '$(APP_PROJ)' -c $(CONFIG); exit $$LASTEXITCODE"

publish:
	@powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\publish-portable.ps1 -Configuration $(CONFIG) -OutputDir "$(OUT_DIR)"

release: publish

test:
	@$(PWSH) "$(FIND_DOTNET); & $$d test '$(TEST_PROJ)' -c Debug --verbosity minimal; exit $$LASTEXITCODE"

stress:
	@powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\stress-test.ps1 -OutputDir "$(OUT_DIR)"
	@powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\stress-desktop-cards.ps1 -OutputDir "$(OUT_DIR)"

stress-cards:
	@powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts\stress-desktop-cards.ps1 -OutputDir "$(OUT_DIR)"

smoke:
	@$(PWSH) "$$exe = Join-Path (Resolve-Path '$(OUT_DIR)').Path 'CompassDesk.App.exe'; if (-not (Test-Path $$exe)) { throw 'Run make publish first.' }; $$tmp = Join-Path $$env:TEMP ('compassdesk-smoke-' + [guid]::NewGuid().ToString('N')); $$env:PATH = ($$env:PATH -split ';' | Where-Object { $$_ -notmatch '\.dotnet' }) -join ';'; $$env:DOTNET_ROOT = ''; $$p = Start-Process -FilePath $$exe -ArgumentList '--smoke-test','--data-dir',$$tmp -Wait -PassThru; Write-Host ('SmokeTest ExitCode=' + $$p.ExitCode); if (Test-Path $$tmp) { Remove-Item $$tmp -Recurse -Force }; exit $$p.ExitCode"

audit:
	@$(PWSH) "$$dir = (Resolve-Path '$(OUT_DIR)').Path; $$files = Get-ChildItem -Path $$dir -Recurse -File; $$mb = [math]::Round(($$files | Measure-Object Length -Sum).Sum / 1MB, 2); Write-Host ('Output: ' + $$dir + ' | Files: ' + $$files.Count + ' | Total: ' + $$mb + ' MB'); $$files | Sort-Object Length -Descending | Select-Object -First 25 | ForEach-Object { [pscustomobject]@{ SizeMB = [math]::Round($$_.Length/1MB, 2); RelPath = $$_.FullName.Substring($$dir.Length + 1) } } | Format-Table -AutoSize"

clean:
	@$(PWSH) "Get-ChildItem -Path . -Directory -Recurse -Include bin,obj | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue; Write-Host 'Cleaned bin/ and obj/ directories.'"
