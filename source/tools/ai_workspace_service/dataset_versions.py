"""Versioned, project-local dataset plans. Split original sources before the first crop."""
from collections import Counter, defaultdict
import json
from pathlib import Path
import re
import tempfile
import uuid

from networkx.utils import UnionFind

from core.annotations import clip_box, tile_grid, validate_box
from core.dataset_builder import DatasetBuilder, SPLITS, split_sources, validate_dataset
from core.imaging import inspect_image
from core.preprocessing import PreprocessConfig
from core.training.dataset import digest
from core.training.processes import atomic_json
from industrial import fingerprint
from review_flow import check, ledger


def history(service, project):
    return [r for r in service.store.list_runs(project)
            if r['kind'] == 'dataset' and r['status'] == 'completed']


def labels(boxes):
    return fingerprint(sorted((int(b['class_id']), *(float(b[k]) for k in ('x','y','w','h'))) for b in boxes))


def read_parent(service, project, parent_id, classes, warnings, cancel):
    runs = history(service, project)
    if not runs and not parent_id:
        return {}
    run = next((r for r in runs if r['id'] == parent_id), None)
    if not run:
        raise ValueError('请选择本项目已完成的数据集作为父版本，避免重新划分历史验收集。')
    root = Path(run['output_path'])
    manifest = root/'version.json'
    expected = json.loads(run['config']).get('version_sha256')
    if expected:
        if not manifest.is_file() or digest(manifest) != expected:
            raise ValueError('父版本清单缺失或指纹不符，禁止猜测历史划分。')
        data = json.loads(manifest.read_text(encoding='utf8'))
        if data['project_id'] != project or data['id'] != parent_id:
            raise ValueError('父版本归属不符。')
        members = data['inventory']
    else:
        warnings.append('旧版重建预览：沿用 run.json 的划分。缺少当时的内容指纹、工件和修订号，使用当前原图核对。')
        if not (root/'run.json').is_file():
            raise ValueError('旧版缺少原图清单 run.json，无法确认来源、标签或验收集。请恢复原清单。')
        data = json.loads((root/'run.json').read_text(encoding='utf8'))
        if data.get('project_id') != project or data.get('run_id') != parent_id:
            raise ValueError('旧版清单与项目或记录不一致。')
        if not (root/'manifest.jsonl').is_file():
            warnings.append('缺少切片清单，无法回查旧版切片映射。')
        members = []
        for row in data.get('sources', []):
            check(cancel)
            path = service.store.paths.absolute(row['managed_path'])
            if not path.is_file():
                raise ValueError('旧版缺少原图：'+row['filename'])
            members.append(dict(sha256=digest(path), source_ids=[row['source_id']], split=row['split'],
                                revision=labels(row['annotations']), batches=[row['batch']] if row.get('batch') else []))
    if not members or any(m['split'] not in SPLITS for m in members):
        raise ValueError('父版本的原图或划分不完整。')
    if [(c['yolo_index'], c['class_id'], c['name']) for c in data['classes']] != classes:
        raise ValueError('类别 ID、顺序、名称或数量变化。请先核实并恢复原类别映射。')
    old = {}
    for m in members:
        sha = m['sha256']
        if sha in old:
            if (old[sha]['split'],old[sha]['revision']) != (m['split'],m['revision']):
                raise ValueError('历史重复图存在跨集合泄漏或标注冲突。')
            old[sha]['source_ids'].extend(m['source_ids'])
            old[sha]['batches'].extend(m['batches'])
        else:
            old[sha] = m
    return old


