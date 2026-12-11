# 视构 VisionForge

VisionForge 是面向 Windows x64 的工业视觉工作台。你可以在桌面编辑器里把图像输入、预处理、定位、测量和判定连成一条流程，逐步查看结果；调试完成后，同一份工程可以从命令行运行，也可以由上位机调用。第一次试用只需示例图片，无需连接相机或机械臂。

[Windows 发行下载](https://github.com/martinmack233/VisionForge/releases) · [图文快速开始](docs/quick-start.md) · [开发者接入](docs/integration.md) · [English](#english)

## 开发者的话

VisionForge 是我一个人和 Codex 一起写出来的。里面的大部分算法，我已经用在了实际项目里，包括几何拟合、相机内外参标定和模板匹配。我做这个工具，主要是想让做轻量级视觉项目的开发者和刚接触机器视觉的学生都能用现成的算子搭起检测流程，少花一些从头开发算法的时间和费用。

对我来说，最方便的是可以让 Codex 这样的编程智能体直接参与开发。要加一个新算子，我先说清楚它接收什么、要输出什么，再让智能体搭好后端代码框架、补上接口，并把参数设置和结果预览接到前端界面上。省下反复写接口和界面的时间，我就能多拿几组现场图片，看看拟合稳不稳、标定误差有多大、换一批图还能不能匹配。[AI 辅助编写算子指南](docs/ai-assisted-development.md)

## 五分钟跑通一个检测流程

1. 在 [Releases](https://github.com/martinmack233/VisionForge/releases) 下载 Windows x64 便携 ZIP 和对应的 SHA256 文件。完整解压 ZIP，运行 `VisionForge.exe`。便携包自带 .NET 运行时。
2. 打开 **方案示例 → 从第 1 课开始 → 一键运行**。程序会创建一份可编辑副本。第一课的结果图会叠加三个目标框，可以对照图像和输出列表检查结果。
3. 继续打开「矩形裁切」课，查看裁出的 **80 × 60** 局部图；修改裁切参数，点击「应用」，再按 **F5** 重跑当前副本。要看多个目标如何分别处理，可以打开「逐项循环」课。[五个入门案例及预期输出](docs/quick-start.md)

![逐项检测示例：编辑器中的节点流程与检测结果](docs/images/foreach-inspection.png)

## 0.6.7 的编辑器与标定操作

以下操作适用于 **0.6.7**。在「设置 → 关于」查看已安装版本。[v0.6.7 Windows 下载与 SHA256](https://github.com/martinmack233/VisionForge/releases/tag/v0.6.7) · [标定操作指南](source/docs/视觉标定现场操作.md)

| 你想做什么 | 在 0.6.7 中怎么做 |
| --- | --- |
| 找开运算、闭运算等常用操作 | 在工具箱输入 `闭运算`、`closing` 或 `形态学 close`，搜索结果会提示「形态学处理 → 形态学操作 → 闭运算」。添加节点后按提示选择操作。也可以用 `高斯 blur` 查找高斯滤波。 |
| 看某一步改变了哪些像素 | 运行一次流程，在图像旁的「算子结果」列表依次选择原图、滤波和阈值节点。若节点有多个输出，可切换端口查看本次运行保留的结果。 |
| 做完内参后继续做外参 | 在「工作区 → 视觉标定」完成内参求解，点击「使用此内参，继续外参标定」。按现场安装选择「眼在手外」或「眼在手上」，再配对照片和机器人位姿。 |
| 判断 TCP 偏移要不要填 | 控制器已经给出工具 TCP 实际位姿时，选「固定 TCP」；控制器给出法兰位姿、且需要换算到工具点时，再录入工具相对法兰的偏移。 |

三维手眼标定需要采到绕两个非平行轴旋转的有效姿态。末端只能绕竖直轴旋转的四轴工位，增加同方向照片无法满足这项条件。棋盘格按**内角点**填写行列；对称和非对称圆点板按各自的点阵几何填写。标定精度应使用独立的现场样本验证。

## 检测与部署能力

| 任务 | 可用功能 |
| --- | --- |
| 预处理、定位与测量 | 滤波、阈值、形态学、边缘、轮廓、Blob、模板匹配、卡尺和几何测量。可裁切或旋转 ROI，并将局部检测结果映射回原图。 |
| 多目标检测 | 将检测结果组织成集合，按面积等字段筛选、排序，再用 ForEach 为每个目标执行同一段检测流程。 |
| 字符与条码 | 离线识别英文、简体中文和中英混排文本，也可读取条码和二维码。可以先裁出标签区域，再把识别值传给判定或导出节点。 |
| 图像来源与设备 | 从本地图片或文件夹虚拟相机运行。实体相机按型号配置驱动和 SDK；机器人位姿可来自控制器导出记录或已配置的 ROS 2 接口。 |
| 可选 AI 工作区 | 配置 YOLOStudio 与相应 Python 环境后，可进行标注、训练和模型部署。工程中的 YOLO 节点支持兼容的 ONNX 模型和 CPU 推理。 |

## 从桌面调试到上位机调用

- **脚本与批处理**：用 Console 执行保存的工程，读取节点摘要和业务判定。例如在发行包目录运行 `.\VisionPlatform.Console.exe run .\Examples\beginner-05-loop\project.json`。[命令行示例](docs/integration.md)
- **上位机控制**：通过 RuntimeHost 的 TCP/JSON 接口加载工程、启动或取消运行、查询状态并读取结果。工程内部与 PLC 或仪器交换业务数据时，可使用 TCP、串口或 Modbus TCP/RTU 节点。[通信接入说明](docs/integration.md#communication)
- **扩展算法**：在 .NET 程序中复用运行时，或实现 `IExecutableNode` 添加自定义算子。仓库中的亮像素统计示例展示了图像输入、参数和数值输出的完整关系。[可编译的 C# 示例](examples/dotnet-brightness/) · [AI 辅助编写算子指南](docs/ai-assisted-development.md)

公开源码快照位于 [source/](source/)，快照版本可查 [Version.props](source/build/Version.props)。从源码构建前请查看快照内的 [构建说明](source/README.md)。发行包中的第三方组件和可选厂商 SDK 按各自许可使用。[第三方许可资料](source/licenses/)

## English

VisionForge is a Windows x64 machine vision workbench. Build a workflow in the visual editor, inspect intermediate images and measurements, then run the saved project from the command line or a supervisory application.

**A note from the developer.** I built VisionForge as a solo developer working with Codex. I already use most of its algorithms in real projects, including geometric fitting, intrinsic and extrinsic camera calibration, and template matching. I made this tool for developers working on small-scale vision projects and for students getting started with machine vision, so they can build an inspection workflow from existing operators and spend less time and money developing algorithms from scratch. What helps me most is being able to bring a coding agent into the development process. Once I define a new operator’s inputs and outputs, the agent can build its backend, add the interfaces, and wire its settings and results into the UI. That leaves me more time to test on real images and check whether a fit is stable, how large the calibration error is, and whether a template still matches on the next batch of images.

**First run.** Download the Windows x64 ZIP, extract the entire archive, and start `VisionForge.exe`. Open **Examples → Start with Lesson 1 → Run**. The first lesson draws three boxes on the result image. Apply a parameter change and press **F5** to run your edited copy. [Windows releases](https://github.com/martinmack233/VisionForge/releases) · [Quick start with screenshots](docs/quick-start.md)

**In 0.6.7**, type `closing` to find Morphology and its Closing setting. After a run, select a node in **Operator results** to inspect its output. The calibration workbench can carry a solved intrinsic calibration into eye-to-hand or eye-in-hand calibration. Both 3D hand–eye modes require motion about two non-parallel rotation axes. Check the release tag when downloading a build.

### Inspect a result and find an operator

After running the workflow, select **Measure parts** in **Operator results** and choose **BlobResults**. The two boxes mark the components detected in this image. You can select **Grayscale** or **Segment parts** in the same list to inspect an earlier step.

![Operator results in the English editor, with two detected parts outlined](docs/images/operator-results-en.png)

Type `closing` in the toolbox. The **Morphology** card shows the matching parameter. Add the node and choose **Closing** in its parameters to apply the operation.

![English toolbox search for closing, showing the Morphology operator and its operation hint](docs/images/toolbox-search-en.png)

Use Console for batch inspection, RuntimeHost for TCP/JSON integration, or implement `IExecutableNode` for a custom .NET operator. [Developer guide](docs/integration.md) · [C# plugin example](examples/dotnet-brightness/) · [Source snapshot](source/)
