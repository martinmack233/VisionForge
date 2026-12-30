# VisionForge 0.7.8 源码快照 | Source snapshot

[下载 Windows x64 便携包](https://github.com/martinmack233/VisionForge/releases/tag/v0.7.8) · [入门教程](../docs/quick-start.md) · [算子索引](docs/VF-AI/NativeOperators.md) · [开发者接入](../docs/integration.md)

## 源码构建

在 Windows x64 安装 PowerShell 7、Git 和 [global.json](global.json) 指定的 .NET 10 SDK。用 Git 克隆仓库，进入本目录。首次还原需要访问 NuGet 或使用已有的包缓存。构建脚本会读取当前 Git 提交并生成源码清单。

```powershell
git clone --branch v0.7.8 https://github.com/martinmack233/VisionForge.git
Set-Location .\VisionForge\source
.\build.ps1
```

脚本按依赖锁文件还原、编译 Release 并执行 .NET 测试。桌面调试入口是 `src\VisionPlatform.Editor.Wpf\bin\Release\net10.0-windows\VisionStudio.exe`。使用共享设置前请备份已有工作区。

需要准备便携包时，在新的输出目录下执行下列命令。封装脚本使用 Python 3.12 或更高版本。独立程序导出需要本机 Visual Studio 的 x64 VC++ 可再发行文件。脚本可自动查找，也可用 `--vc-redist` 指定 `x64\Microsoft.VC143.CRT`。

```powershell
.\build.ps1 -Publish
$runtime = Split-Path (Get-Command dotnet).Source
python -B .\tools\package-visionforge.py --dotnet-root $runtime
```

[解决方案](VisionPlatform.sln) · [第三方许可](third_party/licenses/) · [组件通知](licenses/) · [CvInspect](third_party/CvInspect/LICENSE) · [Nodify](third_party/Nodify/LICENSE)

## Build from source

Use a Git checkout on Windows x64, PowerShell 7 and the .NET SDK pinned in [global.json](global.json). Run `./build.ps1` from this directory for a locked restore, Release build and .NET tests. The optional Python workspace service has separate tests in [tools/ai_workspace_service/tests](tools/ai_workspace_service/tests/). Models, camera SDKs, training environments and site configurations are supplied separately. Use the [portable build](https://github.com/martinmack233/VisionForge/releases/tag/v0.7.8) to try the sample workflows without building.
