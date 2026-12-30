"""Small synthetic offline sample. Neither weights nor images are production data."""
import hashlib
import json
from pathlib import Path
import sys
import onnx
from onnx import helper as h, TensorProto as T
from PIL import Image, ImageDraw
from test_service import tiny_onnx


def create(root):
    for folder in ('baseline','candidate'):
        path=tiny_onnx(root/folder)
        if folder=='candidate':
            graph=h.make_graph([
                h.make_node('ReduceMean',['images'],['score'],keepdims=0),
                h.make_node('Mul',['score','mask'],['conf']),
                h.make_node('Add',['conf','bounds'],['output'])],
                'mean-brightness-fixture',[h.make_tensor_value_info('images',T.FLOAT,[1,3,64,64])],
                [h.make_tensor_value_info('output',T.FLOAT,[1,1,6])],
                [h.make_tensor('mask',T.FLOAT,[1,1,6],[0,0,0,0,1,0]),
                 h.make_tensor('bounds',T.FLOAT,[1,1,6],[12,23,52,41,0,0])])
            onnx.save(h.make_model(graph,opset_imports=[h.make_opsetid('',17)],ir_version=8),str(path))
        side=path.with_name('deployment.json')
        obj=json.loads(side.read_text(encoding='utf8'))
        obj['input']['resize'].update(interpolation='bilinear',keep_aspect_ratio=True,scaleup=True,auto=False)
        obj.update(onnx_sha256=hashlib.sha256(path.read_bytes()).hexdigest(),
                   preprocessing=dict(preview_affects_inference=False,
                       config=dict(mode='fixed',low=0,high=65535,percentile_low=1,percentile_high=99,gamma=1)),
                   postprocess=dict(class_aware=True,merge_method='IoU NMS',per_tile_iou=.45,merge_iou=.5))
        side.write_text(json.dumps(obj),encoding='utf8')
    for split in ('val','test'):
        for sub in ('images','labels'):
            (root/sub/split).mkdir(parents=True,exist_ok=True)
        for i,stem in enumerate(('=反光良品','浅划伤','正常对照','缺陷对照')):
            gray=(205,80,76,210)[i]+int(split=='val')*4
            image=Image.new('L',(64,64),gray)
            pen=ImageDraw.Draw(image)
            if i==0:
                pen.ellipse((13,20,54,44),fill=252)
            if i%2:
                pen.line((12,40,52,24),fill=gray+26,width=2)
            image.save(root/'images'/split/(stem+'.png'))
            (root/'labels'/split/(stem+'.txt')).write_text('0 .5 .5 .625 .28125\n' if i%2 else '')
    (root/'data.yaml').write_text('test: images/test\nval: images/val\nnames: [synthetic]\n')


if __name__=='__main__':
    create(Path(sys.argv[1]))
