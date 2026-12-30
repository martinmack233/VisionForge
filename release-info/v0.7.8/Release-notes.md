# 视构 VisionForge 0.7.8 · Windows x64

[下载便携 ZIP](https://github.com/martinmack233/VisionForge/releases/download/v0.7.8/VisionForge-0.7.8-win-x64.zip) · [SHA-256 文件](VisionForge-0.7.8-win-x64.zip.sha256) · [图文入门](../../docs/quick-start.md) · [开发者接入](../../docs/integration.md)

完整解压 `VisionForge-0.7.8-win-x64.zip`，运行 `VisionForge.exe`。包内已包含 .NET 10.0.15。保留旧版与原工程，首次升级使用工程副本。把编辑器、工位运行程序和 SDK 作为一套更新。

## 第一次试跑

打开 `docs\VF-AI\demo\project.json`，按 F5 得到三个亮块和 OK。将最小面积从 100 改成 2000，目标数量应变为 1，判定变为 NG。把面积改回 100 后重跑，即可恢复。此例不依赖相机、模型、Python 或显卡。

## 从 0.6.7 升级

| 范围 | 0.7.8 的操作与变化 |
| --- | --- |
| 新手助手 | 在一张图上创建计数或找圆流程。查看阈值建议和边缘点诊断，选定上游后可自动连接兼容端口。 |
| ROI 和测量 | 明确手绘参考框与绑定区域的区别，检查裁切、缩放与回映坐标的图像来源。缺孔时给出 UNKNOWN。 |
| 四轴定位 | 分开拟合点与验证点，复核姿态覆盖、方向示教和夹具旋转偏心。更换模板后重新确认方向。未找到可靠目标时不沿用旧坐标。 |
| YOLO | 可以从兼容 ONNX 模型建立内置 CPU 检测节点。增加类别覆盖、大图切片、模型与测试记录核对及漏检提示。 |
| 运行与判定 | F6 用于局部调试。命令行多次运行会累计 NG 与 UNKNOWN。多图源工程换图时需确认目标输入。 |
| 上位机 | 支持选定返回字段、标准图预热、换图复核和发布工位包。可按需开启重复帧、错序帧和图像规格校验。 |

[完整升级检查](../../source/docs/0.7.8-升级与首检.md) · [四轴定位](../../source/docs/四轴平面标定.md) · [YOLO 配置](../../source/docs/YOLO/从零配置YOLO.md) · [工位交付](../../source/docs/上位机内存传图.md)

## 公开构建验证

- 构建来自[公开源码提交 cf6a7b0](https://github.com/martinmack233/VisionForge/commit/cf6a7b03db391f50795050524c6dbaf4aad42f69)。后续提交更新首页、构建说明、插件示例说明和发行记录。程序关于页与 Console 显示构建时的提交。
- Windows x64 本地复测通过 .NET 1,389 项、Python 55 项。全量验证使用了额外配置的本机测试环境和配套数据。各套结果见[验证摘要](VisionForge-0.7.8-acceptance.json)。
- 从 ZIP 解压后复核 1,153 个清单文件，运行五个入门工程、亮块计数、双孔换图、RuntimeHost、工程包预检及导入重开。亮像素插件实测为 4,400 / 76,800。
- 发行包包含合成练习，未附带现场照片、业务数据库、YOLO 权重、专用配方或相机厂商 SDK。训练需另行配置 YOLOStudio 和 Python。公开验证范围限于离线软件功能，实际精度、缺陷检出率、设备时序与联锁需在目标现场独立验证。

## English

Extract the complete Windows x64 ZIP and launch `VisionForge.exe`. Open `docs\VF-AI\demo\project.json` and press F5. This release adds guided setup, optional automatic wiring, ROI and calibration diagnostics, four-axis planar localization improvements, built-in ONNX CPU inference and station validation. See the [quick start](../../docs/quick-start.md) and [integration examples](../../docs/integration.md). Supply your own compatible models, hardware drivers and calibration data.

**ZIP SHA-256**

```text
6781bab2d897ddea0e22d2355e606d4da14e21c272aa4f60b6b23ce84f70de3b
```
