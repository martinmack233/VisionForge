"""Project-scoped, append-only review revisions. Never write to a historical run."""
from collections import defaultdict
import csv
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import uuid

from core.annotations import validate_box
from core.imaging import inspect_image
from core.inference.geometry import match_boxes
from core.training.dataset import digest
from core.training.processes import atomic_json

from analysis_results import load, summarize
from industrial import fingerprint

SETTING = 'visionforge.reviews.v1'


def ledger(service, project):
    return service.store.get_setting(project, SETTING, {})


def check(cancel):
    if cancel.is_set():
        raise InterruptedError('已取消。')


def identity(row):
    path = Path(row['image'])
    if row.get('status', 'completed') != 'completed' or not path.is_absolute() or not path.is_file():
        raise ValueError('原图缺失或记录未完成。')
    sha = digest(path)
    if row.get('source_sha256') and row['source_sha256'] != sha:
        raise ValueError('原图内容已变化，请重新导入。')
    return sha


def review_key(row, sha):
    # Only a whole-frame export shares the original pixel coordinate system.
    if row.get('unit') == 'image' and row.get('origin_sha256'):
        return row['origin_sha256']
    return sha


def held(run, row):
    effective = run['config']
    # Legacy labeled evaluations without a known split are protected too.
    if row.get('unit') == 'tile':
        return 'tile'
    if run['kind'] == 'inference' or effective.get('mode') == 'field' or effective.get('field_source'):
        return ''
    split = effective.get('split') or run['summary'].get('split') or 'unknown'
    return '' if split == 'train' else split


def protection(service, project, run, row, sha):
    direct = held(run,row)
    if direct:
        return direct
    # Importing a renamed copy of a managed holdout must not bypass review protection.
    for dataset in service.store.list_runs(project):
        if dataset['kind'] != 'dataset' or dataset['status'] != 'completed':
            continue
        expected = json.loads(dataset['config']).get('version_sha256')
        if not expected:
            continue
        cached, splits = getattr(service,'_review_splits',(None,{}))
        if expected != cached:
            manifest = Path(dataset['output_path'])/'version.json'
            if not manifest.is_file() or digest(manifest)!=expected:
                return 'unknown'
            data = json.loads(manifest.read_text(encoding='utf8'))
            splits = {m['sha256']:m['split'] for m in data['inventory']}
            service._review_splits = (expected,splits)
        split = splits.get(row.get('origin_sha256') or sha)
        return split if split in ('val','test') else ''
    return ''


def current(book, sha):
    return book[sha][-1] if book.get(sha) else {}


def info(book, sha, reserve):
    last = current(book, sha)
    return dict(latest=last, revision=last.get('id', ''), reserved=reserve or last.get('reserved', ''),
                queue_count=sum(bool(entries[-1].get('use')) for entries in book.values()),
                history=[{k: item.get(k) for k in ('time','action','quality','reason','source','use','id')}
                         for item in book.get(sha, [])[-20:][::-1]])


