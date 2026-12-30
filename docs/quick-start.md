# 五分钟跑通一次检测 | Quick start

## 下载并校验

下载 [Windows x64 便携版](https://github.com/martinmack233/VisionForge/releases/download/v0.7.10/VisionForge-0.7.10-win-x64.zip) 和 [SHA-256 校验文件](https://github.com/martinmack233/VisionForge/releases/download/v0.7.10/VisionForge-0.7.10-win-x64.zip.sha256)，将两个文件放在同一目录。在此目录打开 PowerShell，运行下面的命令。结果为 `True` 后将 ZIP 完整解压到新目录，双击 `VisionForge.exe`。GitHub 自动生成的 Source code 压缩包用于阅读源码。

```powershell
$file = 'VisionForge-0.7.10-win-x64.zip'
$expected = ((Get-Content "$file.sha256" -Raw) -split '\s+')[0]
(Get-FileHash $file -Algorithm SHA256).Hash -eq $expected
```

Download both files to the same folder and run the hash check above. After it returns `True`, extract the full ZIP and start `VisionForge.exe`. The runtime is included.

## 第一条流程

第一次出现「首次配置与部署诊断」时点 **进入首页**。无需先检查设备或配置 AI。已在主窗口时，点左侧「首页」。

1. 点 **打开亮块练习副本**。VF 会把合成图和工程放入默认工程目录下独立的 `VF-Practice-…` 文件夹，并选中「筛选亮块」。
2. 点蓝色 **运行 F5** 或按 F5。左下「算子结果」里点「筛选亮块」，右边「结果 → 当前节点输出 → 数值」找 **目标数量**（`BlobCount`）。看不到时往下滚动。图中红框标出被保留的亮块。底栏显示「最近运行判定」。
3. 切到右侧 **参数**，确认节点名是「筛选亮块」。只改 **最小面积**，保持阈值 180。每改一次都点「运行 F5」。若键盘快捷键没有响应，可直接点工具栏的运行按钮。
4. 对照下表，改回 100 并重跑后按 Ctrl+S。重新进入首页可以从最近工程打开保存的副本。

**想手动找工程？** 打开解压目录，把 `docs\VF-AI\demo` 整个文件夹复制到自己的可写目录。按 Ctrl+O，把副本里 `project.json` 的完整路径粘到「文件名」后打开。文件选择框默认可能停在工程目录。要让输入图能随工程加载，请保留同目录的 `input.png`。截图来自早期版本，按钮位置以文字步骤为准。

| 最小面积 | 目标数量 | 判定 | 观察 |
| --- | --- | --- | --- |
| 100 | 3 | OK | 三个亮块都保留 |
| 2000 | 1 | NG | 只剩最大的亮块 |
| 100 | 3 | OK | 恢复原始参数 |

![三个亮块、面积参数及检测框](../source/docs/images/Portable/portable-example.png)

Choose **Go to home → Open practice copy**, then **Run F5**. In the results list select the bright-object filter. Read the count on the right and the decision at the bottom. Change the minimum area in **Parameters** and rerun each time. To open the example manually, copy the whole `docs\VF-AI\demo` folder and open the copy of `project.json` with Ctrl+O.

## 接着试试五个内置案例

在「方案示例」选择「从第 1 课开始 → 一键运行」。如果第 1 课只显示原图，点左下「算子结果」里的第 ③ 个节点看目标框。这一课只学显示，可以没有合格判定。也可以直接打开解压目录中 `Examples\beginner-*` 下的 `project.json`。每个目录都包含练习所需的图片。

Open **Examples → Start with Lesson 1 → Run**. Inspect a node's outputs after each run. These exercises demonstrate data processing. Some produce no product decision.

![示例中心与入门课程](images/example-center.png)

| 课程 | 预期输出 |
|---|---|
| 结果显示 / Result display | 图像叠加三个目标框 / Three targets shown as an overlay |
| 矩形裁切 / Rectangle crop | 局部图 80×60，坐标映射回原图 / 80×60 result with a source-coordinate transform |
| 旋转裁切 / Rotated crop | 裁出并摆正 120×60 图像 / Aligned 120×60 crop |
| 集合筛选 / Collection filtering | 4 个对象筛成 3 个，再按索引选出第 2 个 / Four items filtered to three, with the second selected |
| 逐项循环 / Per-item loop | 三个 ROI 分别输出 1、2、3 个目标 / The three ROIs yield counts of 1, 2, and 3 |

<a id="roi"></a>
## 换图、连线与裁切

1. 点「首页 → 新建工程 → 导入图像」，选择解压目录里的 `docs\VF-AI\demo\input.png`。这张灰度图为 320×240。点「新手助手」，可看到采样 76,800 点、灰度 P5–P95 为 20–220、亮部约 5.7%。点「返回」。这些值只用于核对这张练习图。
2. 保持选中「图像输入」，勾选「自动连线」，搜索 `CropImage` 并双击 **图像裁切**。确认底栏提示「已自动连接 图像输入.Image → 图像裁切.Image」。多路输入时请核对上游和目标端口。
3. 保持右侧「参数」显示 **图像裁切**。点图像上方的 **矩形 ROI**，在原图中间的亮块周围拖一个框。底栏提示「参考框尚未绑定」并预估宽高。记下这两个数字。
4. 在图像区右上角点 **ROI → 绑定 ROI 到节点**。右侧宽度和高度应更新。按 F5，左下点「图像裁切」，在「裁剪图像」`CroppedImage` 查看输出。比如底栏预估 81×61 px，结果也应为 81×61。手画大小会不同，以自己的预估值为准。裁切流程没有判定节点，显示「尚无判定输出」正常。
5. 按 Ctrl+S 保存工程 JSON，Ctrl+O 重新打开再按 F5。左下重新选「图像裁切」，核对尺寸和位置。想让下游接收局部图，连接 `CroppedImage`。要把局部结果用于原图测量或平面定位，请通过坐标变换映射回原图。

## 跑通后再试三个任务

- **交给别人运行**。在亮块练习中恢复 100，F5 确认 3 / OK，再按 Ctrl+S。从「文件 → 导出独立运行程序」导出 ZIP。点「解压并打开自测」，选一个新目录，启动后再按 F5，核对同样的数量和判定。需要继续编辑时改用[工程包](../source/docs/工程换电脑.md)。[独立运行程序详解](../source/docs/独立运行程序.md)
- **不用模型先看一次漏检**。打开「AI 工作区 → 过杀漏检分析 → 浅划伤漏检」，确认选中 P02 B，勾选案例下限 70 后回放选中，历史 OK 变为 NG。回放全部 8 张，漏检 0/4、过杀 1/4，检查 P04 A 的反光。这里运行内置斑点检测。[复查教程](../source/docs/YOLO/工件复查与流程回放.md)和[自备模型的 YOLO 教程](../source/docs/YOLO/从零配置YOLO.md)是两条独立路线。
- **不接设备练标定**。首页打开「视觉标定 → 相机内参标定」，保持 9×6 棋盘，依次载入离线示例、检测标定板、求解。应有 12 张有效图。用「使用此内参，继续外参标定」选眼在手外并载入对应示例，核对 8 张拟合、4 张验证。四轴请选择[固定相机平面练习](../source/docs/四轴平面标定.md)，选择匹配内参和 view-03.png，确认成像设置，按表录入四个 XY 拟合点和一个独立验证点。固定板模式在验证通过后才显示「手填输出 Z」。

## 运行结果与排错

| 看到什么 | 先检查哪里 |
| --- | --- |
| 节点全是成功，底栏却为 NG | 执行成功和产品合格分别显示。点「检查合格数量范围」查看数量规则。改动参数后需要重新运行。 |
| 画了框却仍在全图检测 | 确认 ROI 已绑定，检查下游接收的是原图还是裁切图。 |
| 找圆失败 | 看搜索环是否越界，检查反差和边缘点数。位置变化大的工件建议先定位。 |
| 数量为 0 或提示未配置判定 | 先检查图像来源、类别和阈值，再根据工艺要求配置判定。数量为零本身没有合格含义。 |
| F6 后整体判定仍为 UNKNOWN | F6 只调试局部。先检查通信和其他外部动作，再按 F5 运行完整工程。 |
| 没有 Python 或显卡 | 可使用普通视觉算子和内置 ONNX CPU 推理。标注、训练和外部推理再单独配置环境。 |

[升级与首检](../source/docs/0.7.10-升级与首检.md) · [四轴定位](../source/docs/四轴平面标定.md) · [YOLO](../source/docs/YOLO/从零配置YOLO.md) · [开发者接入](integration.md) · [AI 辅助开发](ai-assisted-development.md)
