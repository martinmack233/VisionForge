from pathlib import Path
import threading
from PIL import Image
from test_service import service, tiny_onnx
from test_reviews import task
from test_industrial import request, launch
from test_versions import rejected


def fixture(s,tmp):
    p=request(tmp,s)
    root=Path(p['dataset']).parent
    for split in ('test','val'):
        for sub in ('images','labels'):
            (root/sub/split).mkdir(exist_ok=True)
        for i,stem in enumerate(('part','=glare')):
            Image.new('RGB',(64,64),(80+i,130 if split=='val' else 70,40)).save(root/'images'/split/(stem+'.png'))
            (root/'labels'/split/(stem+'.txt')).write_text('0 .0078125 .0078125 .015625 .015625\n' if i==0 else '')
    Path(p['dataset']).write_text('test: images/test\nval: images/val\nnames: [synthetic]\n')
    p['config'].update(ng_min_count=1,conf=.95)
    return p


def evaluate(s,p,split,conf):
    result=launch(s,p,options=dict(p['options'],split=split,conf=conf))
    assert result['status']=='completed',result
    return result['result']['id']


def test_low_cap_filters_before_detection_comparison_and_sweep(service, tmp_path):
    import hashlib
    import json
    import onnx
    from onnx import helper, TensorProto
    from core.inference import backend

    p = fixture(service, tmp_path)
    path = Path(p['model_path'])
    model = onnx.load(path)
    # Class 1 wins the first row. The requested defect occupies the second row.
    output = helper.make_tensor('constant', TensorProto.FLOAT, [1, 2, 6],
                                [8, 8, 12, 12, .95, 1, 0, 0, 1, 1, .8, 0])
    model.graph.node[0].attribute[0].t.CopyFrom(output)
    model.graph.output[0].type.tensor_type.shape.dim[1].dim_value = 2
    onnx.save(model, path)
    sidecar = path.with_name('deployment.json')
    d = json.loads(sidecar.read_text())
    d.update(onnx_sha256=hashlib.sha256(path.read_bytes()).hexdigest(), names={'0':'synthetic', '1':'other'})
    sidecar.write_text(json.dumps(d))
    Path(p['dataset']).write_text('test: images/test\nval: images/val\nnames: [synthetic, other]\n')
    p['config'].update(max_det=1, conf=.6, ng_min_count=1, class_ids='0', ng_classes='0')
    image = Path(p['dataset']).parent/'images/test/part.png'
    original = backend.decode_output
    result = task(service, 'inference.start', dict(p, inputs=[str(image)]))
    row = service.dispatch('inference.results', dict(project_id=p['project_id'], run_id=result['id']))['items'][0]
    assert row['quality'] == 'NG' and [b['class_id'] for b in row['boxes']] == [0]
    config = dict(p['config'], model=str(path))
    pair = task(service, 'study.live', dict(p, baseline=config, candidate=config, profiles=True))
    for key in ('left', 'right'):
        item = service.dispatch('analysis.detail', dict(p, run_id=pair[key], index=0))
        assert item['predicted_quality'] == 'NG' and [b['class_id'] for b in item['prediction']] == [0]
    validation = evaluate(service, p, 'val', .6)
    sweep = task(service, 'study.sweep', dict(p, run_id=validation, thresholds=[.6, .9]))
    rows = service.dispatch('study.rows', dict(p, id=sweep['id']))['items']
    assert all(row['after'] == ('NG' if row['threshold'] == .6 else 'OK') for row in rows)
    # A downstream NG-only rule cannot turn omitted targets into a passing zero.
    invalid = dict(p, inputs=[str(image)], config=dict(p['config'], class_ids=''))
    tid = service.dispatch('inference.start', invalid)['task_id']
    service.futures[tid].result(timeout=60)
    assert service.tasks[tid]['status'] == 'failed' and '最大检测数' in service.tasks[tid]['error']
    assert backend.decode_output is original