def revise(service, project, run, row, index, book, p, source='operator'):
    content = identity(row)
    sha = review_key(row, content)
    entries = book.setdefault(sha, [])
    prev = current(book, sha)
    if p.get('expected_revision', prev.get('id','')) != prev.get('id',''):
        raise ValueError('复判版本已变化，请重新选择图片。')
    action = p['action']
    reserve = protection(service,project,run,row,sha) or prev.get('reserved', '')
    classes = {str(c['class_id']): c['name'] for c in service.store.list_classes(project)}
    entry = dict(prev)
    if action in ('OK','NG','correct','defer','ignore'):
        boxes = []
        if action in ('NG','correct'):
            candidates = p.get('boxes')
            if candidates is None:
                candidates = prev.get('boxes') or row.get('truth') or []
            if action == 'NG' and candidates and ((prev.get('boxes') and prev.get('classes') != classes)
                    or (not prev.get('boxes') and row.get('class_names') and row['class_names'] != classes)):
                raise ValueError('真值与项目类别映射不一致，请人工修正标注。')
            size = inspect_image(Path(row['image']))
            boxes = [validate_box(b, size.width, size.height, set(map(int,classes))) for b in candidates]
            if action == 'correct' and not boxes:
                raise ValueError('请补画缺陷框，正常样本请点击确认正常。')
        entry.update(quality='NG' if action == 'correct' else action, boxes=boxes,
                     classes=classes, use='', reason=str(p.get('reason','')).strip(),
                     batch=str(p.get('batch') or row.get('batch') or '').strip(),
                     part=str(p.get('part',prev.get('part',''))).strip())
    elif action == 'undo':
        # Append a compensating revision; skip queue-only events when undoing a decision.
        decisions = [i for i, e in enumerate(entries) if e['action'] not in ('queue','remove','replacement','validation','promote')]
        if not decisions:
            raise ValueError('没有可撤销的复判。')
        i = decisions[-1]
        entry = dict(entries[i-1]) if i else dict(quality='pending', boxes=[], reason='', part='', batch='')
        entry['use'] = ''
    elif action == 'remove':
        if not prev.get('use'):
            raise ValueError('样本不在队列中。')
        entry['use'] = ''
    elif action in ('queue','replacement','validation','promote'):
        if prev.get('quality') not in ('OK','NG'):
            raise ValueError('请先人工确认正常或缺陷。')
        if prev['quality'] == 'NG' and not prev['boxes']:
            raise ValueError('只有图片级 NG，加入训练前请补标缺陷框。')
        if reserve and not (action == 'promote' and reserve == 'test' and p.get('approved') is True):
            raise ValueError('验证集、验收集或独立切片受保护，不能直接进入训练。')
        if action == 'promote' and (reserve != 'test' or p.get('approved') is not True):
            raise ValueError('需明确批准验收样本变更。')
        if classes != prev.get('classes'):
            raise ValueError('项目类别已改变，请重新复核。')
        use = {'queue':'train','replacement':'test','validation':'val','promote':'approved_train'}[action]
        part = str(p.get('part',prev['part'])).strip()
        batch = str(p.get('batch',prev['batch'])).strip()
        if (prev.get('use'),prev['part'],prev['batch']) == (use,part,batch):
            return info(book, sha, reserve)
        entry.update(use=use,part=part,batch=batch)
    else:
        raise ValueError('未知复判操作。')
    entry.update(id=uuid.uuid4().hex, previous=prev.get('id'), action=action, source=source,
                 time=datetime.now(timezone.utc).isoformat(), run_id=run['id'], index=index,
                 image=row['image'], filename=row.get('filename') or Path(row['image']).name,
                 sha256=content, source_id=row.get('source_id') or sha, reserved=reserve,
                 origin_sha256=row.get('origin_sha256') if row.get('unit') == 'image' else None)
    entries.append(entry)
    return info(book, sha, reserve)


