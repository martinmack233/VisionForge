"""Project-scoped fine-tuning lineage on top of TrainingService's own worker and registry."""
import json
from pathlib import Path
from core.training.config import TrainConfig
from core.training.dataset import digest, inspect_dataset
from industrial import fingerprint
from review_flow import check

KEY = 'visionforge.candidates.v1'


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def file(value, suffix):
    path = Path(value or '')
    if not path.is_absolute() or path.suffix.lower()!=suffix or not path.is_file():
        raise ValueError(f'缺少可信 {suffix} 文件，请选择本项目已有的来源权重或数据版本。')
    return path.resolve()


def source(service, project, model):
    """Never load an arbitrary checkpoint for inspection. Require a completed local parent."""
    path = Path(model)
    exported = None
    if path.suffix.lower()=='.onnx':
        path = file(model,'.onnx')
        exported = next((r for r in service.vision.repository.list(project,'export')
                         if r['status']=='completed' and Path(r['summary'].get('onnx','')).resolve()==path),None)
        if not exported or not exported['summary'].get('runtime_checked'):
            raise ValueError('缺少本项目的可信导出记录，请选择来源 PT。')
        sidecar=path.with_name('deployment.json')
        if not sidecar.is_file() or Path(exported['summary'].get('deployment','')).resolve()!=sidecar:
            raise ValueError('缺少匹配的部署文件，请选择来源 PT。')
        deploy = read(sidecar)
        path = file(exported['model_path'],'.pt')
        if digest(model)!=deploy.get('onnx_sha256') or digest(path)!=deploy.get('source_pt_sha256'):
            raise ValueError('ONNX 与来源 PT 的指纹不符。')
    path = file(path,'.pt')
    repo = service.training.repository
    registered = next((m for m in repo.models() if m['project_id']==project and Path(m['path']).resolve()==path),None)
    run = repo.get(registered['run_id']) if registered else None
    if not run or run['project_id']!=project or run['status']!='completed' or Path(run['best_pt'] or '').resolve()!=path:
        raise ValueError('请选择本项目已完成且通过权重校验的来源 PT。外部初始权重请使用新建训练。')
    snap = run['dataset_snapshot']
    if not snap.get('names'):
        raise ValueError('缺少父模型类别记录，须单独确认类别变更。')
    sha = digest(path)
    prior = service.store.get_setting(project,KEY,{}).get(run['id'])
    if prior and (prior['state']!='candidate' or prior['sha256']!=sha):
        raise ValueError('候选模型未经确认或内容已变化。')
    return dict(model=str(path),sha256=sha,run_id=run['id'],export_id=exported['id'] if exported else None,
                config=run['config'],names=snap['names'],preprocess=snap.get('preprocessing'))


def reconcile(service, project):
    log = service.store.get_setting(project,KEY,{})
    repo = service.training.repository
    dirty = False
    for rid,entry in log.items():
        if entry['state']!='pending':
            continue
        run = repo.get(rid)
        if not run or run['project_id']!=project or run['status'] in ('waiting','running'):
            continue
        dirty = True
        entry['state'] = run['status']
        if run['status']!='completed':
            continue
        # The engine validates best.pt via ensure_model before registering it. A stopped run
        # may also appear in model_registry, so the terminal state is checked independently.
        path = Path(run.get('best_pt') or '')
        if not path.is_file() or path.stat().st_size==0 or path.name.lower()!='best.pt':
            entry['state']='invalid_weights'
        elif run['dataset_snapshot'].get('fingerprint')!=entry['dataset_fingerprint']:
            entry['state']='dataset_changed'
        elif not any(m['project_id']==project and m['run_id']==rid and Path(m['path'])==path for m in repo.models()):
            # The worker registers best.pt just after publishing its terminal status.
            from core.training.service import verified_process
            entry['state']='pending' if verified_process(run) else 'invalid_weights'
        else:
            entry.update(state='candidate',sha256=digest(path),path=str(path))
    if dirty:
        service.store.set_setting(project,KEY,log)
    return log