def test_live_configs_cancelling_errors_and_missing_model(service,tmp_path):
    s=service
    p=fixture(s,tmp_path)
    a=dict(p['config'],model=p['model_path'],conf=.6)
    b=dict(a,model=str(tiny_onnx(tmp_path/'candidate')),conf=.95)
    args=dict(p,baseline=a,candidate=b,critical='0',miss_rate='0.5',profiles=True)
    result=task(s,'study.live',args)
    assert result['groups']=={'added':1,'fixed':1} and result['critical_count']==1
    assert result['verdict']=='failed' and result['delta']==dict(overkill_rate=-100,miss_rate=100)
    assert result['categories'][1]['0']['fn']==1
    assert s.dispatch('study.settings',p)['critical']=='0'
    pair=dict(p,left=result['left'],right=result['right'])
    assert task(s,'study.compare',pair)['verdict']=='incomplete'
    assert task(s,'study.compare',dict(pair,profiles=True))['verdict']=='unset'
    Path(b['model']).unlink()
    assert task(s,'study.compare',dict(pair,profiles=True))['verdict']=='incomplete'


def test_incomplete_pairs_and_changed_truth(service,tmp_path):
    from qualification import compare
    from analysis_results import load
    p=fixture(service,tmp_path)
    rid=evaluate(service,p,'test',.4)
    cfg,rows,_=load(service,p['project_id'],rid)
    def compare_with(second):
        return compare((cfg,rows),(cfg,second),dict(miss_rate='1'),threading.Event())
    assert compare_with(list(reversed(rows)))['verdict']=='passed'
    for key,other in [('unpaired',rows[:1]),('invalid',[dict(rows[0],status='failed'),rows[1]]),
                      ('truth_changed',[dict(rows[0],review_id='other'),rows[1]])]:
        result=compare_with(other)
        assert result['groups'][key]==1 and result['verdict']=='incomplete'
        assert result['delta']['miss_rate'] is None


def test_validation_sweep_matches_three_cpu_runs_and_never_searches_test(service,tmp_path):
    s=service
    p=fixture(s,tmp_path)
    rid=evaluate(s,p,'val',.95)
    scores=[.1,.8,.95]
    arg=dict(p,run_id=rid,thresholds=scores)
    result=task(s,'study.sweep',arg)
    assert result['best']==.1
    assert result['advice'] in ('candidate','misses')
    assert all(point['annotated']==2 and point['object_counts'] for point in result['points'])
    observed=s.dispatch('study.rows',dict(p,id=result['id']))['items']
    for score in scores:
        direct=evaluate(s,p,'val',score)
        for row in [r for r in observed if r['threshold']==score]:
            detail=s.dispatch('analysis.detail',dict(p,run_id=direct,index=row['index']))
            assert detail['predicted_quality']==row['after']
            assert [z['confidence'] for z in detail['prediction']]==row['scores']
            assert row['original']==[]
            if score==.8:
                assert row['after']=='OK'
    assert task(s,'study.sweep',dict(arg,overkill_rate='0',miss_rate='0'))['best'] is None
    rejected(s,dict(arg,run_id=evaluate(s,p,'test',.5)),'验证集','study.sweep')
    root=Path(p['dataset']).parent
    (root/'labels/val/part.txt').write_text('')
    empty=evaluate(s,p,'val',.5)
    result=task(s,'study.sweep',dict(arg,run_id=empty))
    assert result['best'] is None and result['points'][0]['true_ok']==2
    assert result['advice']=='one_sided'
    (root/'labels/test/part.txt').write_text('')
    test=evaluate(s,p,'test',.5)
    check=task(s,'study.compare',dict(p,left=test,right=test,critical='0'))
    assert check['verdict']=='insufficient' and check['missing_critical']==[0]
    assert task(s,'study.sweep',dict(arg,run_id=empty,goal='overkill_rate'))['best']==.8


def test_image_level_pass_with_unmatched_truth_does_not_preselect_threshold(service):
    from qualification import threshold_advice
    point=dict(threshold=.25,valid=4,annotated=4,true_ok=2,true_ng=2,miss=0,object_counts=dict(tp=1,fp=1,fn=1))
    assert threshold_advice([point], .25)=='misses'
    assert threshold_advice([dict(point,annotated=3)], .25)=='unverified'
    assert threshold_advice([dict(point,object_counts=dict(tp=2,fp=0,fn=0))], .25)=='candidate'


