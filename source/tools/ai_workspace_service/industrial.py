"""VisionForge operating point, independent of Ultralytics' official AP validation."""
import hashlib
import json
import threading
from contextlib import contextmanager
from contextvars import ContextVar
from pathlib import Path

from core.inference import backend as backend_module
from core.inference.backend import DetectorBackend
from core.inference.config import DetectConfig, quality
from core.inference.evaluation import evaluation_data
from core.inference.geometry import match_boxes, iou_matrix
from core.inference.service import detect_raster, model_context
from core.training.dataset import digest
from core.training.processes import atomic_json


def resolve_options(request, model):
    # Old clients sent device/imgsz twice. Missing keys inherit, explicit zero survives.
    options = {**(request.get('config') or {}), **(request.get('options') or {})}
    options['model'] = str(model)
    backend = options.setdefault('backend', model.suffix.lower().lstrip('.'))
    if model.suffix.lower() != '.' + backend or backend not in ('onnx', 'pt'):
        raise ValueError('模型与后端不一致。')
    if backend == 'onnx':
        options.setdefault('device', 'cpu')
        options.setdefault('batch', 1)
    return options


def classes(text):
    if not text:
        return set()
    parts = [v.strip() for v in text.split(',')]
    if len(parts) > 1000 or any(not v.isascii() or not v.isdecimal() or len(v) > 10 for v in parts):
        raise ValueError('类别 ID 须为英文逗号分隔的非负整数，最多 1000 个。')
    ids = {int(v) for v in parts}
    return ids


def retained(boxes, ids):
    return [b for b in boxes if not ids or b['class_id'] in ids]


_selection = ContextVar('vf_detection_selection', default=None)
_decoder_lock = threading.Lock()
_decoder_users = 0


@contextmanager
def candidate_policy(keep, profile):
    """Run the stock PT/ONNX engine with the same pre-cap selection as the VF node.

    VisionService constructs its own backend, so adapt the decoder only for the
    lifetime of active requests. Each task sees its own classes, including when
    two evaluations run concurrently or a task is cancelled on a pooled thread.
    """
    from yolo_bridge import prepare_candidates
    global _decoder_users, _original_decoder
    ng = classes(profile.ng_classes)
    with _decoder_lock:
        if not _decoder_users:
            _original_decoder = original = backend_module.decode_output

            def decode(output, images, size, names, config, output_format):
                selection = _selection.get()
                if selection is None:
                    return original(output, images, size, names, config, output_format)
                selected, defects = selection
                dropped = []
                raw = prepare_candidates(output, names, config, output_format, selected, set(), dropped)
                batches = original(raw, images, size, names, config, output_format)
                for boxes, omitted in zip(batches, dropped):
                    if omitted and (not defects or omitted & defects) and quality(boxes, config) == 'OK':
                        raise ValueError('达到最大检测数，可能截断 NG 类别，无法判定合格。请先筛选目标类别或增大最大检测数。')
                return batches

            backend_module.decode_output = decode
        _decoder_users += 1
    token = _selection.set((frozenset(keep), frozenset(ng)))
    try:
        yield
    finally:
        _selection.reset(token)
        with _decoder_lock:
            _decoder_users -= 1
            if not _decoder_users:
                backend_module.decode_output = _original_decoder


