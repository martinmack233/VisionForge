# OCR · 中文、英文与混排

在 **方案示例 → 字符与条码** 搜索 **OCR**，选中本例后点击「一键运行」。也可把本目录复制到可写位置，打开 `project.json` 后按 F5。

![同一张合成图的三行文字](preview.png)

| 原图区域 | OCR 节点 ID / 语言 | 对应文本输出 |
|---|---|---|
| 上排 | `ocr` / `chi_sim+eng` | `text` → 产品编号 A0123 |
| 中排 | `ocr-zh` / `chi_sim` | `text-zh` → 产品编号 |
| 下排 | `ocr-en` / `eng` | `text-en` → VISION 12345 |

1. 点击“一键运行”，会创建可写副本。
2. 在画布选择 ocr、ocr-zh、ocr-en，查看参数中的语言和原图像素 ROI。选择 Result 查看置信度和识别框。
3. 分别选择 text、text-zh、text-en 查看三行文字。Excel 节点的 Path 指向副本 outputs 目录中的工作簿。

在副本中选 ocr-en，把 ROI 的 Y 从 442 改为 12，语言改为“简体中文＋英文”，应用后按 F5。另外两路仍使用各自的 ROI。

Excel 记录混排行的文字、数值置信度和源图路径。三路完整结果可各自在流程中查看。样图为自制的 Mono8 合成标签，用于学习操作。运行需要发行包内的 `eng.traineddata` 和 `chi_sim.traineddata`，无需联网、Python、相机或 YOLO 模型。

## English quick start

In **Examples → Text and barcodes**, search for **OCR** and select **OCR: Chinese, English, and mixed text**. Choose **Quick run**. The table lists the node IDs, language packs, and expected strings for the three regions, from top to bottom. Inspect each OCR node's `Result` for its boxes and confidence. Open the workbook path from the Excel node to see the mixed line, its numeric confidence, and the image path. The example uses offline Tesseract with the bundled English and Simplified Chinese data.
