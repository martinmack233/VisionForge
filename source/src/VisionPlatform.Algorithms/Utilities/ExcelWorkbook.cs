using System.Globalization;
using System.IO.Compression;
using System.Xml;

namespace VisionPlatform.Algorithms.Utilities;

/// <summary>Streams a single SpreadsheetML worksheet using the .NET compression and XML libraries.</summary>
public static partial class ExcelWorkbook
{
    private const string SheetSchema = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Package = "http://schemas.openxmlformats.org/package/2006";

    public static int Write(Stream destination, string sheet, IReadOnlyList<string> headers, IEnumerable<object?[]> rows,
        int maximumRows, CancellationToken ct)
    {
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        Part("[Content_Types].xml", w =>
        {
            w.WriteStartElement("Types", Package + "/content-types");
            Type("Default", "Extension", "rels", "application/vnd.openxmlformats-package.relationships+xml", w);
            Type("Default", "Extension", "xml", "application/xml", w);
            Type("Override", "PartName", "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml", w);
            Type("Override", "PartName", "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml", w);
            w.WriteEndElement();
        });
        Part("_rels/.rels", w => Rel(w, "officeDocument", "xl/workbook.xml"));
        Part("xl/_rels/workbook.xml.rels", w => Rel(w, "worksheet", "worksheets/sheet1.xml"));
        Part("xl/workbook.xml", w =>
        {
            w.WriteStartElement("workbook", SheetSchema);
            w.WriteStartElement("sheets", SheetSchema);
            w.WriteStartElement("sheet", SheetSchema);
            w.WriteAttributeString("name", sheet);
            w.WriteAttributeString("sheetId", "1");
            w.WriteAttributeString("r", "id", Relationship, "rId1");
            w.WriteEndElement(); w.WriteEndElement(); w.WriteEndElement();
        });
        var written = 0;
        long characters = 0;
        Part("xl/worksheets/sheet1.xml", w =>
        {
            w.WriteStartElement("worksheet", SheetSchema);
            w.WriteStartElement("sheetData", SheetSchema);
            Row(w, headers, 1, ref characters);
            foreach (var values in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (written == maximumRows) throw new InvalidDataException("Excel 行数超过预算，请筛选或分批。");
                if (values.Length != headers.Count) throw new InvalidDataException("Excel 行宽与表头不一致。");
                Row(w, values, ++written + 1, ref characters);
            }
            w.WriteEndElement(); w.WriteEndElement();
        });
        return written;

        void Part(string path, Action<XmlWriter> content)
        {
            using var stream = zip.CreateEntry(path, CompressionLevel.Fastest).Open();
            using var writer = XmlWriter.Create(stream);
            content(writer);
        }

    }

        private static void Row(XmlWriter writer, IEnumerable<object?> cells, int row, ref long characters, bool styled=false)
        {
            var rowText = row.ToString(CultureInfo.InvariantCulture);
            writer.WriteStartElement("row", SheetSchema);
            writer.WriteAttributeString("r", rowText);
            var column = 0;
            foreach (var value in cells)
            {
                var reference = ((char)('A' + column++)) + rowText;
                if (value is null) continue;
                writer.WriteStartElement("c", SheetSchema);
                writer.WriteAttributeString("r", reference);
                if (styled) writer.WriteAttributeString("s",row==1 ? "1" : row%2==0 ? "2" : "0");
                switch (value)
                {
                    case string text:
                        characters += text.Length;
                        if (text.Length > 32767 || characters > 32_000_000)
                            throw new InvalidDataException("Excel 单元格或工作簿文字超出预算。");
                        writer.WriteAttributeString("t", "inlineStr");
                        writer.WriteStartElement("is", SheetSchema);
                        writer.WriteStartElement("t", SheetSchema);
                        writer.WriteAttributeString("xml", "space", null, "preserve");
                        writer.WriteString(text);
                        writer.WriteEndElement(); writer.WriteEndElement();
                        break;
                    case bool flag:
                        writer.WriteAttributeString("t", "b");
                        writer.WriteElementString("v", SheetSchema, flag ? "1" : "0");
                        break;
                    case int number:
                        writer.WriteElementString("v", SheetSchema, number.ToString(CultureInfo.InvariantCulture));
                        break;
                    case double number when double.IsFinite(number):
                        writer.WriteElementString("v", SheetSchema, number.ToString("R", CultureInfo.InvariantCulture));
                        break;
                    default:
                        throw new InvalidDataException("Excel 数据须为有限数值、布尔或普通文本。");
                }
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }

    private static void Type(string tag, string key, string value, string mime, XmlWriter w)
    {
        w.WriteStartElement(tag, Package + "/content-types");
        w.WriteAttributeString(key, value);
        w.WriteAttributeString("ContentType", mime);
        w.WriteEndElement();
    }

    private static void Rel(XmlWriter w, string type, string target)
    {
        w.WriteStartElement("Relationships", Package + "/relationships");
        w.WriteStartElement("Relationship", Package + "/relationships");
        w.WriteAttributeString("Id", "rId1");
        w.WriteAttributeString("Type", Relationship + "/" + type);
        w.WriteAttributeString("Target", target);
        w.WriteEndElement(); w.WriteEndElement();
    }
}
