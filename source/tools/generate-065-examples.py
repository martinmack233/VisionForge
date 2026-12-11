"""Generate the synthetic 0.6.5 examples. Pillow and a local CJK font are only needed for regeneration."""
from argparse import ArgumentParser
from hashlib import sha256
import json
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont


def node(name, kind, **parameters):
    return dict(NodeId=name, NodeTypeId=kind, Name=kind, Parameters=parameters, PluginVersion="1.0.0", IsEnabled=True)


def edge(source, out_port, target, in_port):
    return dict(SourceNodeId=source, SourcePort=out_port, TargetNodeId=target, TargetPort=in_port)


def check(node_id, port, expected, property_name=""):
    return dict(NodeId=node_id, Port=port, Expected=expected, Property=property_name)


def example(root, slug, identity, title, description, image, nodes, edges, expected, input_name=None, *,
            category="传统视觉检测", tags=None, guide=None, readme=None):
    folder = root / slug
    folder.mkdir(parents=True, exist_ok=False)
    if input_name:
        image.save(folder / input_name)
    preview = image.copy()
    preview.thumbnail((480, 230))
    preview.save(folder / "preview.png")
    (folder / "project.json").write_text(json.dumps(dict(SchemaVersion=3, ProjectId=identity, ProjectName=title,
        Nodes=nodes, Connections=edges, ROI=[], TemplateResources=[], AlgorithmVersion={}, AiProject=None),
        ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n")
    (folder / "README.md").write_text(readme or f"# {title}\n\n{description}\n\n图片及图案为自制合成资源。样例写入工程副本的 outputs 目录。\n",
        encoding="utf-8", newline="\n")
    hashes = {p.name: sha256(p.read_bytes()).hexdigest() for p in folder.iterdir()}
    (folder / "manifest.json").write_text(json.dumps(dict(SchemaVersion=1, Id=slug, Name=title, Category=category,
        Description=description, Difficulty="基础", Tags=tags or ["离线", "0.6.5"],
        Project="project.json", Preview="preview.png", Expected=expected, Files=hashes,
        **(guide or {"Instructions": description})), ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8", newline="\n")


def roundtrip(root):
    image = Image.new("RGB", (320, 192))
    draw = ImageDraw.Draw(image)
    for y in range(0, 192, 32):
        for x in range(0, 320, 32):
            draw.rectangle((x, y, x + 31, y + 31), fill="#D8562A" if (x // 32 + y // 32) % 2 == 0 else "#2398DF")
    example(root, "image-management-roundtrip", "4bcbf351-2434-4655-83de-d8328435d025", "图像管理 · 彩色棋盘格往返",
        "生成 RGB8 棋盘格并显示，保存 PNG 后用实际输出路径重新读取。打开生成图和回读结果，在坐标 (0,0) 与 (32,0) 查看 RGB 通道。再次运行会保留原文件。",
        image, [node("generate", "GenerateImage", Width=320, Height=192, Format="RGB8", Pattern="Checkerboard",
            FirstColor="#D8562A", SecondColor="#2398DF", CellSize=32), node("display", "ImageDisplay"),
            node("save", "SaveImage", FileName="彩色棋盘"), node("read", "ImageInput", PixelFormat="RGB8")],
        [edge("generate", "Image", "display", "Image"), edge("display", "Image", "save", "Image"), edge("save", "Path", "read", "FilePath")],
        [check("save", "Saved", True), check("read", "Width", 320), check("read", "Height", 192),
         check("read", "Image", 216, "Pixel[0,0,0]"), check("read", "Image", 42, "Pixel[0,0,2]"),
         check("read", "Image", 35, "Pixel[32,0,0]"), check("read", "Image", 223, "Pixel[32,0,2]")])


def bilingual_ocr(root, font_path):
    title = "OCR · 中文、英文与混排"
    description = "同一张合成标签，用三个 ROI 分别识别纯中文、英文数字和中英混排。结果可在节点中查看，混排行导出 Excel。"
    instructions = "1. 点击“一键运行”，会创建可写副本。\n2. 在画布选择 ocr、ocr-zh、ocr-en，查看参数中的语言和原图像素 ROI。选择 Result 查看置信度和识别框。\n3. 分别选择 text、text-zh、text-en 查看三行文字。Excel 节点的 Path 指向副本 outputs 目录中的工作簿。"
    flow = "原图 → 三路 OCR（混排、中文、英文）→ 三个文本结果；混排行 → Excel。"
    goals = "用同一原图比较三种语言设置，区分可显示的 Text 与包含置信度和识别框的 Result。"
    expected_summary = "从上到下：产品编号 A0123、产品编号、VISION 12345。Excel 保存混排行与源图路径，并以数值写入置信度。"
    try_it = "在副本中选 ocr-en，把 ROI 的 Y 从 442 改为 12，语言改为“简体中文＋英文”，应用后按 F5。另外两路仍使用各自的 ROI。"
    verification = "使用随包离线 Tesseract 与 eng、chi_sim。示例核对三路识别文本和单行 Excel 写入。"
    font = ImageFont.truetype(str(font_path), 105)
    row_height = 215
    lines = [
        ("ocr", "text", "chi_sim+eng", "产品编号 A0123"),
        ("ocr-zh", "text-zh", "chi_sim", "产品编号"),
        ("ocr-en", "text-en", "eng", "VISION 12345"),
    ]
    image = Image.new("L", (940, row_height * len(lines)), 255)
    draw = ImageDraw.Draw(image)
    nodes = [node("read", "ImageInput", Path="产品编号.png", PixelFormat="Mono8")]
    edges, expected = [], []
    for index, (ocr_id, text_id, language, text) in enumerate(lines):
        top = index * row_height
        if index == 0:
            # Leave clearance for the existing Chinese-only crop of the mixed line.
            chinese, serial = text.split(" ", 1)
            draw.text((56, top + 36), chinese, font=font, fill=0)
            draw.text((535, top + 36), serial, font=font, fill=0)
        else:
            draw.text((56, top + 36), text, font=font, fill=0)
            draw.line((25, top - 1, 891, top - 1), fill=210)
        nodes += [node(ocr_id, "OCR", Language=language, Segmentation="SingleLine", UseRoi=True,
                       RoiX=25, RoiY=top + 12, RoiWidth=866, RoiHeight=188), node(text_id, "TextDisplay")]
        edges += [edge("read", "Image", ocr_id, "Image"), edge(ocr_id, "Text", text_id, "String")]
        expected += [check(ocr_id, "Success", True), check(text_id, "Text", text)]

    nodes.append(node("excel", "GenerateExcel", FileName="识别记录", SheetName="识别结果",
                      Fields="Index,Text,Confidence,ImagePath"))
    edges += [edge("ocr", "Result", "excel", "OCR"), edge("read", "SourcePath", "excel", "ImagePath")]
    expected += [check("excel", "Saved", True), check("excel", "RowCount", 1)]
    notes = f"""# {title}

在 **方案示例 → 字符与条码** 搜索 **OCR**，选中本例后点击「一键运行」。也可把本目录复制到可写位置，打开 `project.json` 后按 F5。

![同一张合成图的三行文字](preview.png)

| 原图区域 | OCR 节点 ID / 语言 | 对应文本输出 |
|---|---|---|
| 上排 | `ocr` / `chi_sim+eng` | `text` → 产品编号 A0123 |
| 中排 | `ocr-zh` / `chi_sim` | `text-zh` → 产品编号 |
| 下排 | `ocr-en` / `eng` | `text-en` → VISION 12345 |

{instructions}

{try_it}

Excel 记录混排行的文字、数值置信度和源图路径。三路完整结果可各自在流程中查看。样图为自制的 Mono8 合成标签，用于学习操作。运行需要发行包内的 `eng.traineddata` 和 `chi_sim.traineddata`，无需联网、Python、相机或 YOLO 模型。

## English quick start

In **Examples → Text and barcodes**, search for **OCR** and select **OCR: Chinese, English, and mixed text**. Choose **Quick run**. The table lists the node IDs, language packs, and expected strings for the three regions, from top to bottom. Inspect each OCR node's `Result` for its boxes and confidence. Open the workbook path from the Excel node to see the mixed line, its numeric confidence, and the image path. The example uses offline Tesseract with the bundled English and Simplified Chinese data.
"""
    example(root, "ocr-chinese-excel", "096f7d33-bfe9-4481-ad2e-0f9f41ef89f8", title, description,
            image, nodes, edges, expected, input_name="产品编号.png", category="字符与条码",
            tags=["OCR", "离线", "中英文", "Excel"],
            guide=dict(Instructions=instructions, Flow=flow, LearningGoals=goals, ExpectedSummary=expected_summary,
                       TryIt=try_it, Verification=verification), readme=notes)


if __name__ == "__main__":
    cli = ArgumentParser(description=__doc__)
    cli.add_argument("destination", type=Path)
    cli.add_argument("--font", required=True, type=Path)
    args = cli.parse_args()
    roundtrip(args.destination)
    bilingual_ocr(args.destination, args.font)
