using System.IO.Compression;
using System.Xml;

namespace VisionPlatform.Algorithms.Utilities;

public sealed record ExcelTable(string Title,string[] Header,IEnumerable<object?[]> Rows,int[] LinkColumns);

public static partial class ExcelWorkbook
{
    public static void WriteReport(Stream output,IReadOnlyList<ExcelTable> sheets,CancellationToken ct)
    {
        using var archive=new ZipArchive(output,ZipArchiveMode.Create,true);
        const string mime="application/vnd.openxmlformats-officedocument.spreadsheetml.";
        void Part(string name,Action<XmlWriter> contents)
        {
            using var stream=archive.CreateEntry(name,CompressionLevel.Fastest).Open();
            using var writer=XmlWriter.Create(stream);
            contents(writer);
        }
        void Relations(string name,IEnumerable<(string Type,string Path)> rels)=>Part(name,w=>{
            w.WriteStartElement("Relationships",Package+"/relationships");
            int i=0;
            foreach(var (type,path) in rels)
            {
                ct.ThrowIfCancellationRequested();
                w.WriteStartElement("Relationship",Package+"/relationships");
                w.WriteAttributeString("Id","rId"+(++i)); w.WriteAttributeString("Type",Relationship+"/"+type);
                w.WriteAttributeString("Target",path);
                if(type=="hyperlink") w.WriteAttributeString("TargetMode","External");
                w.WriteEndElement();
            }
            w.WriteEndElement();
        });
        var indices=Enumerable.Range(1,sheets.Count);
        Part("[Content_Types].xml",w=>{
            w.WriteStartElement("Types",Package+"/content-types");
            Type("Default","Extension","rels","application/vnd.openxmlformats-package.relationships+xml",w);
            Type("Default","Extension","xml","application/xml",w);
            Type("Override","PartName","/xl/workbook.xml",mime+"sheet.main+xml",w);
            Type("Override","PartName","/xl/styles.xml",mime+"styles+xml",w);
            foreach(int i in indices) Type("Override","PartName",$"/xl/worksheets/sheet{i}.xml",mime+"worksheet+xml",w);
            w.WriteEndElement();
        });
        Relations("_rels/.rels",[("officeDocument","xl/workbook.xml")]);
        Relations("xl/_rels/workbook.xml.rels",indices.Select(i=>("worksheet",$"worksheets/sheet{i}.xml")).Append(("styles","styles.xml")));
        Part("xl/workbook.xml",w=>{
            w.WriteStartElement("workbook",SheetSchema); w.WriteStartElement("sheets",SheetSchema);
            foreach(int i in indices)
            {
                w.WriteStartElement("sheet",SheetSchema); w.WriteAttributeString("name",sheets[i-1].Title);
                w.WriteAttributeString("sheetId",i.ToString()); w.WriteAttributeString("r","id",Relationship,"rId"+i); w.WriteEndElement();
            }
            w.WriteEndElement();w.WriteEndElement();
        });
        using (var stream=archive.CreateEntry("xl/styles.xml").Open())
        using (var writer=new StreamWriter(stream))
            writer.Write($"""
            <styleSheet xmlns="{SheetSchema}">
             <fonts count="2"><font><sz val="11"/><name val="Microsoft YaHei"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Microsoft YaHei"/></font></fonts>
             <fills count="4"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF204F72"/></patternFill></fill><fill><patternFill patternType="solid"><fgColor rgb="FFEAF4FA"/></patternFill></fill></fills>
             <borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
             <cellXfs count="3"><xf xfId="0" numFmtId="0" fontId="0" fillId="0" borderId="0"/><xf xfId="0" numFmtId="0" fontId="1" fillId="2" borderId="0" applyFill="1" applyFont="1"/><xf xfId="0" numFmtId="0" fontId="0" fillId="3" borderId="0" applyFill="1"/></cellXfs>
             <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
            </styleSheet>
            """);
        long chars=0;
        foreach(var i in indices)
        {
            var sheet=sheets[i-1];
            var links=new List<(string Cell,string Target)>();
            if(sheet.Header.Length is <1 or >26) throw new InvalidDataException("无效报表列数。");
            Part($"xl/worksheets/sheet{i}.xml",w=>{
                w.WriteStartElement("worksheet",SheetSchema);
                w.WriteRaw("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
                w.WriteStartElement("cols",SheetSchema);
                for(int j=0;j<sheet.Header.Length;j++)
                {
                    int width=sheet.Header.Length==2 && j==1 ? 90 : sheet.LinkColumns.Contains(j) ? 46 : j==0 ? 32 : 23;
                    w.WriteRaw($"<col min=\"{j+1}\" max=\"{j+1}\" width=\"{width}\" customWidth=\"1\"/>");
                }
                w.WriteEndElement();w.WriteStartElement("sheetData",SheetSchema);
                int row=1;
                Row(w,sheet.Header,row,ref chars,true);
                foreach(var cells in sheet.Rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if(cells.Length!=sheet.Header.Length || ++row>1048576) throw new InvalidDataException("报表行数超限或列数不一致。");
                    Row(w,cells,row,ref chars,true);
                    foreach(var j in sheet.LinkColumns)
                    {
                        if(cells[j] is not string {Length:>0} path) continue;
                        if(!System.Text.RegularExpressions.Regex.IsMatch(path,@"^(originals|overlays)/[a-zA-Z0-9_-]+\.[a-zA-Z0-9]+$") || links.Count>=65530)
                            throw new InvalidDataException("报表图片路径不安全或链接超限，请分批导出。");
                        links.Add(($"{(char)('A'+j)}{row}",path));
                    }
                }
                w.WriteEndElement();
                w.WriteRaw($"<autoFilter ref=\"A1:{(char)('A'+sheet.Header.Length-1)}{row}\"/>");
                if(links.Count>0)
                {
                    w.WriteStartElement("hyperlinks",SheetSchema);
                    for(int j=0;j<links.Count;j++)
                    {
                        w.WriteStartElement("hyperlink",SheetSchema);w.WriteAttributeString("ref",links[j].Cell);
                        w.WriteAttributeString("r","id",Relationship,"rId"+(j+1));w.WriteEndElement();
                    }
                    w.WriteEndElement();
                }
                w.WriteEndElement();
            });
            if(links.Count>0) Relations($"xl/worksheets/_rels/sheet{i}.xml.rels",links.Select(l=>("hyperlink",l.Target)));
        }
    }
}