def inventory(service, project, snapshot, old, skipped, warnings, cancel, progress):
    book = ledger(service, project)
    names = {str(c['class_id']): c['name'] for c in snapshot['classes']}
    known = {sid: sha for sha,m in old.items() for sid in m['source_ids']}
    originals = defaultdict(list)
    by_id = {}
    for n, image in enumerate(snapshot['images']):
        check(cancel)
        path = service.store.paths.absolute(image['managed_path'])
        if not path.is_file():
            raise ValueError('缺少项目原图：'+image['filename'])
        sha = digest(path)
        if image['id'] in known and known[image['id']] != sha:
            raise ValueError('历史原图内容变化：'+image['filename'])
        by_id[image['id']] = sha
        originals[sha].append(image)
        progress(n+1,len(snapshot['images']),image['filename'])

    decisions = {}
    for entries in book.values():
        check(cancel)
        decision = entries[-1]
        sid = decision['source_id']
        sha = decision['sha256']
        # A full-size, preprocessed export may differ byte-for-byte from its managed original.
        if decision.get('origin_sha256'):
            sha = decision['origin_sha256']
            if decision['use'] and by_id.get(sid) != sha:
                prior = old.get(sha,{})
                if sid not in prior.get('source_ids',[]) or not prior.get('managed_path'):
                    raise ValueError('评估对应的项目原图已缺失或变化。')
                path = service.store.paths.absolute(prior['managed_path'])
                if not path.is_file() or digest(path)!=sha:
                    raise ValueError('评估对应的历史原图已缺失或变化。')
                if sha not in originals:
                    originals[sha].append(dict(prior,reviewed=False,annotations=[]))
        if sha in decisions and decisions[sha]['use'] and decision['use']:
            raise ValueError('同一原图存在多条入队标注，请先移除重复项。')
        if sha not in decisions or decision['use']:
            decisions[sha] = decision
        if not decision['use']:
            continue
        if names != decision['classes']:
            raise ValueError('复判时的类别 ID 或名称已改变。')
        path = Path(decision['image'])
        if not path.is_file() or digest(path) != decision['sha256']:
            raise ValueError('复判原图已缺失或变化：'+decision['filename'])
        if sid in by_id and by_id[sid] != sha:
            raise ValueError('同源图缺少可信原图指纹，请导入原图复核。')
        if sha not in originals:
            size = inspect_image(path)
            originals[sha].append(dict(id=sid, source_path=str(path), managed_path=str(path),
                filename=decision['filename'], width=size.width, height=size.height,
                reviewed=False, annotations=[], batch=decision['batch']))

    items = []
    for sha, images in sorted(originals.items()):
        check(cancel)
        prior = old.get(sha,{})
        review = decisions.get(sha,{})
        use = review.get('use','')
        if use == 'approved_train' and prior.get('split') == 'train' and prior['revision'] == review['id']:
            use = 'train'
        confirmed = [i for i in images if i['reviewed']]
        if not use and (not confirmed or (review and review.get('quality') != 'pending')):
            if prior and prior['split'] in ('test','val') and confirmed:
                warnings.append('受保护样本的复判仅用于报告，保留项目标注：'+images[0]['filename'])
            else:
                skipped['not_queued' if review else 'unreviewed'] += 1
                continue
        if any(re.search(r'__x\d+_y\d+$', Path(i['filename']).stem) for i in images) and not review.get('origin_sha256'):
            raise ValueError('疑似独立切片，无法验证同源关系，请使用原图：'+images[0]['filename'])
        if len({labels(i['annotations']) for i in confirmed}) > 1:
            raise ValueError('重复图标注冲突：'+images[0]['filename'])
        if len(images) > 1:
            skipped['duplicate'] += len(images)-1
        image = (confirmed or images)[0]
        boxes = review['boxes'] if use else image['annotations']
        if use and confirmed and labels(boxes) != labels(image['annotations']):
            warnings.append('复判与项目标注不同，本版使用已入队的人工修订：'+image['filename'])
        for b in boxes:
            validate_box(b,image['width'],image['height'],set(map(int,names)))
        revision = review['id'] if use else labels(boxes)
        batches = set(prior.get('batches',[])) | {i['batch'] for i in images} | {review.get('batch','')}
        ids = set(prior.get('source_ids',[])) | {i['id'] for i in images}
        if review:
            ids.add(review['source_id'])
        parts = set(prior.get('parts',[])) | {review.get('part','')}
        item = {k:image[k] for k in ('filename','managed_path','source_path','width','height')}
        item.update(id=prior.get('id') or image['id'], source_ids=sorted(ids), sha256=sha, reviewed=True,
                    annotations=boxes, revision=revision, changed=revision != prior.get('revision'),
                    batch=review.get('batch') or image['batch'], batches=sorted(batches-{''}),
                    parts=sorted(parts-{''}), use=use or 'project', reserved=review.get('reserved',''),
                    review_id=review.get('id') if use else None)
        items.append(item)
    if old.keys() - {m['sha256'] for m in items}:
        raise ValueError('历史样本缺失、取消复核或已移出队列。请恢复原图并重新确认，禁止静默删除。')
    if not items:
        raise ValueError('没有可用样本。请明确复核正常图或补标缺陷后加入队列。')
    return items


