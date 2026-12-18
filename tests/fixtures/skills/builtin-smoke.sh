set -euo pipefail
S=/skills
cd "$(mktemp -d)"
python3 -c "
import matplotlib; matplotlib.use('Agg'); import matplotlib.pyplot as plt
plt.bar(['a','b'],[1,2]); plt.savefig('chart.png', dpi=80)"
cat > doc.md <<'MD'
# Quarterly report

Intro with **bold**, *italic*, `code` and a [link](https://example.com).

## Numbers

- First
  - Nested
- Second

1. One
2. Two

| Region | Revenue |
|---|---|
| EU | 1,200 |
| US | 980 |

> A quote.

```python
print("hi")
```

![Revenue|4in](chart.png)

<!-- pagebreak -->

## Appendix

Done.
MD
python3 $S/docx/scripts/md_to_docx.py doc.md out.docx --title "Q3" --toc --title-from-h1
python3 -c "
import docx; d=docx.Document('out.docx'); t=[p.text for p in d.paragraphs]
assert 'Quarterly report' in t and 'Nested' in t, t; assert len(d.tables)==1 and d.tables[0].cell(1,0).text=='EU'
assert len(d.inline_shapes)==1; assert d.core_properties.title=='Q3'; print('docx ok', len(t))"
python3 $S/pdf/scripts/md_to_pdf.py doc.md out.pdf --title "Q3"
python3 $S/pdf/scripts/pdf_info.py out.pdf | head -3
head -c 5 out.pdf | grep -q '%PDF-' && tail -c 64 out.pdf | grep -q '%%EOF' && echo "pdf ok"
cat > wb.json <<'J'
{"sheets":[{"name":"Sales","columns":[{"header":"Region","width":18},{"header":"Revenue","format":"#,##0.00"},{"header":"Date"}],
"rows":[["EU",1200.5,"2026-03-31"],["US",980,"2026-06-30"]],"totals":{"label":"Total","sum":["Revenue"]},
"chart":{"type":"column","title":"Revenue","categories":"Region","values":["Revenue"]}},{"name":"Notes","rows":[["hello"]]}]}
J
python3 $S/xlsx/scripts/build_xlsx.py wb.json out.xlsx
printf 'a,b\n1,2.5\nx,3\n' > d.csv && python3 $S/xlsx/scripts/build_xlsx.py d.csv csv.xlsx
python3 $S/xlsx/scripts/inspect_xlsx.py out.xlsx --rows 5
python3 -c "
import openpyxl, datetime; w=openpyxl.load_workbook('out.xlsx'); s=w['Sales']
assert s['A4'].value=='Total' and s['B4'].value=='=SUM(B2:B3)', (s['A4'].value, s['B4'].value)
assert isinstance(s['C2'].value, datetime.datetime); assert len(s._charts)==1; assert s.freeze_panes=='A2'
c=openpyxl.load_workbook('csv.xlsx').active; assert c['B2'].value==2.5 and c['A2'].value==1
print('xlsx ok')"
cat > deck.json <<'J'
{"title":"Q3 review","subtitle":"Sales","slides":[{"layout":"section","title":"Results"},
{"title":"Highlights","bullets":["Up 12%",["EU +18%","Asia +9%"],"Partners"],"notes":"Say names."},
{"layout":"two-column","title":"Before/after","left":["Manual"],"right":["Auto"]},
{"layout":"image","title":"Trend","image":"chart.png"},
{"layout":"table","title":"By region","table":{"header":["Region","Rev"],"rows":[["EU","1.2M"]]}},
{"layout":"closing","title":"Thanks","subtitle":"Questions?"}]}
J
python3 $S/pptx/scripts/build_pptx.py deck.json out.pptx
python3 $S/pptx/scripts/build_pptx.py --outline out.pptx
python3 -c "
from pptx import Presentation; p=Presentation('out.pptx'); assert len(p.slides)==7
assert p.slides[2].notes_slide.notes_text_frame.text=='Say names.'
assert any(s.shape_type==13 for s in p.slides[4].shapes); assert any(s.has_table for s in p.slides[5].shapes); print('pptx ok')"
cat > chart.json <<'J'
{"$schema":"https://vega.github.io/schema/vega-lite/v5.json","title":"Revenue","data":{"values":[{"m":"2026-01","r":1},{"m":"2026-02","r":2}]},
"mark":"bar","encoding":{"x":{"field":"m","type":"ordinal"},"y":{"field":"r","type":"quantitative"}}}
J
python3 $S/vega-lite-chart/scripts/check_spec.py chart.json --html chart.html
grep -q 'vegaEmbed' chart.html && echo "chart ok"
echo '{"mark":"bar","data":{"url":"x.csv"},"encoding":{"x":{"field":"nope"}}}' > bad.json
if python3 $S/vega-lite-chart/scripts/check_spec.py bad.json; then echo "bad spec passed"; exit 1; fi
python3 $S/web-app/scripts/scaffold.py app --title "Budget <planner>"
python3 $S/web-app/scripts/check_app.py app
python3 $S/web-app/scripts/scaffold.py dash --template dashboard && python3 $S/web-app/scripts/check_app.py dash
echo '<html><head><title>x</title><script src="./missing.js"></script></head></html>' > app/index.html
if python3 $S/web-app/scripts/check_app.py app; then echo "broken app passed"; exit 1; fi
echo ALL OK
