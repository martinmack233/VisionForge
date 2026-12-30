"""Build an offline, version-specific AI starter from an allowlist of synthetic examples."""
import json
from pathlib import Path
import subprocess
import zipfile


def build_guide(console: Path, folder: Path, expected_hash: str, *, source_snapshot=False):
    def query(*args):
        reply = subprocess.run([str(console), *args], check=False, capture_output=True, timeout=45)
        if reply.returncode:
            raise ValueError((reply.stdout + reply.stderr).decode('utf-8', errors='replace')[:1600])
        return json.loads(reply.stdout)

    guide = query('operators')
    if guide['SourceHash'] != expected_hash or not guide['Operators']:
        raise ValueError('Operator list does not match this build')
    if source_snapshot:
        # A file inside the commit cannot identify the commit that will contain it.
        guide.pop('Commit', None)
        guide.pop('SourceHash', None)
        guide['SourceState'] = 'source snapshot'
    for example in ('demo', 'rectangle', 'measurement'):
        check = query('check-project', str(folder / example / 'project.json'))
        if not check['Passed'] or check['Warnings']:
            raise ValueError(check)

    lines = [f"# VisionForge {guide['Version']} · 内置算子索引", '',
             f"仓库快照共 {guide['Count']} 个节点。实际使用前以目标程序导出的清单为准。" if source_snapshot else
             f"本构建共 {guide['Count']} 个节点。构建清单 `{expected_hash}`。", '',
             '先按任务或数据类型搜索，再到 NativeOperators.json 按 NodeTypeId 查参数和端口。',
             '问号代表可选输入或可能缺失的输出。接线时去掉问号。参数和子流程可能另有约束。', '']
    category = None

    def ports(items):
        return '、'.join(p['Name'] + ('?' if not p['Required'] else '') + ' ' + p['Type'] for p in items) or '无'

    for node in sorted(guide['Operators'], key=lambda n: (n['Category'], n['NodeTypeId'])):
        if node['Category'] != category:
            category = node['Category']
            lines.extend(['', '## ' + category, ''])
        lines.append(f"- {node['DisplayName']} `{node['NodeTypeId']}`  {ports(node['Inputs'])} → {ports(node['Outputs'])}")
    (folder / 'NativeOperators.md').write_text('\n'.join(lines) + '\n', encoding='utf-8')
    # One operator per line so local assistants can retrieve individual contracts without loading the entire file.
    metadata = {k: v for k, v in guide.items() if k != 'Operators'}
    header = json.dumps(metadata, ensure_ascii=False)[:-1]
    rows = [json.dumps(n, ensure_ascii=False, separators=(',', ':')) for n in guide['Operators']]
    (folder / 'NativeOperators.json').write_text(header + ', "Operators": [\n' + ',\n'.join(rows) + '\n]}\n', encoding='utf-8')
    files = ('VisionForge-AI.md', 'NativeOperators.md', 'NativeOperators.json', 'demo/project.json', 'demo/input.png',
             'rectangle/project.json', 'rectangle/rectangle.png', 'rectangle/blank.png',
             'measurement/project.json', 'measurement/rectangle.png', 'measurement/narrow.png', 'measurement/blank.png')
    with zipfile.ZipFile(folder / 'VisionForge-AI-Starter.zip', 'w', zipfile.ZIP_DEFLATED) as archive:
        for relative in files:
            archive.writestr(zipfile.ZipInfo(relative), (folder / relative).read_bytes(), compress_type=zipfile.ZIP_DEFLATED)
