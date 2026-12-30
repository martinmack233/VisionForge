# 视构 VisionForge

**在 Windows 上用拖拽和连线搭建工业视觉检测流程。** 打开一张图，框出检测区域，测量孔距、查找缺陷或读取条码。选中任意一步，就能对照图像和数值检查它做了什么。

[**下载 0.7.10 · Windows x64**](https://github.com/martinmack233/VisionForge/releases/download/v0.7.10/VisionForge-0.7.10-win-x64.zip)　[校验与更新说明](https://github.com/martinmack233/VisionForge/releases/tag/v0.7.10)　[图文入门](docs/quick-start.md)　[开发者接入](docs/integration.md)　[English](#english)

![亮块计数示例。上方是读取、筛选、显示和判定节点，下方叠加三个检测框。](source/docs/images/Portable/portable-example.png)

*图中使用合成图。试着调大「筛选亮块」的最小面积，再按 F5，观察哪个目标先消失。*

## 第一次运行，先数出三个亮块

1. 把下载的 ZIP **全部解压**到新目录，双击 `VisionForge.exe`。第一次看到「首次配置与部署诊断」，点下方 **进入首页**。练习无需相机、GPU 或 Python。
2. 在首页点 **打开亮块练习副本**，再点蓝色 **运行 F5**。左下「算子结果」选「筛选亮块」，右侧「结果」中找「目标数量」`BlobCount`，应为 **3**。底栏「最近运行判定」显示 **OK**。
3. 切到右侧 **参数**，把「最小面积」从 `100` 改成 `2000`，阈值保持 `180`。再点 **运行 F5**，只剩 **1** 个框，底栏变为 **NG**。改回 `100` 并重跑，恢复 **3 / OK**。

节点行的「成功」只表示算子执行完成。修改后先重跑，再看底栏。按 Ctrl+S 保存练习副本，随时能从首页再开一份。

[单独下载离线练习](source/docs/VF-AI/VisionForge-AI-Starter.zip?raw=true) · [五个入门案例](docs/quick-start.md) · [142 个内置算子的输入与输出](source/docs/VF-AI/NativeOperators.md)

## 把练习换成自己的图片

| 想做什么 | 在 0.7.10 里怎么做 |
| --- | --- |
| 从照片开始计数或找圆 | 打开「新手助手」，导入图片。按目标明暗选择计数练习，或沿圆外缘画一个紧贴的正方形。先看阈值建议、搜索环和有效点数，再应用参数。[操作步骤](source/docs/0.7.10-升级与首检.md) |
| 只检测图中的一小块 | 选中图像输入，开启「自动连线」，添加「图像裁切」`CropImage`。画框后选中裁切节点，点图像区右上角「ROI → 绑定 ROI 到节点」。按 F5 核对裁出的宽高。[裁切与排错](docs/quick-start.md#roi) |
| 把相机坐标换成四轴位置 | 固定相机、固定工作平面时，按图解先用合成棋盘练习四点拟合和第五点验证，现场重测平面与 XY，固定板验证通过后再填输出 Z，再核对示教方向和夹具偏心。[四轴图解](source/docs/四轴平面标定.md) · [相机与手眼标定](source/docs/视觉标定现场操作.md) |
| 接入 YOLO 检测 | 自备兼容 ONNX 模型，选择内置 CPU 推理。需要标注和训练时再配置 YOLOStudio 与 Python。[YOLO 图文指南](source/docs/YOLO/从零配置YOLO.md) · [复查漏检和误判](source/docs/YOLO/工件复查与流程回放.md) |
| 交给同事或操作员 | 继续编辑请用工程包，只运行已调好的流程可导出独立程序。[工程换电脑](source/docs/工程换电脑.md) · [独立运行程序](source/docs/独立运行程序.md) |

**运行成功后怎样判断产品是否合格？** 先检查数据，再按工艺要求配置判定。`OK` 表示合格，`NG` 表示不合格，`UNKNOWN` 表示证据不足。只输出数量的工程可以显示「未配置判定」。F6 仅调试局部，完整试跑请用 F5。

## 试一试上位机如何接收结果

在 [双孔样例](source/samples/HostOutputs/README.md) 中，用标准图预热，再换两张图。标准图孔距为 160 px，超差图约 168 px，缺孔图没有有效孔距。对照 `OK`、`NG`、`UNKNOWN` 三种状态，就能看出为什么上位机要同时读取字段有效性和判定。

- **本机批处理**可从 [Console 和 RuntimeHost 示例](docs/integration.md) 开始。
- **相机图像已在上位机内存中**可使用 [共享内存传图](source/docs/上位机内存传图.md)，再用 [工位示例](source/samples/StationKit/) 测试换图和返回字段。
- **添加自定义算法**可以编译 [C# 亮像素统计插件](examples/dotnet-brightness/)，或查看 [AI 辅助编写算子指南](docs/ai-assisted-development.md)。

[0.7.10 发布说明](release-info/v0.7.10/Release-notes.md) · [源码与构建](source/) · [第三方许可](source/third_party/licenses/) · [组件通知](source/licenses/)

## 开发者的话

VisionForge 是我一个人和 Codex 一起写出来的。里面的大部分算法，我已经用在了实际项目里，包括几何拟合、相机内外参标定和模板匹配。我做这个工具，主要是想让做轻量级视觉项目的开发者和刚接触机器视觉的学生都能用现成的算子搭起检测流程，少花一些从头开发算法的时间和费用。

对我来说，最方便的是可以让 Codex 这样的编程智能体直接参与开发。要加一个新算子，我先说清楚它接收什么、要输出什么，再让智能体搭好后端代码框架、补上接口，并把参数设置和结果预览接到前端界面上。省下反复写接口和界面的时间，我就能多拿几组现场图片，看看拟合稳不稳、标定误差有多大、换一批图还能不能匹配。[AI 辅助编写算子指南](docs/ai-assisted-development.md)

## English

VisionForge is a visual machine vision workbench for Windows x64. Connect image inputs, detection and measurement nodes, inspect intermediate results, and run your project from the desktop, a script or a host application.

[Download 0.7.10 for Windows x64](https://github.com/martinmack233/VisionForge/releases/download/v0.7.10/VisionForge-0.7.10-win-x64.zip) · [SHA-256 and release notes](https://github.com/martinmack233/VisionForge/releases/tag/v0.7.10) · [Quick start](docs/quick-start.md) · [Build from source](source/README.md)

Extract the full archive and launch `VisionForge.exe`. On first launch choose **Go to home → Open practice copy**. Press **F5** or click **Run**. Look for the count under **Results** and the last run decision at the bottom. In **Parameters**, change the minimum area from 100 to 2000, then back to 100. Run after each edit. Expect **3 / OK → 1 / NG → 3 / OK**. Each copy is independent. **F6** only runs part of a workflow. Treat `UNKNOWN` as unresolved.

The portable build includes the .NET runtime and CPU inference for compatible ONNX models. Supply your own model. Training uses a separate YOLOStudio and Python environment. Camera drivers and vendor SDKs are optional. Validate calibration, accuracy and timing on your equipment before deployment.

### Inspect a result and find an operator

After running the workflow, select **Measure parts** in **Operator results** and choose **BlobResults**. The two boxes mark the components detected in this image. You can select **Grayscale** or **Segment parts** in the same list to inspect an earlier step.

![Operator results in the English editor, with two detected parts outlined](docs/images/operator-results-en.png)

Type `closing` in the toolbox. The **Morphology** card shows the matching parameter. Add the node and choose **Closing** in its parameters to apply the operation.

![English toolbox search for closing, showing the Morphology operator and its operation hint](docs/images/toolbox-search-en.png)

Use Console for batch inspection, RuntimeHost for TCP/JSON integration, or implement `IExecutableNode` for a custom .NET operator. [Developer guide](docs/integration.md) · [C# plugin example](examples/dotnet-brightness/) · [Source snapshot](source/)

**A note from the developer.** I built VisionForge as a solo developer working with Codex. I already use most of its algorithms in real projects, including geometric fitting, intrinsic and extrinsic camera calibration, and template matching. I made this tool for developers working on small-scale vision projects and for students getting started with machine vision, so they can build an inspection workflow from existing operators and spend less time and money developing algorithms from scratch. What helps me most is being able to bring a coding agent into the development process. Once I define a new operator’s inputs and outputs, the agent can build its backend, add the interfaces, and wire its settings and results into the UI. That leaves me more time to test on real images and check whether a fit is stable, how large the calibration error is, and whether a template still matches on the next batch of images.