def checked_profile(service, project, opts):
    cfg = DetectConfig.from_dict(opts)
    keep, ng = classes(opts.get('class_ids')), classes(cfg.ng_classes)
    if keep and ng and keep.isdisjoint(ng):
        raise ValueError('保留类别与 NG 类别没有交集，规则将永远无法触发。请修改类别或清空保留类别。')
    context = model_context(service.store, cfg.model, project)
    names = None
    if cfg.backend == 'onnx':
        # Same contract as tools/yolo_bridge, even when the project settings differ.
        deployment = json.loads(Path(cfg.model).with_name('deployment.json').read_text(encoding='utf-8'))
        names = deployment['names']
        from core.preprocessing import PreprocessConfig
        cfg.preprocess = PreprocessConfig.from_dict(deployment['preprocessing']['config']).to_dict()
        cfg.preprocess_source = 'deployment.json'
    else:
        if keep or ng:
            # The external Studio detector drops unknown config fields. Validate its model
            # before calling detect(), which persists OK/NG results even for empty frames.
            from ultralytics import YOLO
            names = YOLO(str(cfg.model)).names
        if cfg.preprocess is None:
            cfg.preprocess = context['preprocess']
            cfg.preprocess_source = context['source']
            if context['warning']:
                cfg.preprocess_source += ' · ' + context['warning']
    if names is not None:
        unknown = (keep | ng) - {int(i) for i in names}
        if unknown:
            raise ValueError(f'类别 ID {sorted(unknown)} 不在 {cfg.backend.upper()} 模型类别表中。请核对保留类别及 NG 类别。')
    return cfg


def file_set(dataset, split):
    from ultralytics.data.utils import img2label_paths
    import yaml
    names, records = evaluation_data(dataset, split)
    raw = yaml.safe_load(dataset.read_text(encoding='utf-8-sig'))
    root = Path(raw.get('path') or dataset.parent)
    if not root.is_absolute():
        root = dataset.parent / root
    manifest, info = root / 'manifest.jsonl', root / 'run.json'
    tiles, sources = {}, {}
    if manifest.exists():
        with manifest.open(encoding='utf-8') as stream:
            for line in stream:
                tile = json.loads(line)
                if tile.get('split') == split:
                    tiles[(root / tile['image']).resolve()] = tile
    if info.exists():
        sources = {s['source_id']: s for s in json.loads(info.read_text(encoding='utf-8')).get('sources', [])}
    for rec in records:
        path = rec['path']
        rec['label'] = Path(img2label_paths([str(path)])[0])
        tile = tiles.get(path.resolve(), {})
        source = sources.get(tile.get('source_id'), {})
        rec['batch'] = source.get('batch', '')
        rec['source_id'] = tile.get('source_id')
        rec['origin_sha256'] = source.get('source_sha256')
        rec['unit'] = 'tile' if (tile and (tile.get('width') != tile.get('source_width')
            or tile.get('height') != tile.get('source_height') or tile.get('x') or tile.get('y'))
            or not tile and '__x' in path.stem and '_y' in path.stem) else 'image'
    return names, records


def fingerprint(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, ensure_ascii=False).encode()).hexdigest()


