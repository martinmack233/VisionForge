"""Stream portable, formula-free sheet data and independent error evidence to a unique stage."""
from collections import Counter
import json
from pathlib import Path
import shutil
import uuid

from PIL import Image, ImageDraw
from core.preprocessing import RasterSource, PreprocessConfig
from core.training.dataset import digest
from analysis_results import load, outcome
from industrial import fingerprint
from qualification import category_counts, report, identity
from review_flow import ledger, review_key, check


def text(value):
    if isinstance(value,(dict,list)):
        return json.dumps(value,ensure_ascii=False,separators=(',',':'))
    if isinstance(value,str):
        return ''.join(c if c.isprintable() or c in '\r\n\t' else ' ' for c in value)
    return value


def evidence(root,row,cfg,index):
    path=Path(row['image'])
    expected=row.get('source_sha256')
    if not expected or not path.is_file() or digest(path)!=expected:
        raise ValueError('原图缺失或内容指纹不可验证')
    stem=fingerprint([identity(row),index])[:24]
    original='originals/'+stem+path.suffix.lower()
    overlay='overlays/'+stem+'.png'
    shutil.copyfile(path,root/original)
    if digest(root/original)!=expected:
        raise ValueError('复制期间原图已变化')
    with RasterSource(root/original,PreprocessConfig.from_dict(cfg.get('preprocess'))) as raster:
        image=Image.fromarray(raster.preview(2048)).convert('RGB')
        sx,sy=image.width/raster.info.width,image.height/raster.info.height
    draw=ImageDraw.Draw(image)
    for key,prefix,color in [('truth','GT','#23DCA3'),('prediction','Pred','#FF9933')]:
        for b in row.get(key) or []:
            x,y=b['x']*sx,b['y']*sy
            draw.rectangle((x,y,x+b['w']*sx,y+b['h']*sy),outline=color,width=2)
            score=f" {b['confidence']:.3f}" if 'confidence' in b else ''
            draw.text((x,max(0,y-13)),f"{prefix} {b['class_id']}{score}",fill=color)
    image.save(root/overlay)
    return original,overlay