def assign(items, old, options, warnings):
    # Components are transitive: A and B may share a part, while B and C share a batch.
    sets = UnionFind()
    batch = options['grouping']=='batch'
    for item in items:
        keys = [('source',sid) for sid in item['source_ids']] + [('part',p) for p in item['parts']]
        if batch:
            keys.extend(('batch',b) for b in item['batches'])
        sets.union(item['sha256'],*keys)
    groups = defaultdict(list)
    for item in items:
        groups[sets[item['sha256']]].append(item)
    grouped = {fingerprint(sorted(m['sha256'] for m in g)):g for g in groups.values()}
    assignments = {}
    promotions = replacements = 0
    for key, group in grouped.items():
        locked = set()
        for m in group:
            prev = old.get(m['sha256'])
            split = prev['split'] if prev else None
            if m['use']=='approved_train':
                if split != 'test':
                    raise ValueError('批准转训必须选择包含该验收图的父版本。')
                promotions += 1
                split = 'train'
            elif m['use'] in ('val','test') and not prev:
                if any(x['sha256'] in old for x in group):
                    raise ValueError('新增验证或替补验收样本必须来自独立的新组。')
                replacements += int(m['use']=='test')
                split = m['use']
            elif m['use'] in ('val','test') and split!=m['use']:
                raise ValueError('已有样本不能转作其他独立验证或验收用途。')
            elif m['use']=='train' and split in ('val','test'):
                raise ValueError('训练队列与历史验证集或验收集冲突。')
            if m['use']=='train':
                locked.add('train')
            if m['reserved'] in ('test','val') and m['use'] not in ('approved_train','train'):
                locked.add(m['reserved'])
            if split:
                locked.add(split)
        if len(locked)>1:
            raise ValueError('泄漏风险：同源、同工件或同批次连接了不同历史集合。')
        if locked:
            assignments[key] = locked.pop()
    if replacements < promotions:
        raise ValueError('需要同等数量、独立的新验收替补样本。')
    if promotions:
        warnings.append('批准验收图进入训练，已安排独立替补。旧版比较失效，须重新验收。')
    # Validate ratios even for incremental plans, but never reroll an inherited split.
    fresh = [{'id':k} for k in grouped if k not in assignments]
    random_split,_ = split_sources(fresh,options['ratios'],options['seed'],options['grouping'])
    for k,g in grouped.items():
        split = assignments.get(k) or ('train' if old else random_split[k])
        for m in g:
            if old and m['use']=='train' and split != 'train':
                raise ValueError('待训练样本与受保护的工件或批次冲突。')
            m.update(group=k, split=split, included=True)

    holdout_changed = bool(old) and any(m['split']!='train' and m['changed'] for m in items)
    if holdout_changed:
        warnings.append('验证或验收成员、标签已更新，旧比较失效，比较前请统一样本和真值版本。')
    return bool(promotions) or holdout_changed


def sample(items, strategy, seed, skipped, warnings):
    if strategy == 'all':
        return
    if strategy not in ('representative','new_only'):
        raise ValueError('未知历史选样方式。')
    train = [m for m in items if m['split']=='train']
    selected = {m['group'] for m in train if m['changed']}
    if strategy == 'representative':
        coverage = defaultdict(set)
        for m in train:
            for b in m['annotations']:
                coverage['class',b['class_id']].add(m['group'])
            if not m['annotations']:
                coverage['normal',0].add(m['group'])
            for batch in m['batches']:
                coverage['batch',batch].add(m['group'])
        for (kind,_),groups in coverage.items():
            if kind=='class' and len(groups)<=2:
                selected.update(groups)
            elif not selected.intersection(groups):
                selected.add(min(groups,key=lambda g:fingerprint([seed,g])))
    else:
        warnings.append('仅新增和改标样本，可能遗忘历史缺陷。验证和验收集合保持独立。')
    for m in train:
        if m['group'] not in selected:
            m['included'] = False
            skipped['history'] += 1


