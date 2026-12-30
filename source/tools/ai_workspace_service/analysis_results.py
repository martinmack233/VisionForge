"""Read-only, project-scoped views of completed vision runs. Never runs a detector."""
import json
from pathlib import Path


def outcome(row):
    state = row.get('status', 'completed')
    if state != 'completed':
        return 'failed' if state == 'failed' else 'excluded'
    actual, predicted = row.get('ground_truth_quality'), row.get('predicted_quality')
    if actual not in ('OK', 'NG') or predicted not in ('OK', 'NG'):
        return 'pending'
    return {('OK','NG'): 'overkill', ('NG','OK'): 'miss', ('OK','OK'): 'correct_ok',
            ('NG','NG'): 'correct_ng'}[actual, predicted]


def summarize(rows):
    counts = dict.fromkeys(('overkill','miss','correct_ok','correct_ng','pending','failed','excluded'), 0)
    objects = dict(tp=0, fp=0, fn=0)
    annotated = 0
    for row in rows:
        key = outcome(row)
        counts[key] += 1
        if key in ('failed', 'excluded', 'pending') or not isinstance(row.get('truth'), list):
            continue
        matched = row.get('matching')
        if matched and all(k in matched for k in objects):
            annotated += 1
            for k in objects:
                objects[k] += matched[k]
    ok = counts['overkill'] + counts['correct_ok']
    ng = counts['miss'] + counts['correct_ng']
    return dict(counts, unpredicted=sum(r.get('predicted_quality') not in ('OK','NG') for r in rows), valid=ok+ng, true_ok=ok, true_ng=ng,
                overkill_rate=counts['overkill']/ok if ok else None,
                miss_rate=counts['miss']/ng if ng else None,
                object_counts=objects if annotated else None, annotated=annotated)


def runs(service, project):
    return dict(items=[dict(id=r['id'], kind=r['kind'], created_at=r['created_at'], model=r['model_path'],
                            dataset=r['config'].get('dataset'), split=r['summary'].get('split'), mode=r['summary'].get('mode'),
                            model_sha256=r['summary'].get('model_sha256'), status=r['status'], error=r['error'])
                       for r in service.vision.repository.list(project)
                       if r['kind'] in ('evaluation','inference')])


def load(service, project, run_id):
    repo = service.vision.repository
    run = repo.get(run_id)
    if not run or run['project_id'] != project or run['kind'] not in ('evaluation','inference'):
        raise ValueError('记录不属于当前项目。')
    if run['status'] != 'completed':
        raise ValueError('未完成的任务不能用作报告。' + (run.get('error') or run['status']))
    folder = Path(run['output_dir'])
    cached = getattr(service, '_analysis_cache', None)
    if cached and cached[0] == run_id:
        return cached[1:]
    if run['kind'] == 'evaluation':
        path = folder/'evaluation.json'
        if not path.is_file():
            raise ValueError('评估明细文件缺失，无法从汇总恢复原图判定。')
        data = json.loads(path.read_text(encoding='utf-8-sig'))
        rows = data['images']
        if data.get('status', 'completed') != 'completed' or len(rows) != run['summary'].get('image_count', len(rows)):
            raise ValueError('评估记录不完整。')
        effective = data.get('effective', {})
        if 'official' in data.get('summary', {}):
            effective = dict(mode='official', official=data['summary']['official'],
                             model_sha256=run['config'].get('model_sha256'),
                             match_iou=data['summary'].get('matching_iou'),
                             conf=data['summary'].get('confidence'))
            if run['config'].get('mode') == 'official':
                effective.update({key: run['config'][key] for key in
                                  ('imgsz','batch','iou','device','backend','split') if key in run['config']})
        for index, row in enumerate(rows):
            thumb = folder / f'thumb-{index}.png'
            row['thumbnail'] = str(thumb) if thumb.is_file() else row.get('field_thumbnail','')
            row.setdefault('unit', 'tile' if '__x' in Path(row['image']).stem and '_y' in Path(row['image']).stem else 'unknown')
    else:
        effective = {}
        rows = []
        for entry in repo.results(run_id):
            try:
                record = json.loads(Path(entry['result_path']).read_text(encoding='utf-8'))
                effective = dict(record.get('inference_config', {}), model_sha256=record.get('model_sha256'))
                rows.append(dict(image=record['source'], source_sha256=record.get('source_sha256'),
                                 prediction=record['boxes'], predicted_quality=record.get('quality'), source_id=record.get('source_image_id'),
                                 thumbnail=entry['preview_path'], batch=record.get('batch'), unit='image'))
            except (OSError, ValueError, KeyError) as exc:
                rows.append(dict(image=entry['source_path'], status='failed', error=str(exc)))
    summary = summarize(rows)
    service._analysis_cache = (run_id, effective, rows, summary)
    return effective, rows, summary


def dispatch(service, method, p):
    project = service.project_id(p)
    if method == 'analysis.runs':
        return runs(service, project)
    effective, rows, summary = load(service, project, p['run_id'])
    if method == 'analysis.results':
        offset = max(int(p.get('offset', 0)), 0)
        items = []
        for i in range(offset, min(len(rows), offset+250)):
            r = rows[i]
            boxes = (r.get('truth') or []) + (r.get('prediction') or [])
            items.append(dict(index=i, name=r.get('filename') or Path(r['image']).name, thumbnail=r.get('thumbnail'),
                              classes=sorted({b['class_id'] for b in boxes}), batch=r.get('batch'),
                              outcome=outcome(r), unit=r['unit'] if 'unit' in r else 'unknown',
                              objects={k: r['matching'][k] for k in ('tp','fp','fn')} if r.get('matching')
                              and isinstance(r.get('truth'), list) and outcome(r) not in ('failed','excluded','pending') else None))
        return dict(items=items, total=len(rows), summary=summary, effective=effective)
    index = int(p['index'])
    if not 0 <= index < len(rows):
        raise ValueError('图像索引越界。')
    row = rows[index]
    if method == 'analysis.detail':
        return dict(row, outcome=outcome(row))
    from core.training.dataset import digest
    source = Path(row['image'])
    if not source.is_absolute() or not source.is_file():
        raise ValueError('原图缺失或已移动，无法定位。')
    if method == 'analysis.preview' and row.get('source_sha256') and digest(source) != row['source_sha256']:
        raise ValueError('原图指纹已改变，已阻止错图叠加。')
    stamp = (p['run_id'], index, source.stat().st_size, source.stat().st_mtime_ns)
    if method == 'analysis.tile' and getattr(service, '_analysis_source', None) != stamp:
        raise ValueError('原图或选择已改变，请重新打开。')
    service._analysis_source = stamp
    return service.preview(dict(p, preprocess=effective.get('preprocess') or {}),
                           'tile' if method == 'analysis.tile' else 'preview', source)
