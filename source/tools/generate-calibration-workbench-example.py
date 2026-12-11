"""Generate only synthetic board pictures and pose fixtures for the offline calibration workbench."""
from pathlib import Path
import argparse
import json

import cv2
import numpy as np

BOARDS = (
    ("checker-11x8", "Chessboard", 11, 8, 10.0),
    ("checker-9x6", "Chessboard", 9, 6, 14.0),
    ("symmetric-7x5", "SymmetricCircles", 7, 5, 16.0),
    ("asymmetric-5x8", "AsymmetricCircles", 5, 8, 10.0),
)
WIDTH, HEIGHT = 960, 720
K = np.array([[1110., 0., 478.], [0., 1095., 361.], [0., 0., 1.]])
D = np.array([-.064, .013, .0008, -.0004, 0.])
XY = np.stack(np.meshgrid(np.arange(WIDTH), np.arange(HEIGHT)), axis=-1).astype(np.float32)
DISTORTED_TO_IDEAL = cv2.undistortPoints(XY.reshape(-1, 1, 2), K, D, P=K).reshape(HEIGHT, WIDTH, 2)


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def rigid(rvec, t):
    pose = np.eye(4)
    pose[:3, :3] = cv2.Rodrigues(np.asarray(rvec, dtype=float))[0]
    pose[:3, 3] = t
    return pose


def write_eye_in_hand_poses(directory):
    review = json.loads((directory / "review.json").read_text(encoding="utf-8"))
    original = json.loads((directory / "poses.json").read_text(encoding="utf-8"))
    base_from_static_camera = np.array(review["expectedBaseFromCamera"])
    original_end_from_board = rigid([.18, -.22, .14], [.042, .012, .089])
    end_from_camera = rigid([-.14, .26, -.16], [.033, .07, .12])
    base_from_board = rigid([.08, .13, -.16], [.31, .21, .41])
    inverse_direction = review["matrixDirection"] == "EndFromBase"
    millimetres = review["lengthUnit"] == "Millimetres"
    tcp = review["endKind"] == "FixedTcp"
    samples = []
    for row in original["samples"]:
        robot_pose = np.array(row["matrix"])
        if millimetres:
            robot_pose[:3, 3] *= .001
        if inverse_direction:
            robot_pose = np.linalg.inv(robot_pose)
        camera_from_board = np.linalg.inv(base_from_static_camera) @ robot_pose @ original_end_from_board
        pose = base_from_board @ np.linalg.inv(camera_from_board) @ np.linalg.inv(end_from_camera)
        if inverse_direction:
            pose = np.linalg.inv(pose)
        if millimetres:
            pose[:3, 3] *= 1000
        samples.append({"image": row["image"], "matrix": pose.tolist(), "source": "VisionForge synthetic offline fixture"})
    write_json(directory / "poses-eye-in-hand.json", {
        "format_version": 1, "matrix_direction": "end_T_base" if inverse_direction else "base_T_end",
        "translation_unit": "mm" if millimetres else "m", "base_frame": "base",
        "end_kind": "fixed_tcp" if tcp else "flange", "end_frame": "fixed_tcp" if tcp else "flange",
        "matrix_layout": "row-major 4x4; translation in last column; last row [0,0,0,1]", "samples": samples,
    })


