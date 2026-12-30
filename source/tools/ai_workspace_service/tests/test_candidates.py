import json
from datetime import datetime
from pathlib import Path
import pytest
from test_service import service
from test_reviews import task, BOX
from test_versions import build, prepared, rejected


def setup(s,root,monkeypatch):
    p=prepared(s,root)
    p['options']['tiled']=False
    for img in s.store.snapshot(p['project_id'])['images']:
        s.store.replace_annotations(img['id'],[BOX])
    version,data=build(s,p)
    path=root/'parent.pt'
    path.write_bytes(b'fixture only')
    repo=s.training.repository
    base=dict(id='parent',project_id=p['project_id'],dataset_path=str(version/'data.yaml'),
        dataset_snapshot=dict(names={c['yolo_index']:c['name'] for c in data['classes']}),
        model_name='parent',config=dict(imgsz=640),status='completed',started_at=datetime.now().astimezone().isoformat(),mode='new',
        best_pt=str(path),output_dir=str(root/'history'),log_path='unused')
    repo.create(base)
    repo.register_best(base,{})
    calls=[]
    def launch(pid,config,checkpoint,parent):
        assert not checkpoint and not parent and not config['allow_download']
        rid='child'+str(len(calls))
        calls.append(config)
        return repo.create(dict(base,id=rid,config=config,status='waiting',best_pt=None,output_dir=str(root/rid)))
    monkeypatch.setattr(s.training,'launch',launch)
    return dict(project_id=p['project_id'],model=str(path),dataset=str(version/'data.yaml'),name='scratch-v2',config=dict(epochs=3)),calls


def test_schedule_retry_and_durable_candidate(service,tmp_path,monkeypatch):
    s=service
    p,calls=setup(s,tmp_path,monkeypatch)
    plan=task(s,'candidate.preview',p)
    args=dict(p,confirm=plan['token'])
    assert not calls
    repo=s.training.repository
    for n,status in enumerate(['failed','stopped','completed']):
        rid=task(s,'candidate.launch',args)['task_id']
        assert task(s,'candidate.launch',args)['duplicate']
        assert len(calls)==n+1
        repo.update(rid,status=status,dataset_snapshot={'fingerprint':plan['dataset_fingerprint'],'names':plan['classes']})
    best=tmp_path/'best.pt'
    best.write_bytes(b'validated by registry double')
    repo.update(rid,best_pt=str(best))
    repo.register_best(repo.get(rid),{})
    log=s.dispatch('candidate.list',p)['items']
    assert [v['state'] for v in log.values()]==['failed','stopped','candidate']
    assert log[rid]['parent_run']=='parent' and log[rid]['version']==plan['version']
    assert Path(p['model']).read_bytes()==b'fixture only'
    s.shutdown(False)
    other=type(s)(s.yolo_root,s.data_home,s.transfer_root)
    try:
        assert other.dispatch('candidate.list',p)['items']==log
        best.write_bytes(b'changed')
        with pytest.raises(ValueError,match='内容已变化'):
            other.dispatch('candidate.source',dict(p,model=str(best)))
    finally:
        other.shutdown(False)


def test_wrong_project_missing_parent_changed_version(service,tmp_path,monkeypatch):
    p,calls=setup(service,tmp_path,monkeypatch)
    other=service.dispatch('projects.create',dict(name='other'))['project']['id']
    rejected(service,dict(p,project_id=other),'本项目','candidate.preview')
    model=tmp_path/'unrelated.onnx'
    model.write_bytes(b'another')
    rejected(service,dict(p,model=str(model)),'来源 PT','candidate.preview')
    before=task(service,'candidate.preview',p)
    Path(p['model']).write_bytes(b'changed')
    rejected(service,dict(p,confirm=before['token']),'重新预检','candidate.launch')
    service.store.save_class(p['project_id'],'new','#334455')
    rejected(service,p,'类别','candidate.preview')
    assert not calls


def test_traced_export_and_candidate_resume(service,tmp_path,monkeypatch):
    from core.training.dataset import digest
    import torch
    s=service
    p,calls=setup(s,tmp_path,monkeypatch)
    pid=p['project_id']
    export=s.vision.create_run(pid,'export',p['model'],{})
    folder=Path(export['output_dir'])
    onnx=folder/'model.onnx'
    onnx.write_bytes(b'traceability fixture only')
    sidecar=folder/'deployment.json'
    sidecar.write_text(json.dumps(dict(onnx_sha256=digest(onnx),source_pt_sha256=digest(p['model']))))
    s.vision.repository.update(export['id'],'completed',dict(onnx=str(onnx),deployment=str(sidecar),runtime_checked=True))
    lookup=dict(p,model=str(onnx))
    parent=s.dispatch('candidate.source',lookup)
    assert parent['model']==p['model'] and parent['export_id']==export['id']
    onnx.write_bytes(b'changed')
    with pytest.raises(ValueError,match='指纹'):
        s.dispatch('candidate.source',lookup)
    plan=task(s,'candidate.preview',p)
    rid=task(s,'candidate.launch',dict(p,confirm=plan['token']))['task_id']
    repo=s.training.repository
    last=tmp_path/'last.pt'
    torch.save(dict(epoch=0,optimizer={},train_args=dict(epochs=3)),last)
    repo.update(rid,status='stopped',last_pt=str(last))
    def resume(pid,config,checkpoint,parent):
        assert parent==rid and checkpoint==str(last)
        return repo.create(dict(project_id=pid,id='resumed',status='waiting',parent_id=parent,
                                config=config,dataset_path=config['dataset'],model_name='last.pt',mode='resume',
                                started_at=datetime.now().astimezone().isoformat(),log_path='unused',output_dir=str(tmp_path/'resume')))
    monkeypatch.setattr(s.training,'launch',resume)
    req=dict(project_id=pid,task_id=rid)
    assert s.dispatch('training.resume',req)['task_id']=='resumed'
    log=s.dispatch('candidate.list',p)['items']
    assert log['resumed']['resumed_from']==rid and log['resumed']['parent_sha256']==plan['parent_sha256']
    with pytest.raises(ValueError,match='名称已使用'):
        s.dispatch('training.resume',req)
    # A stopped checkpoint alone does not prove the existence of validated best weights.
    repo.update('resumed',status='completed',best_pt=None)
    assert s.dispatch('candidate.list',p)['items']['resumed']['state']=='invalid_weights'
    assert not torch.cuda.is_initialized()
