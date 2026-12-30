import json
from pathlib import Path
import shutil
import threading

import pytest
from PIL import Image
from test_service import service
from test_reviews import field, task, synthetic, BOX


def prepared(s, root, count=8):
    p = field(s,root,count)
    for i,image in enumerate(s.store.snapshot(p['project_id'])['images']):
        s.store.replace_annotations(image['id'],[BOX] if i%2 else [],True)
    return dict(p, options=dict(tiled=True,tile_width=32,tile_height=32,overlap=0,
                                ratios=[.5,.25,.25],grouping='batch',output_parent=str(root/'versions')))


def build(s, p):
    preview = task(s,'versions.preview',p)
    result = task(s,'versions.build',dict(p,token=preview['token']))
    root = Path(result['path'])
    data = json.loads((root/'version.json').read_text(encoding='utf8'))
    assert data['stats']==preview['stats']
    assert data['id']==result['run_id']
    return root, data


def rejected(s,p,error,method='versions.preview'):
    tid=s.dispatch(method,p)['task_id']
    s.futures[tid].result(timeout=60)
    assert s.tasks[tid]['status']=='failed',s.tasks[tid]
    assert error in s.tasks[tid]['error'],s.tasks[tid]


def add(s,p,path):
    task(s,'review.field',dict(project_id=p['project_id'],paths=[str(path)]))
    return next(i for i in s.store.snapshot(p['project_id'])['images'] if i['filename']==path.name)


def test_split_repeat_aliases_batch_and_incremental(service,tmp_path):
    s = service
    p = prepared(s,tmp_path)
    pid = p['project_id']
    copied = tmp_path/'renamed.png'
    shutil.copy(tmp_path/'0.png',copied)
    alias = add(s,p,copied)
    s.store.set_batch(pid,[alias['id']],'B')
    images = s.store.snapshot(pid)['images']
    s.store.set_batch(pid,[next(i['id'] for i in images if i['filename']=='1.png')],'B')
    for i in (1,2):
        for action in ('OK','queue'):
            s.dispatch('review.save',dict(p,index=i,action=action,part='shared'))
    a = task(s,'versions.preview',p)
    assert a == task(s,'versions.preview',p)
    assert a['stats']['skipped']['duplicate']==1
    root, first = build(s,p)
    stats = first['stats']
    assert stats['sources']==8 and stats['tiles']==32
    assert all(stats['splits'].values())
    by_id = {m['id']:m for m in first['inventory']}
    assert len({m['group'] for m in by_id.values() if m['filename'] in ('0.png','1.png','2.png')})==1
    for line in (root/'manifest.jsonl').read_text(encoding='utf8').splitlines():
        row = json.loads(line)
        assert row['split']==by_id[row['source_id']]['split']
        assert (root/row['image']).is_file() and (root/row['label']).is_file()
    repeat = dict(p,parent_id=first['id'])
    _,again = build(s,repeat)
    assert {m['id']:m['split'] for m in again['inventory']}=={k:v['split'] for k,v in by_id.items()}
    newfile = tmp_path/'later.png'
    Image.new('L',(64,48),222).save(newfile)
    new = add(s,p,newfile)
    s.store.replace_annotations(new['id'],[BOX],True)
    s.store.set_batch(pid,[new['id']],'C')
    _,later = build(s,dict(p,parent_id=again['id'],seed=97))
    assert later['stats']['changed']==1
    for m in later['inventory']:
        assert m['split']==(by_id[m['id']]['split'] if m['id'] in by_id else 'train')
    conflict = [next(m['id'] for m in by_id.values() if m['split']==split) for split in ('val','test')]
    s.store.set_batch(pid,conflict,'cannot-merge')
    rejected(s,repeat,'泄漏')


def test_sampling_manual_edit_and_stale_preview(service,tmp_path):
    s = service
    p = prepared(s,tmp_path,14)
    root, data = build(s,p)
    p.update(parent_id=data['id'],strategy='representative')
    a = task(s,'versions.preview',p)
    assert a==task(s,'versions.preview',p)
    assert a['stats']['skipped']['history']>0
    assert a['stats']['positive'] and a['stats']['negative']
    rejected(s,dict(p,strategy='new_only'),'训练集为空')
    image = next(m for m in data['inventory'] if m['split']=='train')
    s.store.replace_annotations(image['id'],[dict(BOX,w=21)],True)
    rejected(s,dict(p,token=a['token']),'重新预览','versions.build')
    _,updated = build(s,dict(p,strategy='new_only'))
    assert updated['stats']['changed']==1 and updated['stats']['splits']['train']==1
    assert (root/'data.yaml').is_file()
    s.store.save_class(p['project_id'],'another','#112233')
    rejected(s,p,'类别 ID')


