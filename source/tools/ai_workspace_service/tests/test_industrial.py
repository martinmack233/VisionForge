"""Only generated files under pytest temp roots. Never load project weights."""
import json
import threading
from pathlib import Path

import pytest
from PIL import Image
from test_service import service, project, tiny_onnx, module


def dataset(root):
    base = root/'fixture'
    for sub in ('images', 'labels'):
        (base/sub/'test').mkdir(parents=True)
    image = base/'images/test/part.png'
    Image.new('RGB', (64, 64), 'gray').save(image)
    (base/'labels/test/part.txt').write_text('0 0.0078125 0.0078125 0.015625 0.015625\n')
    path = base/'data.yaml'
    path.write_text('test: images/test\nval: images/test\nnames: [synthetic]\n')
    return path


def launch(s, p, **changes):
    task = s.dispatch('evaluation.start', dict(p, **changes))['task_id']
    s.futures[task].result(timeout=60)
    return s.tasks[task]


def request(tmp_path, service):
    pid = project(service)['id']
    return dict(project_id=pid, model_path=str(tiny_onnx(tmp_path/'model')), dataset=str(dataset(tmp_path)),
                config=dict(backend='onnx', device='cpu', imgsz=64, batch=1, conf=.6, iou=.37, merge_iou=.4,
                            class_ids='0', ng_classes='0', ng_min_count=2, tiled=False),
                options=dict(match_iou=.65, split='test', mode='industrial'))


def test_cpu_history_and_frozen_truth(service, tmp_path):
    p = request(tmp_path, service)
    task = launch(service, p)
    assert task['status'] == 'completed', task
    args = dict(project_id=p['project_id'], run_id=task['result']['id'], index=0)
    result = service.dispatch('analysis.results', args)
    cfg = result['effective']
    assert (cfg['conf'],cfg['iou'],cfg['match_iou'],cfg['class_ids'],cfg['provider']) == (
        .6,.37,.65,[0],'ONNX Runtime CPUExecutionProvider')
    assert cfg['labels_sha256'] and cfg['dataset_sha256'] and cfg['model_sha256']
    row = service.dispatch('analysis.detail', args)
    assert row['ground_truth_quality'] == 'NG' and row['predicted_quality'] == 'OK'
    assert row['matching']['tp'] == 1 and result['summary']['miss'] == 1
    assert service.dispatch('analysis.preview', args)['width'] == 64
    assert service.dispatch('analysis.tile', dict(args, x=1,y=2,width=25,height=30))['region']['width'] == 25
    service._analysis_cache = None
    assert service.dispatch('analysis.results', args) == result
    pid2 = service.dispatch('projects.create', {'name':'other'})['project']['id']
    with pytest.raises(ValueError):
        service.dispatch('analysis.results', dict(args, project_id=pid2))
    Path(row['image']).unlink()
    with pytest.raises(ValueError, match='原图缺失'):
        service.dispatch('analysis.preview', args)


def test_zero_and_backend_boundaries(service, tmp_path):
    p = request(tmp_path, service)
    task = launch(service, p, options=dict(p['options'], conf=0, iou=0, merge_iou=0))
    assert task['status'] == 'completed', task
    cfg = task['result']['config']
    assert cfg['conf'] == cfg['iou'] == cfg['merge_iou'] == 0
    assert cfg['batch'] == 1
    with pytest.raises(module.ServiceError):
        launch(service, p, options=dict(mode='official'))
    with pytest.raises(ValueError):
        launch(service, p, config=dict(backend='pt'))
    invalid = launch(service,p,options=dict(mode='industrial', match_iou=0))
    assert invalid['status']=='failed'