def evaluate(service, project, options, dataset, cancel, progress):
    from analysis_results import summarize
    from core.annotations import from_yolo
    split = options.get('split', 'test')
    threshold = float(options.get('match_iou', .5))
    if not 0 < threshold <= 1:
        raise ValueError('匹配 IoU 须在 (0,1]。')
    cfg = checked_profile(service, project, options)
    keep = classes(options.get('class_ids'))
    # Ground truth uses the frozen label policy, never the predicted class filter or threshold.
    truth_cfg = DetectConfig(ng_classes=options.get('truth_classes', ''),
                             ng_min_count=options.get('truth_min_count', 1)).validate()
    dataset = Path(dataset)
    if not dataset.is_absolute():
        raise ValueError('请选择评估数据集的完整路径。')
    if dataset.is_dir():
        dataset /= 'data.yaml'
    model_sha = digest(cfg.model)
    if options.get('model_sha256') and options['model_sha256'] != model_sha:
        raise ValueError('模型指纹已变化，请重新选择。')
    deployment = Path(cfg.model).with_name('deployment.json') if cfg.backend == 'onnx' else None
    snapshot = dict(cfg.to_dict(), mode='industrial', dataset=str(dataset), split=split,
                    match_iou=threshold, class_ids=sorted(keep), model_sha256=model_sha,
                    deployment_sha256=digest(deployment) if deployment else None,
                    truth_rule=dict(source='confirmed_labels', classes=truth_cfg.ng_classes,
                                    minimum_count=truth_cfg.ng_min_count))
    run = service.create_run(project, 'evaluation', cfg.model, snapshot)
    snapshot.update(run_id=run['id'], task_id=getattr(progress, 'task_id', None),
                    project_id=project, coordinates='input_pixels_xywh_top_left')
    folder = Path(run['output_dir'])
    try:
        def check():
            if cancel.is_set():
                raise InterruptedError('已取消，未发布完整评估。')

        check()
        yaml_sha = digest(dataset)
        names, records = file_set(dataset, split)
        check()
        if (keep | classes(cfg.ng_classes) | classes(truth_cfg.ng_classes)) - set(names):
            raise ValueError('类别 ID 与数据集不匹配。')
        rows = []
        with candidate_policy(keep, cfg), DetectorBackend(cfg, run['id']) as backend:
            if backend.names != names:
                raise ValueError('数据集与模型的类别 ID 或名称不一致。')
            snapshot.update(names=names, provider=backend.provider)
            for index, record in enumerate(records):
                check()
                path, label = record['path'], record['label']
                image_sha, label_sha = digest(path), digest(label)
                result, pixels = detect_raster(path, backend, cfg, cancel)
                width, height = result['width'], result['height']
                truth = from_yolo(label.read_text(encoding='utf-8-sig'), width, height, list(names))
                if image_sha != digest(path) or label_sha != digest(label):
                    raise ValueError('评估期间图像或标签发生变化。')
                pred = retained(result['boxes'], keep)
                matched = match_boxes(truth, pred, threshold)
                # Diagnostic tags never create additional errors or change any counts.
                if matched['fp'] and truth:
                    overlap = iou_matrix(truth, pred)
                    for j in matched['unmatched_predictions']:
                        candidates = [i for i in range(len(truth)) if overlap[i,j] >= threshold]
                        if candidates:
                            pred[j]['reason'] = ('duplicate' if any(truth[i]['class_id'] == pred[j]['class_id']
                                                   for i in candidates) else 'wrong_class')
                from PIL import Image
                preview = Image.fromarray(pixels)
                preview.thumbnail((144, 96))
                preview.save(folder / f'thumb-{index}.png')
                rows.append(dict(image=str(path), sample_id=fingerprint([image_sha, record['source_id']]),
                                 source_sha256=image_sha, label_sha256=label_sha,
                                 width=width, height=height, source_id=record['source_id'], batch=record['batch'],
                                 unit=record['unit'], origin_sha256=record.get('origin_sha256'), class_names=names,
                                 truth=truth, prediction=pred, matching=matched,
                                 ground_truth_quality=quality(truth, truth_cfg), predicted_quality=quality(pred, cfg),
                                 tile_count=result['tile_count'], status='completed'))
                progress(index+1, len(records), path.name)
        check()
        if yaml_sha != digest(dataset) or model_sha != digest(cfg.model) or (
                deployment and snapshot['deployment_sha256'] != digest(deployment)):
            raise ValueError('评估期间模型、部署或数据集发生变化。')
        snapshot.update(dataset_sha256=fingerprint([yaml_sha, split, [r['source_sha256'] for r in rows]]),
                        labels_sha256=fingerprint([r['label_sha256'] for r in rows]))
        summary = summarize(rows)
        summary.update(mode='industrial', confidence=cfg.conf, matching_iou=threshold, split=split,
                       model_sha256=model_sha, image_count=len(rows))
        atomic_json(folder/'evaluation.json', dict(schema=2, status='completed', effective=snapshot,
                                                  summary=summary, images=rows))
        check()
        service.repository.update(run['id'], 'completed', summary)
    except Exception as exc:
        (folder/'evaluation.json').unlink(missing_ok=True)
        service.repository.update(run['id'], 'stopped' if isinstance(exc, InterruptedError) else 'failed', error=str(exc))
    return service.repository.get(run['id'])