def test_reconstruction_missing_files_conflict_and_unreviewed(service,tmp_path):
    s = service
    p = field(s,tmp_path,3)
    rejected(s,p,'没有可用')
    for i in s.store.snapshot(p['project_id'])['images']:
        s.store.replace_annotations(i['id'],[BOX],True)
    old=task(s,'dataset.build',dict(p,options=dict(tiled=False)))
    p.update(parent_id=old['run_id'])
    (Path(old['path'])/'manifest.jsonl').unlink()
    preview=task(s,'versions.preview',p)
    assert '旧版重建' in preview['stats']['warnings'][0]
    assert '缺少切片' in preview['stats']['warnings'][1]
    alias=tmp_path/'rename.png'
    shutil.copy(tmp_path/'0.png',alias)
    item=add(s,p,alias)
    s.store.replace_annotations(item['id'],[],True)
    rejected(s,p,'标注冲突')
    s.store.paths.absolute(item['managed_path']).unlink()
    rejected(s,p,'缺少项目原图')


def test_promotion_requires_replacement_and_new_lineage(service,tmp_path):
    s = service
    p = prepared(s,tmp_path)
    _,first=build(s,p)
    test=next(m for m in first['inventory'] if m['split']=='test')
    hold=synthetic(s,p,'test')
    hold['index']=int(Path(test['filename']).stem)
    for action in ('OK','promote'):
        s.dispatch('review.save',dict(hold,action=action,approved=True))
    p.update(parent_id=first['id'])
    rejected(s,p,'独立的新验收')
    path=tmp_path/'replacement.png'
    Image.new('L',(64,48),239).save(path)
    r=task(s,'review.field',dict(p,paths=[str(path)]))
    for action in ('OK','replacement'):
        s.dispatch('review.save',dict(p,run_id=r['id'],action=action))
    _,child=build(s,p)
    assert child['stats']['comparisons_invalidated']
    assert child['stats']['splits']['test']==first['stats']['splits']['test']
    assert next(m for m in child['inventory'] if m['id']==test['id'])['split']=='train'
    assert task(s,'versions.preview',dict(p,parent_id=child['id']))['stats']['changed']==0


def test_publication_cancel_and_failure_preserve_parent(service,tmp_path,monkeypatch):
    s=service
    p=prepared(s,tmp_path)
    root,data=build(s,p)
    import dataset_versions as versions
    p.update(parent_id=data['id'])
    p.update(token=task(s,'versions.preview',p)['token'])
    before=(root/'version.json').read_bytes()
    def fail(*args):
        raise ValueError('simulated failure')
    monkeypatch.setattr(versions,'validate_dataset',fail)
    rejected(s,p,'simulated failure','versions.build')
    entered=threading.Event()
    def pause(root,cancel):
        entered.set()
        assert cancel.wait(10)
    monkeypatch.setattr(versions,'validate_dataset',pause)
    tid=s.dispatch('versions.build',p)['task_id']
    assert entered.wait(15)
    s.dispatch('tasks.cancel',dict(task_id=tid))
    s.futures[tid].result(timeout=20)
    assert s.tasks[tid]['status']=='cancelled'
    assert [r['id'] for r in versions.history(s,p['project_id'])]==[data['id']]
    assert before==(root/'version.json').read_bytes()
    assert list(root.parent.iterdir())==[root]


def test_holdout_protection_on_reimport_and_tile_refusal(service,tmp_path):
    s=service
    p=prepared(s,tmp_path)
    root,data=build(s,p)
    hold=next(m for m in data['inventory'] if m['split']=='test')
    alias=tmp_path/'other_name.png'
    shutil.copy(tmp_path/hold['filename'],alias)
    r=task(s,'review.field',dict(p,paths=[str(alias)]))
    args=dict(p,run_id=r['id'],action='OK')
    assert s.dispatch('review.save',args)['reserved']=='test'
    with pytest.raises(ValueError,match='保护'):
        s.dispatch('review.save',dict(args,action='queue'))
    tile=next((root/'images/train').glob('*.png'))
    r=task(s,'review.field',dict(p,paths=[str(tile)]))
    for action in ('OK','queue'):
        s.dispatch('review.save',dict(p,run_id=r['id'],action=action))
    rejected(s,dict(p,parent_id=data['id']),'独立切片')