def test_cancel_and_tiled_merge(service, tmp_path, monkeypatch):
    import industrial
    p = request(tmp_path, service)
    img = Path(p['dataset']).parent/'images/test/part.png'
    Image.new('RGB',(96,64),'gray').save(img)
    config = dict(p['config'], tiled=True, tile_width=64, tile_height=64, overlap=.5)
    calls = []
    def predict(self, images):
        x = 40 if not calls else 8
        calls.append(self.config.conf)
        return [[dict(x=x,y=5,w=8,h=9,class_id=0,name='synthetic',confidence=.9)]], 0
    monkeypatch.setattr(industrial.DetectorBackend,'predict',predict)
    task = launch(service, p, config=config)
    assert task['status']=='completed', task
    row = service.dispatch('analysis.detail', dict(project_id=p['project_id'],run_id=task['result']['id'],index=0))
    assert calls == [.6,.6] and len(row['prediction']) == 1 and row['tile_count']==2
    stop = threading.Event()
    stop.set()
    run = industrial.evaluate(service.vision,p['project_id'],dict(config,model=p['model_path']),
                              p['dataset'],stop,lambda *_:None)
    assert run['status']=='stopped' and not (Path(run['output_dir'])/'evaluation.json').exists()


def test_summary_and_unknowns(service):
    from analysis_results import summarize
    rows = [dict(ground_truth_quality='OK',predicted_quality='NG' if i<2 else 'OK') for i in range(8)]
    rows += [dict(ground_truth_quality='NG',predicted_quality='OK' if i<1 else 'NG') for i in range(4)]
    rows += [dict(predicted_quality='OK'),dict(status='failed'),dict(status='cancelled')]
    s = summarize(rows)
    assert (s['valid'],s['pending'],s['failed'],s['excluded']) == (12,1,1,1)
    assert s['overkill_rate']==s['miss_rate']==.25 and s['object_counts'] is None
    assert summarize(rows[:8])['miss_rate'] is None and summarize(rows[8:12])['overkill_rate'] is None
    assert summarize([])['overkill_rate'] is None
    from core.inference.geometry import match_boxes
    boxes = [dict(x=i*20,y=0,w=5,h=6,class_id=0) for i in range(3)]
    rows[9].update(truth=boxes,prediction=boxes[:2],matching=match_boxes(boxes,boxes[:2]))
    assert summarize(rows)['object_counts'] == dict(tp=2,fp=0,fn=1)
    assert summarize(rows)['correct_ng']==3


def test_historical_four_cells_no_rerun_and_old_fields(service):
    pid = project(service)['id']
    run = service.vision.create_run(pid, 'evaluation', 'legacy.pt', {})
    rows = [dict(ground_truth_quality='OK', predicted_quality='NG' if i<2 else 'OK') for i in range(8)]
    rows += [dict(ground_truth_quality='NG', predicted_quality='OK' if i<1 else 'NG') for i in range(4)]
    rows += [dict(predicted_quality='OK'), dict(status='failed')]
    for i,row in enumerate(rows):
        row.update(image=f'image-{i}.png', batch=f'group-{i%2}')
    path = Path(run['output_dir'])/'evaluation.json'
    path.write_text(json.dumps(dict(images=rows)))
    args = dict(project_id=pid,run_id=run['id'])
    with pytest.raises(ValueError, match='未完成'):
        service.dispatch('analysis.results', args)
    service.vision.repository.update(run['id'],'completed',dict(image_count=len(rows)))
    info = service.dispatch('analysis.results', args)
    assert info['effective']=={}
    assert info['summary']['object_counts'] is None
    assert info['summary']['true_ok']==8 and info['summary']['true_ng']==4
    assert info['summary']['overkill_rate']==info['summary']['miss_rate']==.25
    assert sum(r['outcome']=='miss' for r in info['items'])==1
    assert sum(r['outcome']=='overkill' for r in info['items'])==2
    assert sum(r['batch']=='group-0' for r in info['items'])==7
    assert info['summary']['failed']==info['summary']['pending']==1
    assert service.dispatch('tasks.list')['items']==[]


def test_inference_unknown_and_selection(service,tmp_path):
    p = request(tmp_path,service)
    config = dict(p['config'],ng_min_count=1)
    image = Path(p['dataset']).parent/'images/test/part.png'
    task = service.dispatch('inference.start',dict(p,inputs=[str(image)],config=config))['task_id']
    service.futures[task].result(timeout=60)
    result = service.tasks[task]
    assert result['status']=='completed',result
    args = dict(project_id=p['project_id'],run_id=result['result']['id'])
    info = service.dispatch('analysis.results',args)
    assert info['summary']['pending']==1 and info['summary']['valid']==0
    assert info['items'][0]['classes']==[0]
    assert service.dispatch('analysis.detail',dict(args,index=0))['predicted_quality']=='NG'


