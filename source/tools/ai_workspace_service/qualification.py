"""Pair frozen observations. Threshold experiments rerun the detector on validation inputs."""
from collections import Counter, defaultdict
import json
import yaml
from pathlib import Path
import uuid

from analysis_results import load, outcome, summarize
from core.inference.backend import DetectorBackend
from core.inference.config import quality
from core.inference.geometry import match_boxes
from core.inference.service import detect_raster
from core.training.dataset import digest
from core.training.processes import atomic_json
from industrial import candidate_policy, checked_profile, classes, evaluate, file_set, fingerprint, retained
from review_flow import check

SETTINGS='visionforge.acceptance.v1'
CONFIG=('backend','device','preprocess','conf','imgsz','batch','iou','tiled','tile_width','tile_height',
        'overlap','merge_iou','max_det','class_ids','ng_classes','ng_min_count','match_iou')


def directory(service,project):
    return service.store.paths.absolute(service.store.get_project(project)['data_dir'])/'qualification'


def report(service,project,key):
    path=directory(service,project)/(uuid.UUID(key).hex+'.json')
    data=json.loads(path.read_text(encoding='utf8'))
    if data['project_id']!=project:
        raise ValueError('分析不属于本项目。')
    return data


def limits(options):
    result={}
    for key in ('miss_rate','overkill_rate'):
        raw=options.get(key)
        if raw is not None and str(raw).strip():
            value=float(raw)
            if not 0<=value<=1:
                raise ValueError('比率上限应在 0 到 1 之间，留空表示未设。')
            result[key]=value
    return result


def passes(summary,rules):
    return all(summary[k] is not None and summary[k]<=v for k,v in rules.items())


def identity(row):
    return row.get('sample_id') or row.get('source_sha256')


def truth(row):
    boxes=sorted([int(b['class_id']),*(float(b[k]) for k in ('x','y','w','h'))] for b in row.get('truth') or [])
    return fingerprint([row.get('source_sha256'),row.get('label_sha256'),row.get('review_id'),
                        row.get('ground_truth_quality'),row.get('truth') is None,boxes])


def category_counts(rows,iou):
    counts=defaultdict(lambda:dict(tp=0,fp=0,fn=0))
    for row in rows:
        if not isinstance(row.get('truth'),list) or outcome(row) in ('pending','excluded','failed'):
            continue
        actual,pred=row['truth'],row['prediction']
        m=match_boxes(actual,pred,iou)
        for pair in m['matches']:
            counts[str(actual[pair['truth']]['class_id'])]['tp']+=1
        for key,boxes,metric in [('unmatched_truth',actual,'fn'),('unmatched_predictions',pred,'fp')]:
            for i in m[key]:
                counts[str(boxes[i]['class_id'])][metric]+=1
    return dict(counts)


def indexed(rows):
    result=defaultdict(list)
    for i,r in enumerate(rows):
        result[identity(r)].append((i,r))
    return result


def issues(cfg):
    errors=[]
    path=Path(cfg.get('model') or '')
    if not path.is_file() or not cfg.get('model_sha256') or digest(path)!=cfg['model_sha256']:
        errors.append('模型缺失或指纹不符')
    if cfg.get('backend')=='onnx':
        deploy=path.with_name('deployment.json') if path.name else path
        if not deploy.is_file() or digest(deploy)!=cfg.get('deployment_sha256'):
            errors.append('部署文件缺失或指纹不符')
    return errors