def csv_changes(service, project, run, rows, book, p, cancel, progress):
    path = Path(p['path'])
    if not path.is_absolute() or not path.is_file():
        raise ValueError('请选择 UTF-8 CSV 文件。')
    by_key = defaultdict(set)
    for i, row in enumerate(rows):
        for value in (row.get('filename'), row['image'], Path(row['image']).name, row.get('source_sha256'),
                      row.get('original_path')):
            if value:
                by_key[os.path.normcase(value)].add(i)
    report, groups = [], defaultdict(list)
    with path.open(encoding='utf-8-sig', newline='') as stream:
        reader = csv.DictReader(stream)
        if not {'file','quality'} <= set(reader.fieldnames or []):
            raise ValueError('CSV 必须有 file,quality 两列，可选 reason,batch,part。')
        for line, fields in enumerate(reader, 2):
            check(cancel)
            key = (fields.get('file') or '').strip()
            matches = by_key[os.path.normcase(key)]
            state = 'unmatched' if not matches else 'ambiguous' if len(matches)>1 else 'ready'
            quality = (fields.get('quality') or '').strip().upper()
            if quality not in ('OK','NG'):
                state = 'invalid'
            item = dict(line=line, file=key, quality=quality, status=state, reason=fields.get('reason') or '',
                        batch=fields.get('batch') or '', part=fields.get('part') or '')
            report.append(item)
            if state == 'ready':
                idx = next(iter(matches))
                item.update(index=idx, target=rows[idx].get('filename') or Path(rows[idx]['image']).name)
                try:
                    sha = review_key(rows[idx],identity(rows[idx]))
                except ValueError:
                    item['status'] = 'changed'
                    continue
                item.update(sha256=sha, revision=current(book, sha).get('id'))
                groups[sha].append(item)
    for sha, group in groups.items():
        prior = current(book, sha).get('quality')
        if len({(r['quality'],r['part'],r['batch']) for r in group}) > 1 or (
                prior in ('OK','NG') and group[0]['quality'] != prior):
            for item in group:
                item['status'] = 'conflict'
        else:
            for item in group[1:]:
                item['status'] = 'duplicate'
            if prior == group[0]['quality']:
                group[0]['status'] = 'duplicate'
    token = fingerprint([project, run['id'], report])
    ready = [item for item in report if item['status']=='ready']
    if p.get('confirm'):
        if token != p['confirm']:
            raise ValueError('清单或复判已变化，请重新预览。')
        for n,item in enumerate(ready):
            check(cancel)
            i = item['index']
            revise(service,project,run,rows[i],i,book,dict(item,action=item['quality']),source='csv')
            progress(n+1,len(ready),item['file'])
        check(cancel)
        service.store.set_setting(project,SETTING,book)
    # Keep task history small. Page through the full mapping separately.
    service._review_csv = (project, token, report)
    return dict(token=token, total=len(report), ready=len(ready), applied=len(ready) if p.get('confirm') else 0)


def publish(service, project, mode, cfg, rows, cancel):
    check(cancel)
    run = service.vision.create_run(project, 'evaluation', cfg.get('model') or mode, cfg)
    try:
        summary = dict(summarize(rows), mode=mode, image_count=len(rows), split=cfg.get('split'),
                       model_sha256=cfg.get('model_sha256'))
        cfg = dict(cfg,run_id=run['id'],project_id=project)
        atomic_json(Path(run['output_dir'])/'evaluation.json',
                    dict(schema=2,status='completed',effective=cfg,summary=summary,images=rows))
        check(cancel)
        service.vision.repository.update(run['id'],'completed',summary)
    except Exception as exc:
        service.vision.repository.update(run['id'],'stopped' if cancel.is_set() else 'failed',error=str(exc))
        raise
    return dict(id=run['id'], count=len(rows))


def field_import(service, project, p, cancel, progress):
    from core.importer import ImageImporter
    paths = [Path(path) for path in p['paths']]
    if not paths or not all(path.is_absolute() and path.is_file() for path in paths):
        raise ValueError('请选择现场原图。')
    cfg = dict(mode='field',dataset='Field')
    predictions = {}
    if p.get('prediction_run'):
        original, prior, _ = load(service,project,p['prediction_run'])
        source = service.vision.repository.get(p['prediction_run'])
        if source['kind'] != 'inference':
            raise ValueError('请选择同项目已完成的推理记录。')
        for index,record in enumerate(prior):
            sha = record.get('source_sha256')
            if not sha or record.get('status','completed') != 'completed':
                continue
            if sha in predictions and predictions[sha]['prediction']!=record['prediction']:
                raise ValueError('同一内容存在不同预测，请直接选择原推理记录。')
            predictions[sha] = dict(prediction=record['prediction'],predicted_quality=record.get('predicted_quality'),
                                    prediction_index=index,prediction_run=source['id'])
        cfg = dict(original,**cfg,model=source['model_path'],prediction_run=source['id'])
    result = ImageImporter(service.store).import_paths(project,paths,False,cancel,progress)
    check(cancel)
    if result.errors:
        raise ValueError('；'.join(result.errors[:5]))
    snapshot = service.store.snapshot(project)
    by_path = {r['source_key']:r for r in snapshot['images']}
    rows = []
    for path in dict.fromkeys(paths):
        check(cancel)
        image = by_path[os.path.normcase(str(path.resolve()))]
        managed = service.store.paths.absolute(image['managed_path'])
        sha = digest(managed)
        if sha != digest(path):
            raise ValueError('相同来源路径内容已改变，请为新原图另存文件名。')
        rows.append(dict(image=str(managed), source_id=image['id'], filename=path.name, original_path=str(path),
                         source_sha256=sha, unit='image', batch=image['batch'], prediction=[],
                         width=image['width'],height=image['height'],
                         field_thumbnail=str(service.store.paths.absolute(image['thumbnail_path']))))
        if sha in predictions:
            rows[-1].update(predictions[sha])
    return publish(service,project,'field',cfg,rows,cancel)


