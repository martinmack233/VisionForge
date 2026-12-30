"""Optional independent workbook check. Only reads the specified synthetic demo output."""
from hashlib import sha256
from pathlib import Path
import sys

from openpyxl import load_workbook
from PIL import Image


def verify(directory):
    kinds = set()
    paths = list(directory.glob('VisionForge_*/VisionForge.xlsx'))
    assert len(paths) == 2, 'Use one fresh VF_DEMO_OUTPUT directory per test run'
    for path in paths:
        book = load_workbook(path)
        try:
            assert book.sheetnames == ['概览', '图片四格', '缺陷分类', '逐图明细', '来源与配置', '版本差异', '阈值分析']
            assert all(w.auto_filter.ref and w.freeze_panes == 'A2' for w in book)
            assert not any(c.data_type == 'f' for w in book for row in w for c in row)
            summary = dict(list(book['概览'].values)[1:])
            assert summary['总图数'] == summary['有效图数'] == 4
            assert summary['过杀数'] == summary['漏检数'] == 1
            assert summary['导出图片组'] == 2 and summary['图片导出失败'] == 0
            assert list(book['图片四格'].values)[1:] == [('OK', 1, 1, 2), ('NG', 1, 1, 2)]
            rows = list(book['逐图明细'].rows)[1:]
            assert len(rows) == 4
            errors = {row[0].value: row for row in rows if row[8].value}
            assert set(errors) == {'=反光良品.png', '浅划伤.png'}
            assert errors['=反光良品.png'][0].data_type == 's'
            assert errors['=反光良品.png'][1].value == 'overkill' and errors['浅划伤.png'][1].value == 'miss'
            for row in errors.values():
                for cell, folder in zip(row[8:10], ('originals', 'overlays')):
                    assert cell.hyperlink.target == cell.value
                    relative = Path(cell.value)
                    assert relative.parent == Path(folder)
                    with Image.open(path.parent / relative) as image:
                        assert image.size == (64, 64)
                        image.verify()
                assert sha256((path.parent / row[8].value).read_bytes()).hexdigest() == row[12].value
                assert Path(row[8].value).stem == Path(row[9].value).stem
            if book['版本差异'].max_row > 1:
                assert book['版本差异'].max_row == 5 and book['阈值分析'].max_row == 1
                assert summary['对比结论'] == '未达到已设条件' and summary['关键新增漏检图'] == 1
                assert {r[1] for r in list(book['版本差异'].values)[1:]} == {'fixed', 'added', 'correct', 'both_wrong'}
                kinds.add('test')
            else:
                levels = list(book['阈值分析'].values)[1:]
                assert [(r[0], r[1], r[4], r[7]) for r in levels] == [
                    (.1, 2, 0, True), (.6, 1, 1, False), (.95, 0, 2, False)]
                kinds.add('val')
            print('OK', path.parent.name, '7 sheets / 4 images / 2 evidence pairs')
        finally:
            book.close()
    assert kinds == {'test', 'val'}


if __name__ == '__main__':
    verify(Path(sys.argv[1]))
