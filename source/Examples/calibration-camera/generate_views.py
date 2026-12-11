"""Regenerate the synthetic images into a new directory. Requires NumPy and cv2."""
import argparse
from pathlib import Path

import cv2
import numpy as np


WIDTH, HEIGHT = 960, 720
K = np.array([[740.0, 0, 477.0], [0, 760.0, 361.0], [0, 0, 1.0]])
D = np.array([0.10, -0.035, 0.0013, -0.0018, 0.007])
# Euler radians, then x/y/z translation in millimetres.
VIEWS = [
    (0.02, 0.015, -0.12, -84, -54, 250),
    (0.19, -0.32, 0.05, -74, 4, 265),
    (-0.23, 0.17, 0.18, 17, -72, 265),
    (0.35, 0.23, -0.08, -29, -20, 235),
    (-0.22, -0.28, 0.24, -99, -36, 300),
    (0.27, -0.13, 0.05, 18, 26, 305),
    (-0.21, 0.29, -0.13, -5, -90, 275),
    (0.29, 0.34, 0.17, -90, 11, 270),
    (-0.15, -0.40, -0.14, 10, -35, 255),
]


def rotation(ax, ay, az):
    cx, cy, cz = np.cos([ax, ay, az])
    sx, sy, sz = np.sin([ax, ay, az])
    rx = np.array([[1, 0, 0], [0, cx, -sx], [0, sx, cx]])
    ry = np.array([[cy, 0, sy], [0, 1, 0], [-sy, 0, cy]])
    rz = np.array([[cz, -sz, 0], [sz, cz, 0], [0, 0, 1]])
    return rz @ ry @ rx


def render(output):
    output.mkdir(parents=True, exist_ok=False)
    # 10x7 squares with 9x6 inner corners. The first inner corner is (0,0).
    squares = np.indices((7, 10)).sum(axis=0) % 2
    texture = np.pad(np.kron(np.where(squares, 245, 12), np.ones((64, 64))).astype(np.uint8), 32,
                     constant_values=245)
    texture_corners = np.float32([[0, 0], [703, 0], [703, 511], [0, 511]])
    plane = np.c_[texture_corners / 6.4 - 15.0, np.zeros(4)]
    yy, xx = np.indices((HEIGHT, WIDTH), dtype=np.float32)
    distorted = np.stack((xx, yy), axis=-1).reshape(-1, 1, 2)
    points = cv2.undistortPointsIter(distorted, K, D, np.eye(3), K, (3, 25, 1e-10))
    inverse_map = points.reshape(HEIGHT, WIDTH, 2)
    for index, (ax, ay, az, tx, ty, depth) in enumerate(VIEWS, start=1):
        transformed = (rotation(ax, ay, az) @ plane.T).T + [tx, ty, depth]
        projected = (K @ transformed.T).T
        image_corners = np.float32(projected[:, :2] / projected[:, 2:])
        homography = cv2.getPerspectiveTransform(texture_corners, image_corners)
        image = cv2.warpPerspective(texture, homography, (WIDTH, HEIGHT), flags=cv2.INTER_LINEAR, borderValue=135)
        image = cv2.remap(image, inverse_map, None, cv2.INTER_LINEAR, borderValue=135)
        image = cv2.GaussianBlur(image, (3, 3), 0.5)
        name = output / f"board-{index:02}.png"
        if not cv2.imwrite(str(name), image):
            raise OSError(f"Unable to write {name}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("new_directory", type=Path)
    render(parser.parse_args().new_directory)
