# 五分钟跑通一次检测 | Quick start

## 下载并校验

下载 [Windows x64 便携版](https://github.com/martinmack233/VisionForge/releases/download/v0.7.8/VisionForge-0.7.8-win-x64.zip) 和 [SHA-256 校验文件](https://github.com/martinmack233/VisionForge/releases/download/v0.7.8/VisionForge-0.7.8-win-x64.zip.sha256)，将两个文件放在同一目录。在此目录打开 PowerShell，运行下面的命令。结果为 `True` 后将 ZIP 完整解压到新目录，双击 `VisionForge.exe`。GitHub 自动生成的 Source code 压缩包用于阅读源码。

```powershell
$file = 'VisionForge-0.7.8-win-x64.zip'
$expected = ((Get-Content "$file.sha256" -Raw) -split '\s+')[0]
(Get-FileHash $file -Algorithm SHA256).Hash -eq $expected
```

Download both files to the same folder and run the hash check above. After it returns `True`, extract the full ZIP and start `VisionForge.exe`. The runtime is included.

## 第一条流程

打开 `docs\VF-AI\demo\project.json`，按 **F5**。选中「筛选亮块」，在结果中查看 `BlobCount`。先保持阈值 180，逐次调整最小面积，应用参数后重跑。

| 最小面积 | 目标数量 | 判定 | 观察 |
| --- | --- | --- | --- |
| 100 | 3 | OK | 三个亮块都保留 |
| 2000 | 1 | NG | 只剩最大的亮块 |
| 100 | 3 | OK | 恢复原始参数 |

![三个亮块、面积参数及检测框](../source/docs/images/Portable/portable-example.png)

Open `docs\VF-AI\demo\project.json`. Press **F5** to run the full project. With the threshold at 180, change the minimum area from 100 to 2000 and back. The count should change from three to one and back to three.

## 接着试试五个内置案例

在「方案示例」选择「从第 1 课开始 → 一键运行」。也可以直接打开解压目录中 `Examples\beginner-*` 下的 `project.json`。每个目录都包含练习所需的图片。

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

1. 新建工程，导入本地图片。也可以先用解压目录里的 `docs\VF-AI\demo\input.png`。打开「新手助手」查看灰度与阈值建议。
2. 选中图像输入，勾选「自动连线」，搜索并双击 `CropImage`。有多个兼容来源时，确认上游图像和目标输入端口。
3. 在原图上画一个矩形。选中裁切节点，点击「绑定 ROI 到节点」，检查预期宽高，按 **F5**。下游图像算子需要裁切结果时，选择 `CroppedImage`。
4. 保存副本，关闭后重开，核对输入资源、框的位置和裁切尺寸。要把局部结果用于原图测量或平面定位，请通过坐标变换映射回原图。

## 运行结果与排错

| 看到什么 | 先检查哪里 |
| --- | --- |
| 画了框却仍在全图检测 | 确认 ROI 已绑定，检查下游接收的是原图还是裁切图。 |
| 找圆失败 | 看搜索环是否越界，检查反差和边缘点数。位置变化大的工件建议先定位。 |
| 数量为 0 或提示未配置判定 | 先检查图像来源、类别和阈值，再根据工艺要求配置判定。数量为零本身没有合格含义。 |
| F6 后整体判定仍为 UNKNOWN | F6 只调试局部。先检查通信和其他外部动作，再按 F5 运行完整工程。 |
| 没有 Python 或显卡 | 可使用普通视觉算子和内置 ONNX CPU 推理。标注、训练和外部推理再单独配置环境。 |

[升级与首检](../source/docs/0.7.8-升级与首检.md) · [四轴定位](../source/docs/四轴平面标定.md) · [YOLO](../source/docs/YOLO/从零配置YOLO.md) · [开发者接入](integration.md) · [AI 辅助开发](ai-assisted-development.md)