def prepare(service,project,p,cancel,progress):
    parent=Path(p['folder'])
    if not parent.is_absolute() or not parent.is_dir():
        raise ValueError('请选择已有输出目录。')
    cfg,rows,summary=load(service,project,p['run_id'])
    run=service.vision.repository.get(p['run_id'])
    audit=report(service,project,p['comparison']) if p.get('comparison') else {}
    sweep=report(service,project,p['sweep']) if p.get('sweep') else {}
    if audit and audit.get('right')!=p['run_id'] or sweep and sweep.get('run_id')!=p['run_id']:
        raise ValueError('附加分析与所选记录不对应。')
    reviews=ledger(service,project)
    root=parent/('VisionForge_'+uuid.uuid4().hex[:16]+'.partial')
    root.mkdir()
    for sub in ('originals','overlays'):
        (root/sub).mkdir()
    metadata=[]
    def sheet(title,headers,records,links=()):
        name=f'sheet{len(metadata)+1}.jsonl'
        with (root/name).open('w',encoding='utf8') as out:
            for record in records:
                check(cancel)
                out.write(json.dumps([text(v) for v in record],ensure_ascii=False,allow_nan=False)+'\n')
        metadata.append(dict(title=title,headers=headers.split('|'),file=name,links=links))

    counts=Counter()
    def details():
        for index,row in enumerate(rows):
            check(cancel)
            label=outcome(row)
            original=overlay=''
            m=row.get('matching') or {}
            issue=row.get('error','')
            if label in ('pending','excluded','failed'):
                issue=issue or {'pending':'未知真值或预测','excluded':'已排除','failed':'处理失败'}[label]
            if label in ('overkill','miss') or m.get('fp') or m.get('fn'):
                try:
                    original,overlay=evidence(root,row,cfg,index)
                    counts['exported']+=1
                except Exception as exc:
                    issue=f'图片导出失败 · {type(exc).__name__}'
                    counts['failed']+=1
            sha=row.get('source_sha256')
            revision=next((e for e in reviews.get(review_key(row,sha),[]) if e['id']==row.get('review_id')),{})
            name=row.get('filename') or Path(row['image']).name
            progress(index+1,len(rows),name)
            yield [name,label,row.get('ground_truth_quality'),row.get('predicted_quality'),row.get('batch'),
                   m.get('tp'),m.get('fp'),m.get('fn'),original,overlay,issue,identity(row),sha,row.get('label_sha256'),
                   row.get('review_id'),revision.get('source'),revision.get('reason'),row.get('unit'),
                   [b.get('confidence') for b in row.get('prediction',[])]]

    sheet('逐图明细','文件|四格判定|真值|预测|批次|TP|FP|FN|原图|叠加图|失败或排除原因|样本标识|内容指纹|标签指纹|真值修订|复判来源|原因|单位|置信度',details(),(8,9))
    sheet('概览','指标|结果',[
        ['项目',service.store.get_project(project)['name']],['运行',run['id']],['时间',run['created_at']],
        ['模型',Path(run['model_path']).name],['总图数',len(rows)],['有效图数',summary['valid']],
        ['过杀数',summary['overkill']],['真 OK',summary['true_ok']],['过杀率（0–1）',summary['overkill_rate']],
        ['漏检数',summary['miss']],['真 NG',summary['true_ng']],['漏检率（0–1）',summary['miss_rate']],
        ['待复判',summary['pending']],['失败',summary['failed']],['排除',summary['excluded']],
        ['导出图片组',counts['exported']],['图片导出失败',counts['failed']],['叠加图','绿色 GT，橙色 Pred，最长边 2048 px'],
        ['口径','分母为空时比率留空。独立切片按输入文件计数。'],
        ['四格判定','overkill 过杀，miss 漏检，correct_ok 正确 OK，correct_ng 正确 NG'],
        ['版本差异','fixed 已修复，added 新增错误，both_wrong 两者都错，correct 两者正确'],
        ['验收条件',audit.get('limits')],['关键类别 ID',audit.get('critical')],['关键新增漏检图',audit.get('critical_count')],
        ['对比结论',{'passed':'达到已设条件','failed':'未达到已设条件','incomplete':'不完整或不可比',
                    'insufficient':'缺少分母或关键样本','unset':'未设置验收条件'}.get(audit.get('verdict'),'未附对比')]])
    sheet('图片四格','人工真值|预测 OK|预测 NG|分母',[
        ['OK',summary['correct_ok'],summary['overkill'],summary['true_ok']],
        ['NG',summary['miss'],summary['correct_ng'],summary['true_ng']]])
    classes=category_counts(rows,cfg['match_iou']) if cfg.get('match_iou') else {}
    sheet('缺陷分类','类别 ID|TP|FP|FN',([k,v['tp'],v['fp'],v['fn']] for k,v in classes.items()))
    info=[[k,v] for k,v in cfg.items() if k not in ('dataset','model','owner_pid','owner_created','preprocess_source')]
    info+=[['样本集',Path(cfg.get('dataset') or '').name],['对比编号',audit.get('id')],['阈值分析编号',sweep.get('id')]]
    for key in ('left','right','node','differences','groups','critical','critical_count','missing_critical','before','after','delta','errors','categories'):
        if key in audit:
            info.append([key,audit[key]])
    for tag,profile in zip(('A','B'),audit.get('profiles',[])):
        info.append([tag+' 模型指纹',profile.get('model_sha256')])
        info.append([tag+' 部署指纹',profile.get('deployment_sha256')])
    if sweep:
        for key in ('original','goal','limits','classes','batch','count','excluded','best'):
            info.append(['阈值分析 · '+key,sweep.get(key)])
        info.append(['选择顺序','先满足上限，再最小化优先项、另一项、与原阈值的距离，最后取低值。'])
        info.append(['注意','验证集只用于调参，零漏检不代表量产零风险。'])
    sheet('来源与配置','字段|记录值',info)
    sheet('版本差异','图片|分组|基准|候选|关键新增漏检|样本标识|失败原因',
          ([r[k] for k in ('filename','group','before','after','critical','key','error')] for r in audit.get('items',[])))
    sheet('阈值分析','阈值|过杀|真 OK|过杀率|漏检|真 NG|漏检率|建议',
          ([r[k] for k in ('threshold','overkill','true_ok','overkill_rate','miss','true_ng','miss_rate')]+
           [r['threshold']==sweep.get('best')] for r in sweep.get('points',[])))
    check(cancel)
    return dict(directory=str(root),sheets=[metadata[1],metadata[2],metadata[3],metadata[0],*metadata[4:]],
                failures=counts['failed'],count=len(rows))