def test_reject_modified_model_and_cross_class(service, tmp_path):
    p = request(tmp_path,service)
    stale = launch(service,p,options=dict(p['options'],model_sha256='0'*64))
    assert stale['status']=='failed'
    incompatible = launch(service,p,config=dict(p['config'],class_ids='1'))
    assert incompatible['status']=='failed'
    assert '类别' in incompatible['error']
    task = launch(service,p,options=dict(p['options'],split='val',conf=.95))
    assert task['status']=='completed',task
    row = service.dispatch('analysis.detail',dict(project_id=p['project_id'],run_id=task['result']['id'],index=0))
    assert row['ground_truth_quality']=='NG' and row['prediction']==[]
    assert row['matching']['fn']==1


def test_class_filter_and_ng_selection_are_independent(service, tmp_path):
    p = request(tmp_path, service)
    deployment = Path(p['model_path']).with_name('deployment.json')
    metadata = json.loads(deployment.read_text())
    metadata['names']['1'] = 'second'
    deployment.write_text(json.dumps(metadata))
    Path(p['dataset']).write_text('test: images/test\nnames: [synthetic, second]\n')
    def evaluate(keep, ng):
        config = dict(p['config'],class_ids=keep,ng_classes=ng,ng_min_count=1)
        run = launch(service,p,config=config)
        assert run['status']=='completed',run
        return service.dispatch('analysis.detail',dict(project_id=p['project_id'],run_id=run['result']['id'],index=0))
    box_only = evaluate('0,1','1')
    removed = evaluate('1','')
    counted = evaluate('0','0')
    assert len(box_only['prediction'])==1 and box_only['predicted_quality']=='OK'
    assert removed['prediction']==[] and removed['matching']['fn']==1
    assert counted['predicted_quality']=='NG'
    assert all(r['ground_truth_quality']=='NG' for r in (box_only,removed,counted))


@pytest.mark.parametrize('backend', ['onnx', 'pt'])
@pytest.mark.parametrize(('keep', 'ng', 'reason'), [
    ('998', '', '998'), ('0,998', '0', '998'), ('', '998', '998'), ('0', '1', '交集'),
])
def test_invalid_filters_stop_before_recording_ok(service, tmp_path, monkeypatch, backend, keep, ng, reason):
    p = request(tmp_path, service)
    if backend == 'pt':
        import ultralytics
        from types import SimpleNamespace
        pt = tmp_path/'dummy.pt'
        pt.write_bytes(b'fixture')
        p['model_path'] = str(pt)
        monkeypatch.setattr(ultralytics, 'YOLO', lambda _: SimpleNamespace(names={0: 'synthetic', 1: 'second'}))
    config = dict(p['config'], backend=backend, device='0' if backend == 'pt' else 'cpu',
                  class_ids=keep, ng_classes=ng)
    image = Path(p['dataset']).parent/'images/test/part.png'
    task = service.dispatch('inference.start', dict(p, inputs=[str(image)], config=config))['task_id']
    service.futures[task].result(timeout=60)
    record = service.tasks[task]
    assert record['status'] == 'failed' and reason in record['error'], record
    assert service.vision.repository.list(p['project_id']) == []


def test_official_route_preserves_pt_options_without_loading_weights(service, tmp_path, monkeypatch):
    from core.inference import evaluation
    p = request(tmp_path,service)
    pt = tmp_path/'mock.pt'
    pt.write_bytes(b'no real weights')
    received = []
    def capture(vision, pid, model, dataset, config, cancel, progress):
        received.append(config)
        return dict(status='completed')
    monkeypatch.setattr(evaluation,'evaluate_model',capture)
    p.update(model_path=str(pt),config=dict(backend='pt',device='0',batch=5,iou=.31,conf=.6),
             options=dict(mode='official',imgsz=320))
    assert launch(service,p)['status']=='completed'
    assert received[0]['batch']==5 and received[0]['conf']==.6 and received[0]['imgsz']==320
    with pytest.raises(module.ServiceError):
        launch(service,p,config=dict(p['config'],tiled=True))