def test_version_to_assessment_uses_original_identity(service,tmp_path):
    from test_service import tiny_onnx
    s=service
    p=prepared(s,tmp_path)
    p['options']['tiled']=False
    root,first=build(s,p)
    model=tiny_onnx(tmp_path/'model')
    deployment=model.with_name('deployment.json')
    spec=json.loads(deployment.read_text(encoding='utf8'))
    spec['names']={str(c['yolo_index']):c['name'] for c in first['classes']}
    deployment.write_text(json.dumps(spec),encoding='utf8')
    result=task(s,'evaluation.start',dict(project_id=p['project_id'],model_path=str(model),dataset=str(root/'data.yaml'),
                config=dict(backend='onnx',device='cpu',imgsz=64,batch=1,conf=.6,iou=.37,merge_iou=.4,tiled=False),
                options=dict(match_iou=.65,split='test',mode='industrial')))
    args=dict(p,run_id=result['id'])
    detail=s.dispatch('analysis.detail',args)
    base=next(m for m in first['inventory'] if m['id']==detail['source_id'])
    assert base['sha256']==detail['origin_sha256']
    assert detail['source_sha256']!=detail['origin_sha256']
    s.dispatch('review.save',dict(args,action='OK',reason='反光'))
    original=dict(p,index=int(Path(base['filename']).stem))
    assert s.dispatch('review.get',original)['latest']['reason']=='反光'
    s.dispatch('review.save',dict(args,action='promote',approved=True))
    path=tmp_path/'independent.png'
    Image.new('L',(64,48),233).save(path)
    fresh=task(s,'review.field',dict(p,paths=[str(path)]))
    for action in ('OK','replacement'):
        s.dispatch('review.save',dict(p,run_id=fresh['id'],action=action))
    _,second=build(s,dict(p,parent_id=first['id']))
    promoted=next(m for m in second['inventory'] if m['id']==base['id'])
    assert promoted['split']=='train' and promoted['sha256']==base['sha256']
    assert not promoted['annotations'] and second['stats']['sources']==len(first['inventory'])+1


def test_representative_covers_rare_classes_and_batches(service,tmp_path):
    s=service
    p=prepared(s,tmp_path,24)
    p['options'].update(grouping='image',tiled=False,ratios=[1,0,0])
    images=s.store.snapshot(p['project_id'])['images']
    for index,img in enumerate(images):
        s.store.set_batch(p['project_id'],[img['id']],f'B{index%4}')
        if index in (3,7):
            s.store.replace_annotations(img['id'],[dict(BOX,class_id=2)],True)
    _,first=build(s,p)
    p.update(parent_id=first['id'],strategy='representative',seed=7)
    _,sample=build(s,p)
    _,again=build(s,p)
    chosen=lambda data:[m for m in data['inventory'] if m['included']]
    assert chosen(sample)==chosen(again)
    assert {m['batch'] for m in chosen(sample)}=={'B0','B1','B2','B3'}
    assert any(not m['annotations'] for m in chosen(sample))
    assert sample['stats']['classes']['2']==2 and sample['stats']['classes']['0']>0
    assert len(chosen(sample))<len(images)
    _,full=build(s,dict(p,parent_id=again['id'],strategy='all'))
    assert len(chosen(full))==len(images)


def test_field_only_roles_survive_rebuild(service,tmp_path):
    s=service
    p=field(s,tmp_path,4)
    p.update(options=dict(tiled=False))
    for index,role in enumerate(('queue','validation','replacement')):
        for action in ('OK',role):
            s.dispatch('review.save',dict(p,index=index,action=action))
    _,first=build(s,p)
    assert first['stats']['skipped']=={'unreviewed':1}
    assert first['stats']['splits']==dict(train=1,val=1,test=1)
    _,again=build(s,dict(p,parent_id=first['id']))
    assert again['stats']['splits']==first['stats']['splits']
    assert again['stats']['changed']==0
    assert not again['stats']['comparisons_invalidated']