def compare(left,right,options,cancel):
    a,x=left
    b,y=right
    rules=limits(options)
    critical=classes(options.get('critical',''))
    diffs={k:[a.get(k),b.get(k)] for k in CONFIG if a.get(k)!=b.get(k)}
    errors=['A '+i for i in issues(a)]+['B '+i for i in issues(b)]
    if not x or not y:
        errors.append('样本为空')
    if diffs and not options.get('profiles'):
        errors.append('模型对比要求参数一致，请核对差异或选择部署配置对比')
    if a.get('split')!='test' or b.get('split')!='test':
        errors.append('仅独立验收集可判定通过')
    else:
        for side,(cfg,rows) in (('A',left),('B',right)):
            try:
                verify_inputs(cfg,rows,cancel)
            except InterruptedError:
                raise
            except (ValueError,KeyError,OSError,TypeError,yaml.YAMLError) as exc:
                errors.append(f'{side} 验收集未通过独立性与完整性核对：{exc}')
    for k in ('dataset_sha256','labels_sha256','truth_rule','match_iou'):
        if not a.get(k) or a.get(k)!=b.get(k):
            errors.append('版本或真值口径不一致 '+k)
    if a.get('backend')!='onnx' or b.get('backend')!='onnx' or any(c.get('device')!='cpu' for c in (a,b)):
        errors.append('非 ONNX CPU 结果，仅供研究')
    left_map,right_map=indexed(x),indexed(y)
    items=[]
    for key in sorted(left_map.keys() | right_map.keys(),key=str):
        check(cancel)
        u,v=left_map[key],right_map[key]
        for pos in range(max(len(u),len(v))):
            ia,ra=u[pos] if pos<len(u) else (None,{})
            ib,rb=v[pos] if pos<len(v) else (None,{})
            old,new=outcome(ra),outcome(rb)
            if not key or len(u)!=1 or len(v)!=1:
                group='unpaired'
            elif old in ('pending','failed','excluded') or new in ('pending','failed','excluded'):
                group='invalid'
            elif truth(ra)!=truth(rb) or ra.get('class_names')!=rb.get('class_names'):
                group='truth_changed'
            else:
                bad=('miss','overkill')
                group=('both_wrong' if new in bad else 'fixed') if old in bad else ('added' if new in bad else 'correct')
            missed=[]
            if group in ('added','both_wrong','correct','fixed') and isinstance(rb.get('truth'),list):
                if new=='miss' and old!='miss':
                    missed.extend(z['class_id'] for z in rb['truth'])
                def missing(r):
                    m=match_boxes(r['truth'],r['prediction'],float(b.get('match_iou') or .5))
                    return {fingerprint([z[k] for k in ('class_id','x','y','w','h')]):z['class_id']
                            for i in m['unmatched_truth'] for z in [r['truth'][i]]}
                prior,current=missing(ra),missing(rb)
                missed.extend(current[i] for i in current.keys()-prior.keys())
            row=ra or rb
            items.append(dict(key=key,filename=row.get('filename') or Path(row['image']).name,group=group,
                              left=ia,right=ib,before=old,after=new,critical=sorted(critical.intersection(missed)),
                              error=ra.get('error') or rb.get('error') or ''))
    groups=dict(Counter(i['group'] for i in items))
    if critical:
        known={int(k) for row in y for k in (row.get('class_names') or {})}
        if critical-known:
            errors.append('关键类别 ID 不在已核对的类别表内')
    if any(k in groups for k in ('unpaired','invalid','truth_changed')):
        errors.append('样本、状态或人工真值未完全配对，禁止判定改善')
    before,after=summarize(x),summarize(y)
    delta={k:None if errors or before[k] is None or after[k] is None else 100*(after[k]-before[k])
           for k in ('miss_rate','overkill_rate')}
    critical_count=sum(bool(i['critical']) for i in items)
    covered={int(box['class_id']) for row in y for box in (row.get('truth') or [])}
    missing_critical=sorted(critical-covered)
    verdict='incomplete' if errors else 'unset' if not rules and not critical else (
        'insufficient' if missing_critical or any(after[k] is None for k in rules) else
        'passed' if passes(after,rules) and not critical_count else 'failed')
    return dict(kind='compare',left=a.get('run_id'),right=b.get('run_id'),profiles=[a,b],differences=diffs,
                model_hashes=[a.get('model_sha256'),b.get('model_sha256')],
                errors=errors,verdict=verdict,groups=groups,items=items,before=before,after=after,delta=delta,
                critical_count=critical_count,limits=rules,critical=sorted(critical),missing_critical=missing_critical,
                categories=[category_counts(rows,cfg.get('match_iou') or .5) for cfg,rows in (left,right)])


def live(service,project,p,cancel,progress):
    results=[]
    for side in ('baseline','candidate'):
        check(cancel)
        cfg=dict(p[side],split='test',backend='onnx',device='cpu')
        verified=service.inspect_deployment(dict(model_path=cfg['model'],image_size=cfg['imgsz'],batch=cfg['batch']))
        if cfg.get('deployment_sha256') and cfg['deployment_sha256']!=verified['deployment_sha256']:
            raise ValueError('节点部署指纹已变化。')
        run=evaluate(service.vision,project,cfg,p['dataset'],cancel,progress)
        check(cancel)
        if run['status']!='completed':
            raise ValueError(run.get('error') or '部署复验失败。')
        results.append(load(service,project,run['id'])[:2])
    return results


