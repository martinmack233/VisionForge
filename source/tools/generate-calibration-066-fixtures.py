"""Generate disjoint intrinsic (A), hand-eye (B), and coordinate verification (C) datasets."""
import argparse
import json
from pathlib import Path
import runpy

import cv2
import numpy as np

source = runpy.run_path(str(Path(__file__).with_name("generate-calibration-workbench-example.py")))
K, D = source["K"], source["D"]
W, H = source["WIDTH"], source["HEIGHT"]
MAP = source["DISTORTED_TO_IDEAL"]
BASE = source["rigid"]([.10, -.18, .36], [.32, -.19, .52])
END = source["rigid"]([.18, -.22, .14], [.042, .012, .089])


def save(path, value):
    path.write_text(json.dumps(value, indent=2, ensure_ascii=False)+"\n", encoding="utf-8")


def build(root, pattern, group, count, seed):
    tag, kind, cols, rows, pitch = pattern
    folder = root / tag / group
    folder.mkdir(parents=True)
    staggered = kind == "AsymmetricCircles"
    points = np.array([[(2*x+y%2 if staggered else x)*pitch*.001, y*pitch*.001, 0]
                       for y in range(rows) for x in range(cols)], dtype=float)
    step = int(pitch * 9)
    origin = 2*step
    size = (np.max(points, axis=0)[:2] * 9000).round().astype(int)
    plate = np.full((size[1]+origin*2+1, size[0]+origin*2+1), 250, dtype=np.uint8)
    for y in range(rows + (kind=="Chessboard")):
        for x in range(cols + (kind=="Chessboard")):
            if kind=="Chessboard":
                if (x+y)%2 == 0:
                    a=(origin+(x-1)*step,origin+(y-1)*step)
                    cv2.rectangle(plate,a,(a[0]+step-1,a[1]+step-1),14,-1)
            else:
                a=(origin+step*(2*x+y%2 if staggered else x),origin+step*y)
                cv2.circle(plate,a,round(step*(.33 if staggered else .24)),14,-1,cv2.LINE_AA)
    cv2.fillConvexPoly(plate,np.array([[origin-step,origin-int(1.58*step)],[origin-step//2,origin-int(1.58*step)],
                                     [origin-step,origin-int(1.17*step)]],np.int32),150)
    rng=np.random.default_rng(seed)
    review=[]
    poses=[]
    for i in range(count):
        for attempt in range(200):
            rv=rng.uniform([-.62,-.55,-2.9],[.62,.55,2.9])
            centre=rng.uniform([-.130,-.090,.34],[.130,.090,.56])
            rotation=cv2.Rodrigues(rv)[0]
            translation=centre-rotation@(np.max(points,axis=0)*.5)
            uv=cv2.projectPoints(points,rv,translation,K,D)[0].reshape(-1,2)
            if (uv.min(axis=0)<[50,50]).any() or (uv.max(axis=0)>[W-50,H-50]).any(): continue
            a=K@np.column_stack((rotation[:,0]/9000,rotation[:,1]/9000,translation))
            a[:,2]-=origin*(a[:,0]+a[:,1])
            ideal=cv2.warpPerspective(plate,a,(W,H),flags=cv2.INTER_LINEAR,borderValue=190)
            photo=cv2.GaussianBlur(cv2.remap(ideal,MAP,None,cv2.INTER_LINEAR,borderValue=190),(3,3),.52)
            if kind=="Chessboard":
                ok,_=cv2.findChessboardCorners(photo,(cols,rows),cv2.CALIB_CB_ADAPTIVE_THRESH|cv2.CALIB_CB_NORMALIZE_IMAGE)
            else:
                flag=cv2.CALIB_CB_ASYMMETRIC_GRID if staggered else cv2.CALIB_CB_SYMMETRIC_GRID
                ok,_=cv2.findCirclesGrid(photo,(cols,rows),flags=flag|cv2.CALIB_CB_CLUSTERING)
                if not ok: ok,_=cv2.findCirclesGrid(photo,(cols,rows),flags=flag)
            if ok: break
        else: raise RuntimeError((tag,group,i))
        photo_name=f"{group}-{i+1:02}.png"
        if not cv2.imwrite(str(folder/photo_name),photo): raise RuntimeError(str(folder/photo_name))
        pose=source["rigid"](rv,translation)
        robot=BASE@pose@np.linalg.inv(END)
        if staggered:
            robot=np.linalg.inv(robot)
            robot[:3,3]*=1000
        poses.append({"image":photo_name,"matrix":robot.tolist()})
        item={"image":photo_name,"origin":uv[0].tolist(),"group":"Validation" if group=="B" and i in (1,5,7,10) else "Fit"}
        if group=="C":
            item["points"]=[{"id": int(j), "baseMm": ((BASE@pose)@np.append(points[j],1))[:3].__mul__(1000).tolist()}
                            for j in (0,cols-1,cols*(rows-1),cols*rows-1)]
        review.append(item)
    save(folder/"poses.json",{"samples":poses})
    save(folder/"review.json",{"board":{"Kind":kind,"Columns":cols,"Rows":rows,"SquareSize":pitch},
        "matrixDirection":"EndFromBase" if staggered else "BaseFromEnd",
        "lengthUnit":"Millimetres" if staggered else "Metres",
        "endKind":"FixedTcp" if staggered else "Flange","samples":review,"expectedBaseFromCamera":BASE.tolist()})
    save(folder/"intrinsics.json",{"SchemaVersion":1,"Model":"opencv-pinhole-k1-k2-p1-p2-k3","Width":W,"Height":H,
        "Fx":K[0,0],"Fy":K[1,1],"Cx":K[0,2],"Cy":K[1,2],"Distortion":D.tolist(),
        "Conditions":{"Camera":"Synthetic pinhole","Lens":"Synthetic fixed lens","CaptureNotes":"Original 960x720. Three disjoint image batches."}})


if __name__=="__main__":
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("output",type=Path)
    args=cli.parse_args()
    if args.output.exists(): cli.error("Choose a new directory.")
    for pattern in source["BOARDS"]:
        for group,count,seed in (("A",20,90621),("B",12,94627),("C",5,97639)):
            build(args.output,pattern,group,count,seed)