def statistics(items, options, cancel):
    counts, distribution = Counter(), Counter()
    tiles = positive = positives = training_positives = 0
    for m in items:
        check(cancel)
        if not m['included']:
            continue
        counts[m['split']] += 1
        boxes = m['annotations']
        distribution.update(str(b['class_id']) for b in boxes)
        positives += bool(boxes)
        training_positives += bool(boxes) and m['split']=='train'
        if options['tiled']:
            for tile in tile_grid(m['width'],m['height'],options['tile_width'],options['tile_height'],options['overlap']):
                check(cancel)
                tiles += 1
                positive += any(clip_box(b,tile) is not None for b in boxes)
        else:
            tiles += 1
            positive += bool(boxes)
    if not counts['train']:
        raise ValueError('训练集为空，请增加独立样本或调整历史选样策略。')
    return dict(sources=sum(counts.values()),positive=positives,negative=sum(counts.values())-positives,
                train_positive=training_positives,
                splits={s:counts[s] for s in SPLITS},tiles=tiles,positive_tiles=positive,
                negative_tiles=tiles-positive,classes=dict(distribution),leakage='passed')


def plan(service, project, p, cancel, progress):
    snap = service.store.snapshot(project)
    classes = [(i,c['class_id'],c['name']) for i,c in enumerate(snap['classes'])]
    if not classes:
        raise ValueError('请先建立缺陷类别。')
    options = dict(kind='dataset',tiled=True,tile_width=1024,tile_height=1024,overlap=.15,
                   ratios=[.8,.1,.1],grouping='batch',preprocess=service.store.get_setting(project,'preprocess',{}),
                   output_parent='')
    raw = p.get('options',{})
    options.update({k:v for k,v in raw.items() if k in options and k!='kind'})
    options['preprocess'] = PreprocessConfig.from_dict(options['preprocess']).to_dict()
    options['seed'] = int(p.get('seed',42))
    if options['output_parent'] and not Path(options['output_parent']).is_absolute():
        raise ValueError('请使用绝对输出路径。')
    parent_id, strategy = p.get('parent_id') or '', p.get('strategy','all')
    warnings, skipped = [], Counter()
    old = read_parent(service,project,parent_id,classes,warnings,cancel)
    items = inventory(service,project,snap,old,skipped,warnings,cancel,progress)
    invalidated = assign(items,old,options,warnings)
    sample(items,strategy,options['seed'],skipped,warnings)
    stats = statistics(items,options,cancel)
    for split in ('val','test'):
        if not stats['splits'][split]:
            warnings.append(split+' 为空，不能用于对应的独立评估。')
    if not stats['train_positive']:
        warnings.append('训练集全部为负样本，需要增加正样本。')
    stats.update(skipped=dict(skipped),warnings=warnings[:30],warning_count=len(warnings),
                 changed=sum(m['changed'] for m in items),comparisons_invalidated=invalidated)
    data = dict(schema=1,project_id=project,parent_id=parent_id,options=options,strategy=strategy,stats=stats,
                classes=[dict(yolo_index=i,class_id=cid,name=name) for i,cid,name in classes], inventory=items)
    return data,snap


class StagingStore:
    """DatasetBuilder should not register an intermediate directory as a usable dataset."""
    def __init__(self, paths):
        self.paths = paths

    def save_run(self, *args):
        pass


def route_outputs(root, members, cancel):
    manifest = root/'manifest.jsonl'
    mapped = root/'mapped.jsonl'
    count = 0
    with manifest.open(encoding='utf8') as src, mapped.open('w',encoding='utf8') as dest:
        for line in src:
            check(cancel)
            row = json.loads(line)
            item = members[row['source_id']]
            split = item['split']
            for field, folder in [('image','images'),('label','labels')]:
                source = root/row[field]
                target = Path(folder)/split/source.name
                if source != root/target:
                    source.rename(root/target)
                row[field] = target.as_posix()
                row[field+'_sha256'] = digest(root/target)
            row.update(split=split,group=item['group'],revision=item['revision'],source_sha256=item['sha256'])
            dest.write(json.dumps(row,ensure_ascii=False)+'\n')
            count += 1
    mapped.replace(manifest)
    return count


