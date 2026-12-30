import json
from pathlib import Path
from PIL import Image
import pytest
from test_service import service, project

BOX = dict(x=12,y=10,w=13,h=7,class_id=0)


def task(s, method, p):
    tid = s.dispatch(method,p)['task_id']
    s.futures[tid].result(timeout=60)
    entry = s.tasks[tid]
    assert entry['status']=='completed',entry
    return entry['result']


def field(s,root,count=2):
    pid=project(s)['id']
    files = [root/f'{i}.png' for i in range(count)]
    for i,path in enumerate(files):
        Image.new('L',(64,48),20+i).save(path)
    r = task(s,'review.field',dict(project_id=pid,paths=list(map(str,files))))
    return dict(project_id=pid,run_id=r['id'],index=0)


def synthetic(s,p,split=None):
    from analysis_results import load
    from review_flow import publish
    import threading
    _,rows,_ = load(s,p['project_id'],p['run_id'])
    copies = [dict(row, predicted_quality='OK' if i else 'NG',prediction=[] if i else [BOX],
                   ground_truth_quality='NG' if i else 'OK', truth=[BOX] if i else [])
              for i,row in enumerate(rows)]
    cfg=dict(split=split,mode='industrial' if split else 'field',match_iou=.5)
    r = publish(s,p['project_id'],'fixture',cfg,copies,threading.Event())
    return dict(p,run_id=r['id'])


def test_review_workflows_and_restart(service,tmp_path):
    s=service
    p=synthetic(s,field(s,tmp_path))
    original=Path(s.vision.repository.get(p['run_id'])['output_dir'])/'evaluation.json'
    before=original.read_bytes()
    save=lambda action, **kw:s.dispatch('review.save',dict(p,action=action,**kw))
    with pytest.raises(ValueError,match='先人工'):
        save('queue')
    ok=save('OK',reason='反光')
    q=save('queue')
    assert q['queue_count']==1 and q['latest']['boxes']==[]
    assert save('queue')['revision']==q['revision']
    with pytest.raises(ValueError,match='版本'):
        save('NG',expected_revision=ok['revision'])
    save('NG')
    assert save('undo')['latest']['quality']=='OK'
    save('queue')
    p['index']=1
    save('NG',boxes=[],reason='浅划伤')
    with pytest.raises(ValueError,match='补标'):
        save('queue')
    updated=task(s,'review.reanalyze',p)
    detail=s.dispatch('analysis.detail',dict(p,run_id=updated['id']))
    assert detail['outcome']=='miss' and detail['matching'] is None
    save('correct',boxes=[BOX],reason='浅划伤')
    assert save('queue')['queue_count']==2
    new=task(s,'review.reanalyze',p)
    detail=s.dispatch('analysis.detail',dict(p,run_id=new['id']))
    assert detail['matching']['fn']==1
    assert original.read_bytes()==before
    other=s.dispatch('projects.create',dict(name='隔离'))['project']['id']
    assert not s.dispatch('review.queue',dict(project_id=other))['items']
    with pytest.raises(ValueError):
        s.dispatch('review.get',dict(p,project_id=other))
    s.shutdown(False)
    reopened=type(s)(s.yolo_root,s.data_home,s.transfer_root)
    try:
        assert reopened.dispatch('review.get',p)['queue_count']==2
        assert reopened.dispatch('review.get',p)['latest']['reason']=='浅划伤'
    finally:
        reopened.shutdown(False)


def test_holdout_csv_and_dedup(service,tmp_path):
    s=service
    p=synthetic(s,field(s,tmp_path,3),'test')
    csvfile=tmp_path/'check.csv'
    csvfile.write_text('file,quality,reason\n0.png,OK,反光\n0.png,OK,\n1.png,NG,\n1.png,OK,\nother.png,NG,\n2.png,NG,\n',encoding='utf8')
    payload=dict(p,path=str(csvfile))
    preview=task(s,'review.csv',payload)
    assert not s.dispatch('review.get',p)['latest']
    items=s.dispatch('review.mapping',dict(p,token=preview['token']))['items']
    assert [r['status'] for r in items]==['ready','duplicate','conflict','conflict','unmatched','ready']
    assert task(s,'review.csv',dict(payload,confirm=preview['token']))['applied']==2
    assert s.dispatch('review.get',p)['latest']['quality']=='OK'
    with pytest.raises(ValueError,match='保护'):
        s.dispatch('review.save',dict(p,action='queue'))
    for act in ['defer','ignore']:
        assert s.dispatch('review.save',dict(p,action=act))['latest']['quality']==act
    assert not s.dispatch('review.queue',p)['items']



def test_attach_original_predictions_and_ambiguous_names(service,tmp_path):
    from test_industrial import request
    p=request(tmp_path,service)
    image=Path(p['dataset']).parent/'images/test/part.png'
    original=task(service,'inference.start',dict(p,inputs=[str(image)],config=dict(p['config'],ng_min_count=1)))
    other=tmp_path/'part.png'
    Image.new('L',(64,48),60).save(other)
    files=[str(image),str(other)]
    r=task(service,'review.field',dict(p,paths=files,prediction_run=original['id']))
    args=dict(p,run_id=r['id'],index=0)
    row=service.dispatch('analysis.detail',args)
    assert row['prediction_run']==original['id'] and row['predicted_quality']=='NG'
    assert row['outcome']=='pending' and row['prediction']
    assert service.dispatch('analysis.results',args)['summary']['unpredicted']==1
    csv=tmp_path/'manual.csv'
    csv.write_text('file,quality\npart.png,OK\n'+files[0]+',OK\n'+files[1]+',NG\n',encoding='utf8')
    preview=task(service,'review.csv',dict(args,path=str(csv)))
    mapping=service.dispatch('review.mapping',dict(args,token=preview['token']))
    assert [m['status'] for m in mapping['items']]==['ambiguous','ready','ready']
    task(service,'review.csv',dict(args,path=str(csv),confirm=preview['token']))
    revised=task(service,'review.reanalyze',args)
    result=service.dispatch('analysis.results',dict(args,run_id=revised['id']))
    assert result['summary']['overkill']==1 and result['summary']['valid']==1
    assert service.dispatch('analysis.detail',args)['outcome']=='pending'
    assert service.dispatch('review.get',dict(args,index=1))['latest']['quality']=='NG'
    service.dispatch('review.save',dict(args,action='queue'))
    assert len(service.dispatch('review.queue',p)['items'])==1