def test_tiled_overlap_true_negatives_and_missing_export(service,tmp_path,monkeypatch):
    from core.inference.backend import DetectorBackend
    from offline_report import prepare
    import pytest
    s=service
    p=fixture(s,tmp_path)
    root=Path(p['dataset']).parent
    for i,name in enumerate(('part','=glare')):
        Image.new('L',(96,64),75+i).save(root/f'images/val/{name}.png')
    p['config'].update(tiled=True,tile_width=64,tile_height=64,overlap=.5)
    calls=[]
    def predict(self,images):
        x=40 if len(calls)%2==0 else 8
        calls.append(self.config.conf)
        return [[dict(x=x,y=5,w=8,h=9,class_id=0,name='synthetic',confidence=.65)]
                if .65>self.config.conf else [] for _ in images],0
    monkeypatch.setattr(DetectorBackend,'predict',predict)
    rid=evaluate(s,p,'val',.95)
    arg=dict(p,run_id=rid,thresholds=[.5,.65,.9],classes='0')
    result=task(s,'study.sweep',arg)
    assert len(calls)==16
    rows=s.dispatch('study.rows',dict(p,id=result['id']))['items']
    assert len(rows)==6 and all(len(r['scores'])==int(r['threshold']==.5) for r in rows)
    (root/'images/val/part.png').unlink()
    output=task(s,'report.prepare',dict(arg,folder=str(tmp_path)))
    assert output['failures']==1 and output['count']==2
    stop=threading.Event()
    def cancel(*args):
        stop.set()
    with pytest.raises(InterruptedError):
        prepare(s,p['project_id'],dict(arg,folder=str(tmp_path)),stop,cancel)
    assert not list(tmp_path.rglob('*.xlsx'))


def test_study_pagination_reopen_and_project_ownership(service,tmp_path):
    from qualification import directory
    from review_flow import publish
    from test_reviews import field
    from analysis_results import load
    s=service
    p=field(s,tmp_path)
    _,original,_=load(s,p['project_id'],p['run_id'])
    rows=[dict(original[0],sample_id=f'{i:04d}',ground_truth_quality='OK',predicted_quality='OK',truth=[]) for i in range(501)]
    result=publish(s,p['project_id'],'fixture',dict(mode='field'),rows,threading.Event())
    args=dict(p,run_id=result['id'])
    assert len(s.dispatch('analysis.results',dict(args,offset=250))['items'])==250
    assert len(s.dispatch('analysis.results',dict(args,offset=500))['items'])==1
    pair=task(s,'study.compare',dict(args,left=result['id'],right=result['id']))
    assert pair['verdict']=='incomplete'
    s._last_study={}
    page=s.dispatch('study.rows',dict(p,id=pair['id'],offset=500))
    assert len(page['items'])==1 and page['total']==501
    other=s.dispatch('projects.create',dict(name='review-B'))['project']['id']
    import pytest
    with pytest.raises(FileNotFoundError):
        s.dispatch('study.rows',dict(project_id=other,id=pair['id']))


def test_shared_image_or_source_group_cannot_qualify(service,tmp_path):
    p=fixture(service,tmp_path)
    root=Path(p['dataset']).parent
    rid=evaluate(service,p,'test',.4)
    pair=dict(p,left=rid,right=rid,miss_rate='1')
    assert task(service,'study.compare',pair)['verdict']=='passed'
    val=root/'images/val/part.png'
    saved=val.read_bytes()
    val.write_bytes((root/'images/test/part.png').read_bytes())
    assert task(service,'study.compare',pair)['verdict']=='incomplete'
    arg=dict(p,run_id=evaluate(service,p,'val',.4),thresholds=[.1,.2])
    rejected(service,arg,'重复图','study.sweep')
    val.write_bytes(saved)
    import json
    (root/'manifest.jsonl').write_text(''.join(json.dumps(dict(split=k,group='same-roll',
        image=f'images/{k}/part.png'))+'\n' for k in ('val','test')))
    assert task(service,'study.compare',pair)['verdict']=='incomplete'