def reanalyze(service,project,run,cfg,rows,book,cancel,progress):
    copies = []
    for i,row in enumerate(rows):
        check(cancel)
        copy = dict(row)
        if row.get('status','completed') != 'completed':
            copies.append(copy)
            continue
        review = current(book,review_key(row,row.get('source_sha256') or identity(row)))
        if review:
            copy.update(review_id=review['id'])
            quality = review.get('quality')
            if quality in ('OK','NG'):
                truth = review['boxes'] if review['boxes'] or quality=='OK' else None
                copy.update(ground_truth_quality=quality,truth=truth,matching=None)
                if truth is not None and row.get('predicted_quality') in ('OK','NG') and cfg.get('match_iou') is not None:
                    copy['matching'] = match_boxes(truth,row['prediction'],cfg['match_iou'])
            elif quality in ('ignore','defer'):
                copy.update(ground_truth_quality=None,truth=None,matching=None)
                if quality=='ignore':
                    copy['status']='ignored'
        copies.append(copy)
        progress(i+1,len(rows),Path(row['image']).name)
    effective = dict(cfg,mode='reviewed',parent_run=run['id'],model=run['model_path'],
                     split=cfg.get('split') or run['summary'].get('split'),
                     field_source=not held(run,{}), truth_rule=dict(source='review_then_original'))
    return publish(service,project,'reviewed',effective,copies,cancel)


def dispatch(service, method, p):
    project = service.project_id(p)
    if method == 'review.field':
        return service.start_task('review-field',project,lambda c,pr:field_import(service,project,p,c,pr))
    if method == 'review.mapping':
        pid,token,report = getattr(service,'_review_csv',(None,None,[]))
        if pid!=project or token!=p['token']:
            raise ValueError('请重新预览清单。')
        offset=max(0,int(p.get('offset',0)))
        return dict(items=report[offset:offset+100],total=len(report))
    book = ledger(service, project)
    if method == 'review.queue':
        return dict(items=[{k:e[-1].get(k) for k in ('id','filename','quality','use','sha256','run_id','index','part','batch')}
                           for e in book.values() if e[-1].get('use')])
    cfg, rows, _ = load(service, project, p['run_id'])
    run = service.vision.repository.get(p['run_id'])
    if method == 'review.csv':
        return service.start_task('review-csv',project,lambda c,pr:csv_changes(service,project,run,rows,book,p,c,pr))
    if method == 'review.reanalyze':
        return service.start_task('review-analysis', project, lambda c,pr:reanalyze(service,project,run,cfg,rows,book,c,pr))
    index = int(p['index'])
    if not 0 <= index < len(rows):
        raise ValueError('图片索引越界。')
    row = rows[index]
    if method == 'review.get':
        sha = review_key(row,row.get('source_sha256') or identity(row))
        return info(book,sha,protection(service,project,run,row,sha))
    if method != 'review.save':
        raise ValueError('未知复判命令。')
    service._guard_edit(project)
    result = revise(service,project,run,row,index,book,p)
    service.store.set_setting(project,SETTING,book)
    return result
