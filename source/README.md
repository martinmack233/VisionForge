# VisionForge 0.7.10 源码快照 | Source snapshot

[下载 Windows x64 便携包](https://github.com/martinmack233/VisionForge/releases/tag/v0.7.10) · [入门教程](../docs/quick-start.md) · [算子索引](docs/VF-AI/NativeOperators.md) · [开发者接入](../docs/integration.md)

## 源码构建

在 Windows x64 安装 PowerShell 7、Git 和 [global.json](global.json) 指定的 .NET 10 SDK。用 Git 克隆仓库，进入本目录。首次还原需要访问 NuGet 或使用已有的包缓存。构建脚本会读取当前 Git 提交并生成源码清单。

```powershell
git clone --branch v0.7.10 https://github.com/martinmack233/VisionForge.git
Set-Location .\VisionForge\source
.\build.ps1 -SkipTests
```

脚本按依赖锁文件还原、编译 Release。上面的命令跳过需要外部资源的测试。桌面调试入口是 `src\VisionPlatform.Editor.Wpf\bin\Release\net10.0-windows\VisionStudio.exe`。使用共享设置前请备份已有工作区。

需要准备便携包时，在新的输出目录下执行下列命令。封装脚本使用 Python 3.12 或更高版本。独立程序导出需要本机 Visual Studio 的 x64 VC++ 可再发行文件。脚本可自动查找，也可用 `--vc-redist` 指定 `x64\Microsoft.VC143.CRT`。

```powershell
.\build.ps1 -Publish -SkipTests
$runtime = Split-Path (Get-Command dotnet).Source
python -B .\tools\package-visionforge.py --dotnet-root $runtime
```

[解决方案](VisionPlatform.sln) · [第三方许可](third_party/licenses/) · [组件通知](licenses/) · [CvInspect](third_party/CvInspect/LICENSE) · [Nodify](third_party/Nodify/LICENSE)

## 运行测试

只验证编译后的图像处理模块，可以在本目录执行以下命令。

```powershell
dotnet test .\tests\VisionPlatform.Imaging.Tests -c Release --no-restore --no-build
```

全量测试需要额外资源。设置好以下环境变量后，在本目录运行 `.\build.ps1`。使用本地测试副本，避免改动现有项目。

| 变量 | 用途 |
| --- | --- |
| `VISIONSTUDIO_TEST_YOLO_ROOT` | 兼容的 YOLOStudio 目录，含已配置的 `.venv\Scripts\python.exe`。缺失时，依赖真实工作区的 WPF 集成测试会失败。 |
| `VF_STATION_RELEASE` | 完整解压的匹配版本目录。缺失时跳过工位集成测试。 |
| `VF_RECIPE_KIT` | 与本次构建指纹一致的本地专用配方测试库。公开包不分发这套资料。缺失时跳过相应测试。 |

## Build from source

Use a Git checkout on Windows x64, PowerShell 7 and the .NET SDK pinned in [global.json](global.json). Run `./build.ps1 -SkipTests` from this directory for a locked restore and Release build. The full integration suite depends on a working YOLOStudio installation, an extracted runtime and a matching local recipe kit. The optional Python workspace service has separate tests in [tools/ai_workspace_service/tests](tools/ai_workspace_service/tests/). Models, camera SDKs, training environments and site configurations are supplied separately. Use the [portable build](https://github.com/martinmack233/VisionForge/releases/tag/v0.7.10) to try the sample workflows without building.