def dispatch(service,method,p):
    project=service.project_id(p)
    if method=='study.settings':
        return service.store.get_setting(project,SETTINGS,{})
    if method=='study.rows':
        cached=getattr(service,'_last_study',{})
        data=cached if cached.get('id')==p['id'] and cached.get('project_id')==project else report(service,project,p['id'])
        offset=max(0,int(p.get('offset',0)))
        return dict(items=data['items'][offset:offset+100],total=len(data['items']))
    if method not in ('study.live','study.compare','study.sweep'):
        raise ValueError('未知分析操作。')

    def work(cancel,progress):
        if method=='study.sweep':
            data=sweep(service,project,p,cancel,progress)
        else:
            runs=live(service,project,p,cancel,progress) if method=='study.live' else [
                load(service,project,p[key])[:2] for key in ('left','right')]
            data=compare(*runs,p,cancel)
            data['node']=p.get('node') if method=='study.live' else None
            if method=='study.live':
                data['candidate_options']=runs[1][0]
            data.update(left=runs[0][0].get('run_id') or p.get('left'),right=runs[1][0].get('run_id') or p.get('right'))
        check(cancel)
        data.update(id=uuid.uuid4().hex,project_id=project,total=len(data['items']))
        target=directory(service,project)
        target.mkdir(parents=True,exist_ok=True)
        atomic_json(target/(data['id']+'.json'),data)
        if method!='study.sweep':
            service.store.set_setting(project,SETTINGS,{k:p.get(k,'') for k in ('miss_rate','overkill_rate','critical')})
        service._last_study=data
        return {k:v for k,v in data.items() if k not in ('items','profiles')}
    return service.start_task(method,project,work)



def validation_inputs(cfg,rows,cancel):
    if cfg.get('split')!='val' or not rows or not cfg.get('labels_sha256') or issues(cfg):
        raise ValueError('请选择模型与标签指纹完整的工业验证集记录。验收集不能用于搜索。')
    return verify_inputs(cfg,rows,cancel)


def verify_inputs(cfg,rows,cancel):
    """Recheck the evaluated split against disk and hold out sibling splits by content and group."""
    from core.training.dataset import split_files
    dataset=Path(cfg['dataset'])
    split=cfg['split']
    raw=yaml.safe_load(dataset.read_text(encoding='utf-8-sig'))
    root=Path(raw.get('path') or dataset.parent)
    if not root.is_absolute():
        root=dataset.parent/root
    names,records=file_set(dataset,split)
    hashes={str(Path(r['image']).resolve()):r.get('source_sha256') for r in rows}
    labels={str(Path(r['image']).resolve()):r.get('label_sha256') for r in rows}
    if fingerprint([labels.get(str(r['path'].resolve())) for r in records])!=cfg.get('labels_sha256'):
        raise ValueError('标签版本或成员已变化。')
    if fingerprint([digest(dataset),split,[hashes.get(str(r['path'].resolve())) for r in records]])!=cfg.get('dataset_sha256'):
        raise ValueError('数据集配置或成员已变化。')
    holdout=set()
    for other in ('train','val','test'):
        if other==split or not raw.get(other):
            continue
        for path in split_files(raw[other],root):
            check(cancel)
            holdout.add(digest(path))
    manifest=root/'manifest.jsonl'
    if not manifest.exists() and any(row.get('unit')=='tile' for row in rows):
        raise ValueError('独立切片缺少原图分组清单。')
    if manifest.exists():
        groups,others=set(),set()
        with manifest.open(encoding='utf-8-sig') as stream:
            for line in stream:
                check(cancel)
                tile=json.loads(line)
                keys=groups if tile['split']==split else others
                keys.update((k,tile[k]) for k in ('group','source_id','source_sha256') if tile.get(k) is not None)
        if groups & others:
            raise ValueError('同一原图或分组跨集合，无法确认样本独立。')
    available={str(r['path'].resolve()):r for r in records}
    if len(available)!=len(rows) or len({r['image'] for r in rows})!=len(rows):
        raise ValueError('样本成员已变化。')
    for row in rows:
        check(cancel)
        entry=available.get(str(Path(row['image']).resolve()))
        if not entry or digest(entry['path'])!=row['source_sha256'] or digest(entry['label'])!=row['label_sha256']:
            raise ValueError('图片或标签已变化。')
        if row['source_sha256'] in holdout:
            raise ValueError('不同集合有重复图，无法确认样本独立。')
    return names