def generate(root, tag, kind, cols, rows, pitch):
    directory = root / tag
    directory.mkdir(parents=True, exist_ok=True)
    kind_asymmetric = kind == "AsymmetricCircles"
    points = np.array([[(2*x+y%2 if kind_asymmetric else x)*pitch, y*pitch, 0]
                       for y in range(rows) for x in range(cols)], dtype=float)
    step = int(pitch * 8)
    margin = 2 * step
    extent_x, extent_y = (points.max(axis=0)[:2] * 8).astype(int)
    board = np.full((extent_y + margin * 2 + 1, extent_x + margin * 2 + 1), 249, dtype=np.uint8)
    if kind == "Chessboard":
        for y in range(rows + 1):
            for x in range(cols + 1):
                if (x+y) % 2 == 0:
                    a = (margin + (x-1)*step, margin + (y-1)*step)
                    b = (a[0]+step-1, a[1]+step-1)
                    cv2.rectangle(board, a, b, 12, -1)
    else:
        for x, y, _ in points:
            cv2.circle(board, (margin+int(x*8), margin+int(y*8)), round(step*(.32 if kind_asymmetric else .23)), 12, -1, cv2.LINE_AA)
    # Gray, non-circular marker outside the feature pattern makes the physical corner identifiable.
    marker = np.array([[margin-step, margin-int(1.5*step)], [margin-step//2, margin-int(1.5*step)],
                       [margin-step, margin-int(1.15*step)]], np.int32)
    cv2.fillConvexPoly(board, marker, 155)
    base_from_camera = rigid([.10, -.18, .36], [.32, -.19, .52])
    end_from_board = rigid([.18, -.22, .14], [.042, .012, .089])
    rng = np.random.default_rng(6465)
    poses, reviews = [], []
    board_center = points.max(axis=0) * .5
    for i in range(12):
        rvec = np.array([-.48 + (i % 4)*.29, -.48 + (i % 3)*.45, -.37 + (i % 5)*.17])
        if i in (3, 7, 11):
            rvec[2] += 2.78
        centre = np.array([rng.uniform(-.102, .102), rng.uniform(-.069, .069), rng.uniform(.43, .65)])
        rotation = cv2.Rodrigues(rvec)[0]
        t = centre - rotation @ (board_center * .001)
        camera_from_board = rigid(rvec, t)
        base_from_end = base_from_camera @ camera_from_board @ np.linalg.inv(end_from_board)
        a = K @ np.column_stack((rotation[:, 0]*.000125, rotation[:, 1]*.000125, t))
        a[:, 2] -= margin * (a[:, 0] + a[:, 1])
        undistorted = cv2.warpPerspective(board, a, (WIDTH, HEIGHT), flags=cv2.INTER_LINEAR, borderValue=190)
        photo = cv2.remap(undistorted, DISTORTED_TO_IDEAL, None, cv2.INTER_LINEAR, borderValue=190)
        photo = cv2.GaussianBlur(photo, (3,3), .55)
        name = f"view-{i+1:02}.png"
        if not cv2.imwrite(str(directory / name), photo):
            raise RuntimeError(name)
        truth = cv2.projectPoints(points*.001, rvec, t, K, D)[0].reshape(-1, 2)
        if kind == "Chessboard":
            found, detected = cv2.findChessboardCorners(photo, (cols,rows), cv2.CALIB_CB_ADAPTIVE_THRESH|cv2.CALIB_CB_NORMALIZE_IMAGE)
        else:
            mode = cv2.CALIB_CB_ASYMMETRIC_GRID if kind_asymmetric else cv2.CALIB_CB_SYMMETRIC_GRID
            found, detected = cv2.findCirclesGrid(photo, (cols,rows), flags=mode|cv2.CALIB_CB_CLUSTERING)
            if not found:
                found, detected = cv2.findCirclesGrid(photo, (cols,rows), flags=mode)
        if not found:
            raise RuntimeError(f"Designed pattern not found: {tag}/{name}")
        pose = base_from_end.copy()
        if kind_asymmetric:
            pose = np.linalg.inv(pose)
            pose[:3, 3] *= 1000
        poses.append({"image": name, "matrix": pose.tolist()})
        reviews.append({"image": name, "origin": [float(v) for v in truth[0]],
                        "group": "Validation" if i in (2, 7, 10, 11) else "Fit"})
    write_json(directory / "poses.json", {"samples": poses})
    write_json(directory / "review.json", {"board": {"Kind": kind, "Columns": cols, "Rows": rows, "SquareSize": pitch},
         "matrixDirection": "EndFromBase" if kind_asymmetric else "BaseFromEnd",
         "lengthUnit": "Millimetres" if kind_asymmetric else "Metres", "endKind": "FixedTcp" if kind_asymmetric else "Flange",
         "samples": reviews, "expectedBaseFromCamera": base_from_camera.tolist()})
    write_eye_in_hand_poses(directory)
    write_json(directory / "intrinsics.json", {"SchemaVersion":1, "Model":"opencv-pinhole-k1-k2-p1-p2-k3",
        "Width":WIDTH,"Height":HEIGHT,"Fx":K[0,0],"Fy":K[1,1],"Cx":K[0,2],"Cy":K[1,2],"Distortion":D.tolist(),
        "Conditions":{"Camera":"Synthetic pinhole", "Lens":"Synthetic lens", "CaptureNotes":"960x720, original geometry, mild synthetic radial and tangential distortion"}})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="New or empty directory for generated assets")
    args = parser.parse_args()
    if args.output.exists() and any(args.output.iterdir()):
        parser.error("Choose a new or empty output directory.")
    for board in BOARDS:
        generate(args.output, *board)