def build(service, data, snap, token, cancel, progress, extend):
    project = data['project_id']
    options = data['options']
    paths = service.store.paths
    output = Path(options['output_parent'] or paths.absolute(snap['project']['data_dir'])/'derived').resolve()
    parent = Path(extend(output)) if len(str(output))>105 else output
    parent.mkdir(parents=True,exist_ok=True)
    items = [m for m in data['inventory'] if m['included']]
    members = {m['id']:m for m in items}
    if len(members)!=len(items) or not all(re.fullmatch('[a-zA-Z0-9_-]{1,64}',sid) for sid in members):
        raise ValueError('原图标识冲突或无效。')
    version_id = uuid.uuid4().hex
    final = parent/('version_'+version_id[:16])
    with tempfile.TemporaryDirectory(prefix='.vf-',suffix='.partial',dir=parent) as temporary:
        # Builder has no fixed-split input. Use a single staging bucket for its pixel/label export.
        # Routing uses only the precomputed source assignments, never tile-level random sampling.
        staging = dict(options,output_parent=temporary,ratios=[1,0,0],grouping='image')
        result = DatasetBuilder(StagingStore(paths)).run(project,staging,cancel,progress,dict(snap,images=items))
        check(cancel)
        if result['status']!='completed':
            raise ValueError('生成中断，未发布。')
        root = Path(result['path'])
        count = route_outputs(root,members,cancel)
        validation = validate_dataset(root,cancel)
        check(cancel)
        stats = data['stats']
        if (not validation['valid'] or count!=stats['tiles'] or validation['positive_images']!=stats['positive_tiles']
                or sum(validation['counts'].values())!=count
                or any(validation['source_counts'].get(k,0)!=v for k,v in stats['splits'].items())):
            raise ValueError('实际输出与预览不符或泄漏检查失败。'+' '.join(validation['errors'][:5]))
        meta = json.loads((root/'run.json').read_text(encoding='utf8'))
        for row in meta['sources']:
            check(cancel)
            item = members[row['source_id']]
            if digest(paths.absolute(item['managed_path'])) != item['sha256']:
                raise ValueError('生成期间原图内容变化：'+item['filename'])
            row.update(split=item['split'],group=item['group'],source_sha256=item['sha256'],revision=item['revision'])
        meta.update(run_id=version_id,options=options,validation=validation)
        atomic_json(root/'run.json',meta)
        atomic_json(root/'validation.json',validation)
        data.update(id=version_id,token=token,created_at=meta['created_at'],manifest_sha256=digest(root/'manifest.jsonl'))
        atomic_json(root/'version.json',data)
        config = dict(options,version_sha256=digest(root/'version.json'),parent_id=data['parent_id'],
                      strategy=data['strategy'],comparisons_invalidated=stats['comparisons_invalidated'])
        check(cancel)
        root.rename(final)
        try:
            service.store.save_run(version_id,project,'dataset',final,config,'completed')
        except Exception:
            final.rename(root)
            raise
    return dict(status='completed',run_id=version_id,path=str(final),count=count)


def dispatch(service, method, p, extend):
    project = service.project_id(p)
    if method=='versions.members':
        pid,token,items = getattr(service,'_version_preview',(None,None,[]))
        if pid!=project or token!=p['token']:
            raise ValueError('请重新预览。')
        offset = max(0,int(p.get('offset',0)))
        fields = ('filename','sha256','revision','parts','batches','group','split','changed','included','use')
        return dict(items=[{k:m[k] for k in fields} for m in items[offset:offset+100]],total=len(items))
    if method not in ('versions.preview','versions.build'):
        raise ValueError('未知版本操作。')

    def work(cancel, progress):
        data,snap = plan(service,project,p,cancel,progress)
        check(cancel)
        token = fingerprint(data)
        if method=='versions.preview':
            service._version_preview = (project,token,data['inventory'])
            return dict(token=token,stats=data['stats'],total=len(data['inventory']))
        if token != p.get('token'):
            raise ValueError('来源、标注、设置或版本已变化。请重新预览。')
        return build(service,data,snap,token,cancel,progress,extend)
    return service.start_task(method,project,work)