def choose(points,goal,rules,original):
    if goal not in ('miss_rate','overkill_rate'):
        raise ValueError('未知调参目标。')
    secondary='overkill_rate' if goal=='miss_rate' else 'miss_rate'
    valid=[v for v in points if v[goal] is not None and passes(v,rules)]
    if not valid:
        return None
    best=min(valid,key=lambda v:(v[goal],v[secondary] if v[secondary] is not None else 1,
                                 abs(v['threshold']-original),v['threshold']))
    return best['threshold']


def threshold_advice(points, best):
    """Keep the numerical optimum for analysis, even when it is unsafe to preselect."""
    point = next((p for p in points if p['threshold'] == best), None)
    if not points or not points[0].get('true_ok') or not points[0].get('true_ng'):
        return 'one_sided'
    if point is None:
        return 'no_match'
    if point['annotated'] != point['valid'] or not point.get('object_counts'):
        return 'unverified'
    if point['miss'] or point['object_counts']['fn']:
        return 'misses'
    return 'candidate'


def sweep(service,project,p,cancel,progress):
    cfg,all_rows,_=load(service,project,p['run_id'])
    names=validation_inputs(cfg,all_rows,cancel)
    scores=sorted({float(s) for s in p['thresholds']})
    if not 1<=len(scores)<=51 or any(not 0<=s<=1 for s in scores):
        raise ValueError('请输入 1 至 51 个不同的全局阈值，范围 0 到 1。')
    subset=classes(p.get('classes',''))
    if subset-set(names):
        raise ValueError('筛选类别 ID 不在模型中。')
    batch=p.get('batch','').strip()
    # Cohort filters never depend on the threshold or predictions. Keep confirmed negatives.
    rows=[(i,r) for i,r in enumerate(all_rows) if outcome(r) not in ('pending','failed','excluded')
          and (not batch or r.get('batch')==batch) and (not subset or r['ground_truth_quality']=='OK'
          or any(z['class_id'] in subset for z in (r.get('truth') or [])))]
    if not rows:
        raise ValueError('没有符合条件且真值已知的验证图。')
    keep=set(cfg.get('class_ids') or [])
    goal=p.get('goal','miss_rate')
    rules=limits(p)
    points,changes=[],[]
    for step,score in enumerate(scores):
        check(cancel)
        profile=checked_profile(service.vision,project,dict(cfg,conf=score,class_ids=','.join(map(str,keep))))
        if profile.preprocess!=cfg.get('preprocess'):
            raise ValueError('预处理已变化，请先重新评估。')
        observations=[]
        with candidate_policy(keep, profile), DetectorBackend(profile,'threshold-'+uuid.uuid4().hex) as backend:
            if backend.names!=names:
                raise ValueError('模型类别表不一致。')
            for n,(index,row) in enumerate(rows):
                check(cancel)
                path=Path(row['image'])
                result,_=detect_raster(path,backend,profile,cancel)
                if digest(path)!=row['source_sha256']:
                    raise ValueError('搜索期间输入发生变化。')
                pred=retained(result['boxes'],keep)
                decision=quality(pred,profile)
                actual=row['ground_truth_quality']
                truth=row.get('truth')
                matched=match_boxes(truth,pred,float(cfg.get('match_iou') or .5)) if isinstance(truth,list) else None
                observations.append(dict(predicted_quality=decision,ground_truth_quality=actual,truth=truth,matching=matched))
                changes.append(dict(threshold=score,index=index,filename=row.get('filename') or path.name,
                    before=row['predicted_quality'],after=decision,actual=actual,changed=decision!=row['predicted_quality'],
                    scores=[b['confidence'] for b in pred],original=[b['confidence'] for b in row['prediction']]))
                progress(step*len(rows)+n+1,len(rows)*len(scores),f'{score:g} · {path.name}')
        points.append(dict(summarize(observations),threshold=score))
    if issues(cfg):
        raise ValueError('搜索期间模型或部署发生变化。')
    best=choose(points,goal,rules,cfg['conf'])
    return dict(kind='sweep',run_id=p['run_id'],items=changes,points=points,best=best,goal=goal,limits=rules,
                advice=threshold_advice(points,best),
                original=cfg['conf'],model=cfg['model'],model_sha256=cfg['model_sha256'],classes=sorted(subset),
                batch=batch,count=len(rows),excluded=len(all_rows)-len(rows),profiles=[cfg])
