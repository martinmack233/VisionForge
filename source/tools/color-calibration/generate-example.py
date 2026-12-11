"""Generate original CC0 synthetic fixtures with Python's standard library."""
import argparse
import hashlib
import json
from pathlib import Path
import struct
import zlib


MATRIX = ((.91, .06, .03), (.04, .93, .03), (.08, .02, .90))
WIDTH, HEIGHT = 600, 400
SOURCE = "VisionForge synthetic arithmetic fixture, not a physical color reference"


def write_json(path, document):
    path.write_text(json.dumps(document, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def write_png(path, rows, width, height):
    def chunk(name, data):
        return struct.pack(">I", len(data)) + name + data + struct.pack(">I", zlib.crc32(name + data))

    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    scanlines = b"".join(b"\0" + row for row in rows)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) + chunk(b"IDAT", zlib.compress(scanlines)) + chunk(b"IEND", b""))


def decode(value):
    value /= 255
    return value / 12.92 if value <= .04045 else ((value + .055) / 1.055) ** 2.4


def encode(value):
    value = max(0, min(1, value))
    return (12.92 * value if value <= .0031308 else 1.055 * value ** (1 / 2.4) - .055) * 255


def chart(directory, image_name, reference_name, phase):
    patches = [
        tuple(32 + (index * step + seed + phase * offset) % 183 for step, seed, offset in
              ((37, 11, 17), (71, 83, 31), (53, 29, 73)))
        for index in range(24)
    ]
    rows = [bytearray(bytes((18, 18, 18)) * WIDTH) for _ in range(HEIGHT)]
    for index, patch in enumerate(patches):
        x = (index % 6) * 100 + 13
        y = (index // 6) * 100 + 13
        for row in rows[y:y + 74]:
            row[x * 3:(x + 74) * 3] = bytes(patch) * 74
    write_png(directory / image_name, rows, WIDTH, HEIGHT)
    targets = [[encode(sum(coefficient * decode(value) for coefficient, value in zip(row, patch)))
                for row in MATRIX] for patch in patches]
    write_json(directory / reference_name, {
        "schema_version": 1,
        "source": SOURCE + f", phase {phase}",
        "redistribution": "CC0-1.0 synthetic values; original work",
        "encoding": "sRGB8",
        "patches": targets,
    })


def make_example(directory):
    directory.mkdir(parents=True, exist_ok=False)
    chart(directory, "chart.png", "reference-fit.json", 0)
    chart(directory, "chart-independent.png", "reference-independent.json", 1)
    calibration = directory / "calibration.ccm.json"
    write_json(calibration, {
        "format": "visionforge.ccm",
        "schema_version": 1,
        "matrix_convention": "linear-srgb-column-to-linear-srgb",
        "matrix": MATRIX,
        "reference_source": SOURCE,
        "reference_redistribution": "CC0-1.0 synthetic values; original work",
        "preserve_white_balance": True,
    })

    def node(node_id, kind, parameters):
        return {"NodeId": node_id, "NodeTypeId": kind, "Name": kind,
                "Parameters": parameters, "PluginVersion": "1.0.0"}

    def link(source, output, target, port):
        return {"SourceNodeId": source, "SourcePort": output, "TargetNodeId": target, "TargetPort": port}

    title = "24 色校准与线性 sRGB CCM"
    write_json(directory / "project.json", {
        "SchemaVersion": 1,
        "ProjectId": "78e4057f-d3f6-4670-a0ab-0456df55b6b3",
        "ProjectName": title,
        "Nodes": [
            node("input", "ImageInput", {"Path": "chart.png", "PixelFormat": "BGR8"}),
            node("ccm", "LoadColorCalibration", {"Path": calibration.name,
                                                "ExpectedSha256": hashlib.sha256(calibration.read_bytes()).hexdigest()}),
            node("apply", "ColorCorrection", {}),
            node("display", "ImageDisplay", {}),
        ],
        "Connections": [link("input", "Image", "apply", "Image"),
                        link("ccm", "Calibration", "apply", "Calibration"),
                        link("apply", "CorrectedImage", "display", "Image")],
        "ROI": [], "TemplateResources": [], "AlgorithmVersion": {},
    })
    instructions = "复制后直接运行已知 CCM。也可在颜色校准页打开 chart.png 和 reference-fit.json，按顺时针标定四角并查看 24 个采样结果。"
    (directory / "README.md").write_text(
        f"# {title}\n\n{instructions}\n\n"
        "四角原图像素使用约 (1,1)、(598,1)、(598,398)、(1,398)，采样框 24 px。"
        "所有图片及参考值均为原始合成资源（CC0），没有复制实体色卡参考值。"
        "reference-independent.json 与 chart-independent.png 是独立验证，不参与拟合。"
        "工程资源 calibration.ccm.json 为用于验证校正方向的已知变换。\n",
        encoding="utf-8",
    )
    write_json(directory / "manifest.json", {
        "SchemaVersion": 1, "Id": "calibration-color", "Name": title, "Category": "校准",
        "Description": "用自制的 24 色图与已知矩阵检查颜色校正和引用搬移。",
        "Difficulty": "基础", "Tags": ["CCM", "颜色校正"], "Project": "project.json", "Preview": "chart.png",
        "Instructions": instructions, "Verification": "CorrectedImage 为 600×400 BGR8，坐标不变。",
        "ExternalDependencies": [], "RequiresExplicitCommunication": False,
        "Expected": [{"NodeId": "apply", "Port": "CorrectedImage", "Property": "Width", "Expected": WIDTH, "Tolerance": 0}],
        "CommunicationExpected": [], "Cases": [],
        "Files": {path.name: hashlib.sha256(path.read_bytes()).hexdigest().upper() for path in sorted(directory.iterdir())},
    })


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    make_example(parser.parse_args().output)
