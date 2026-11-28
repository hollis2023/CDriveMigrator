@echo off
rem 双击即可：构建"独立运行"包（自包含 win-x64，免装 .NET）+ 便携 zip。需要已安装 .NET 8 SDK。
rem 其他用法：publish.cmd -Runtime win-arm64   /   publish.cmd -Installer   /   publish.cmd -FrameworkDependent
cd /d "%~dp0.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" %*
echo.
pause