def preflight(service, project, p, cancel, progress):
    base = source(service,project,p['model'])
    dataset = file(p['dataset'],'.yaml')
    root = dataset.parent
    record = next((r for r in service.store.list_runs(project) if r['kind']=='dataset' and
                   r['status']=='completed' and (Path(r['output_path'])/'data.yaml').resolve()==dataset),None)
    if not record or not (root/'version.json').is_file():
        raise ValueError('增量训练需要本项目已生成的版本，请先预览并生成增量数据集。')
    version = read(root/'version.json')
    if (version['id']!=record['id'] or version['project_id']!=project
            or digest(root/'version.json')!=json.loads(record['config']).get('version_sha256')
            or digest(root/'manifest.jsonl')!=version['manifest_sha256']):
        raise ValueError('数据版本清单或指纹已变化。')
    expected = {str(c['yolo_index']):c['name'] for c in version['classes']}
    current = [(c['class_id'],c['name']) for c in service.store.list_classes(project)]
    if expected!={str(k):v for k,v in base['names'].items()} or current!=[(c['class_id'],c['name']) for c in version['classes']]:
        raise ValueError('父模型、项目与版本的类别 ID 或名称不同，需单独验证类别变更。')
    check(cancel)
    progress(0,2,'核对原图分组、标签及训练数据指纹')
    snap = inspect_dataset(dataset,cancel=cancel.is_set)
    if ({str(k):v for k,v in snap['names'].items()}!=expected or snap['preprocessing']!=version['options']['preprocess']
            or Path(snap['root']).resolve()!=root):
        raise ValueError('类别、数据路径或预处理与版本不符。')
    with (root/'manifest.jsonl').open(encoding='utf8') as stream:
        for line in stream:
            check(cancel)
            row=json.loads(line)
            for key in ('image','label'):
                target=(root/row[key]).resolve()
                if not target.is_relative_to(root) or row.get(key+'_sha256')!=digest(target):
                    raise ValueError('文件指纹缺失或已变化，请从父版本重新生成数据集。')
    check(cancel)
    name=str(p.get('name','')).strip()
    if not name or len(name)>80 or not name.isprintable():
        raise ValueError('请输入 1 至 80 个可显示字符作为候选版本名。')
    progress(2,2,name)
    detail=dict(name=name,project_id=project,parent_model=base['model'],parent_sha256=base['sha256'],
                parent_run=base['run_id'],version=version['id'],dataset=str(dataset),
                dataset_fingerprint=snap['fingerprint'],strategy=version['strategy'],stats=version['stats'],
                preprocess=snap['preprocessing'],classes=expected,warnings=snap['warnings'])
    detail['token']=fingerprint(detail)
    changed=[{k:m[k] for k in ('filename','split','revision','included','sha256')} for m in version['inventory'] if m['changed']]
    service._training_preview=(project,detail['token'],changed)
    return dict(detail,changed=len(changed))


def launch_resume(service,project,config,checkpoint,parent):
    """Preserve candidate lineage without changing the engine's checkpoint and fingerprint checks."""
    with service.lock:
        log=reconcile(service,project)
        previous=log.get(parent)
        if previous:
            task=service.training.repository.get(parent)
            if (previous['state'] not in ('stopped','failed','interrupted','cancelled')
                    or file(task.get('last_pt'),'.pt')!=file(checkpoint,'.pt')
                    or file(previous['dataset'],'.yaml')!=file(config['dataset'],'.yaml')):
                raise ValueError('请从原任务的检查点和数据版本恢复。')
            if any(r['state'] in ('pending','candidate') and r['name'].casefold()==previous['name'].casefold()
                   for r in log.values()):
                raise ValueError('候选名称已使用。')
        run=service.training.launch(project,config,checkpoint,parent)
        if previous:
            log[run['id']]=dict(previous,state='pending',resumed_from=parent,config=config)
            service.store.set_setting(project,KEY,log)
        return run


def dispatch(service, method, p):
    project=service.project_id(p)
    if method=='candidate.source':
        return source(service,project,p['model'])
    if method=='candidate.changes':
        pid,token,changes=getattr(service,'_training_preview',(None,None,[]))
        if pid!=project or token!=p['token']:
            raise ValueError('预检已过期。')
        offset=max(0,int(p['offset']))
        return dict(items=changes[offset:offset+100])
    if method=='candidate.list':
        service.training.reconcile()
        with service.lock:
            return dict(items=reconcile(service,project))
    if method not in ('candidate.preview','candidate.launch'):
        raise ValueError('未知候选操作。')

    def work(cancel,progress):
        plan=preflight(service,project,p,cancel,progress)
        if method=='candidate.preview':
            return plan
        if p.get('confirm')!=plan['token']:
            raise ValueError('模型、版本或名称有变化，请重新预检。')
        config=dict(p['config'],model=plan['parent_model'],dataset=plan['dataset'],allow_download=False)
        TrainConfig.from_dict(config).validate()
        with service.lock:
            log=reconcile(service,project)
            for rid,entry in log.items():
                if entry['state'] in ('pending','candidate') and entry['name'].casefold()==plan['name'].casefold():
                    if entry['token']==plan['token'] and entry['config']==config:
                        return dict(task_id=rid,status='completed',duplicate=True)
                    raise ValueError('候选名称已使用。')
            check(cancel)
            run=service.training.launch(project,config,None,None)
            log[run['id']]=dict(plan,state='pending',config=config)
            service.store.set_setting(project,KEY,log)
            return dict(task_id=run['id'],status='completed',duplicate=False)
    return service.start_task(method,project,work)
