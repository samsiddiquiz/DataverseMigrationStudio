using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Xml.Linq;
using System.IO.Compression;
using System.Text;

namespace MigrationStudio
{
    public class Project
    {
        public List<Source> Sources = new List<Source>();
        public void Save(string path) { using (var w = File.Create(path)) new System.Xml.Serialization.XmlSerializer(typeof(Project)).Serialize(w, this); }
        public static Project Load(string path) { using (var reader = System.Xml.XmlReader.Create(path, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 5000000 })) return (Project)new System.Xml.Serialization.XmlSerializer(typeof(Project)).Deserialize(reader); }
    }
    public class Source
    {
        public string Path, Sheet, Table, Mode = "Upsert";
        // Create records with the IDs from the file, so a copy keeps the same IDs in another environment.
        public bool KeepIds;
        public List<Column> Columns = new List<Column>();
        public List<FixedValue> Defaults = new List<FixedValue>();
        // Values changed by hand after loading the file. They are applied again whenever the file is read.
        public List<CellEdit> Edits = new List<CellEdit>();

        public void ApplyEdits(SheetData data)
        {
            if (Edits.Count == 0) return;
            var rows = data.Rows.ToDictionary(r => r.Number);
            foreach (var e in Edits)
            {
                Row r;
                if (rows.TryGetValue(e.Row, out r) && r.Values.ContainsKey(e.Header)) r.Values[e.Header] = e.Value ?? "";
            }
        }

        // Sets one column to the same value on many rows, replacing earlier edits of those cells.
        public void Edit(IList<Row> rows, string header, string value)
        {
            var numbers = new HashSet<int>(rows.Select(r => r.Number));
            Edits.RemoveAll(e => e.Header == header && numbers.Contains(e.Row));
            foreach (var row in rows)
            {
                Edits.Add(new CellEdit { Row = row.Number, Header = header, Value = value });
                row.Values[header] = value;
            }
        }

        public void Edit(Row row, string header, string value)
        {
            Edits.RemoveAll(e => e.Row == row.Number && e.Header == header);
            Edits.Add(new CellEdit { Row = row.Number, Header = header, Value = value });
            row.Values[header] = value;
        }
        public IEnumerable<Column> Keys() => Columns.Where(c => c.Key);
    }
    public class Column
    {
        public string Header, Field = "", Target = "", Match = "", Missing = "Use source", Transform = "Trim";
        // Formula builds the value from other columns, e.g. "{FirstName} {LastName}" or "{FullName|word:1}".
        // DateFormat reads dates written another way ("dd/MM/yyyy", or "excel" for Excel date numbers).
        // Map translates values, one "from = to" per line.
        public string Formula = "", DateFormat = "", Map = "";
        public bool Key, Later;
    }
    public class CellEdit
    {
        public int Row;
        public string Header, Value;
    }
    // A value written to every row, without a column in the file.
    public class FixedValue
    {
        public string Field = "", Value = "", Target = "", Match = "", Label = "";
        public bool CreateOnly;
    }
    public class Row
    {
        public int Number;
        public Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Get(Column c)
        {
            string s;
            if (!string.IsNullOrEmpty(c.Formula)) s = Evaluate(c.Formula);
            else if (!Values.TryGetValue(c.Header, out s)) throw new Exception("Missing column " + c.Header);
            if (c.Transform != "Keep")
            {
                s = s.Trim();
                s = c.Transform == "Upper" ? s.ToUpperInvariant() : c.Transform == "Lower" ? s.ToLowerInvariant() : s;
            }
            if (!string.IsNullOrEmpty(c.Map)) s = Translate(c.Map, s);
            if (!string.IsNullOrEmpty(c.DateFormat) && s.Trim() != "") s = ReadDate(c.DateFormat, s.Trim());
            return s;
        }

        // Fills {Header}, {Header|word:N}, {Header|word:last} and {Header|part:N:separator}.
        public string Evaluate(string formula)
        {
            var result = System.Text.RegularExpressions.Regex.Replace(formula, @"\{([^{}|]+)(?:\|([^{}]*))?\}", m =>
            {
                string v;
                if (!Values.TryGetValue(m.Groups[1].Value.Trim(), out v)) throw new Exception("The formula uses \"" + m.Groups[1].Value + "\", which is not a column in this file.");
                v = (v ?? "").Trim();
                var op = m.Groups[2].Success ? m.Groups[2].Value : "";
                if (op == "") return v;
                var parts = op.Split(new[] { ':' }, 3);
                string[] pieces = parts[0] == "word" ? v.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    : parts[0] == "part" && parts.Length == 3 ? v.Split(new[] { parts[2] }, StringSplitOptions.None).Select(x => x.Trim()).ToArray()
                    : throw new Exception("Unknown formula part \"" + op + "\". Use word:N, word:last or part:N:separator.");
                if (parts.Length < 2) throw new Exception("Say which piece to take, e.g. word:1.");
                if (parts[1] == "last") return pieces.LastOrDefault() ?? "";
                if (parts[1].EndsWith("+"))
                {
                    int from; if (!int.TryParse(parts[1].TrimEnd('+'), out from)) throw new Exception("Bad piece number in " + op);
                    return string.Join(parts[0] == "word" ? " " : parts[2], pieces.Skip(from - 1));
                }
                int n; if (!int.TryParse(parts[1], out n) || n < 1) throw new Exception("Bad piece number in " + op);
                return n <= pieces.Length ? pieces[n - 1] : "";
            });
            return System.Text.RegularExpressions.Regex.Replace(result, @"\s{2,}", " ").Trim();
        }

        static string Translate(string map, string value)
        {
            foreach (var line in map.Split(new[] { '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int i = line.IndexOf('=');
                if (i < 0) continue;
                if (string.Equals(line.Substring(0, i).Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase)) return line.Substring(i + 1).Trim();
            }
            return value;
        }

        static string ReadDate(string format, string value)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            DateTime d;
            if (format == "excel")
            {
                double serial;
                if (double.TryParse(value, System.Globalization.NumberStyles.Float, inv, out serial)) d = DateTime.FromOADate(serial);
                else if (!DateTime.TryParse(value, inv, System.Globalization.DateTimeStyles.None, out d)) throw new Exception("\"" + value + "\" is not an Excel date.");
            }
            else if (!DateTime.TryParseExact(value, format, inv, System.Globalization.DateTimeStyles.None, out d))
                throw new Exception("\"" + value + "\" does not match the date format " + format + ".");
            return d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", inv) : d.ToString("yyyy-MM-ddTHH:mm:ss", inv);
        }
    }
    public class SheetData
    {
        public string[] Headers;
        public List<Row> Rows = new List<Row>();
        public void Add(int n, string[] cells)
        {
            if (cells.All(string.IsNullOrWhiteSpace)) return;
            if (Headers == null)
            {
                Headers = cells.Select(s => s.Trim()).ToArray();
                if (Headers.Any(string.IsNullOrEmpty) || Headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Headers.Length) throw new Exception("Headers must be non-empty and unique.");
            }
            else
            {
                if (cells.Length > Headers.Length && cells.Skip(Headers.Length).Any(s => s != "")) throw new Exception("Extra columns on row " + n);
                var r = new Row { Number = n };
                for (int i = 0; i < Headers.Length; i++) r.Values.Add(Headers[i], i < cells.Length ? cells[i] : "");
                Rows.Add(r);
            }
        }
    }
    public static class Input
    {
        static XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        // Large enough for any real worksheet, small enough to refuse a zip bomb.
        const long MaxPart = 2L * 1024 * 1024 * 1024;

        static System.Xml.XmlReader Open(ZipArchive z, string name)
        {
            var e = z.GetEntry(name) ?? throw new Exception("Missing workbook part " + name);
            if (e.Length > MaxPart) throw new Exception(name + " is larger than 2 GB uncompressed. Split the data into several files.");
            return System.Xml.XmlReader.Create(e.Open(), new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = false, CloseInput = true });
        }

        static XDocument Read(ZipArchive z, string name)
        {
            using (var x = Open(z, name)) return XDocument.Load(x);
        }

        // Reads one element at a time, so a large sheet never has to fit in memory as a whole document.
        static IEnumerable<XElement> Stream(ZipArchive z, string name, string element)
        {
            using (var x = Open(z, name))
            {
                x.MoveToContent();
                while (!x.EOF)
                {
                    if (x.NodeType == System.Xml.XmlNodeType.Element && x.LocalName == element && x.NamespaceURI == ns.NamespaceName)
                        yield return (XElement)XNode.ReadFrom(x);
                    else x.Read();
                }
            }
        }

        static IEnumerable<XElement> Sheets(ZipArchive z) => Read(z, "xl/workbook.xml").Descendants(ns + "sheet");
        public static string[] Names(string path)
        {
            if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) return new[] { "CSV" };
            using (var z = ZipFile.OpenRead(path)) return Sheets(z).Where(x => ((string)x.Attribute("state") ?? "visible") == "visible").Select(x => (string)x.Attribute("name")).ToArray();
        }
        static string Rich(XElement e) => string.Concat(e.Descendants(ns + "t").Select(t => t.Value));
        public static SheetData Load(Source src)
        {
            var data = new SheetData();
            if (src.Path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                var csv = File.ReadAllText(src.Path, new UTF8Encoding(false, true));
                var cells = new List<string>(); var b = new StringBuilder(); bool quoted = false; int n = 1;
                for (int i = 0; i < csv.Length; i++)
                {
                    char c = csv[i];
                    if (c == '"')
                    {
                        if (quoted && i + 1 < csv.Length && csv[i + 1] == '"') { b.Append('"'); i++; }
                        else if (quoted || b.Length == 0) quoted = !quoted; else throw new Exception("Malformed quotes on row " + n);
                    }
                    else if (!quoted && (c == ',' || c == '\n' || c == '\r'))
                    {
                        cells.Add(b.ToString()); b.Clear();
                        if (c != ',') { data.Add(n++, cells.ToArray()); cells.Clear(); if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') i++; }
                    }
                    else b.Append(c);
                }
                if (quoted) throw new Exception("Unclosed CSV quotes.");
                cells.Add(b.ToString()); data.Add(n, cells.ToArray());
            }
            else using (var z = ZipFile.OpenRead(src.Path))
                {
                    var sh = Sheets(z).First(x => (string)x.Attribute("name") == src.Sheet);
                    var id = sh.Attributes().First(a => a.Name.LocalName == "id").Value;
                    var part = (string)Read(z, "xl/_rels/workbook.xml.rels").Root.Elements().First(x => (string)x.Attribute("Id") == id).Attribute("Target");
                    string[] shared = z.GetEntry("xl/sharedStrings.xml") == null ? new string[0] : Stream(z, "xl/sharedStrings.xml", "si").Select(Rich).ToArray();
                    int number = 0;
                    foreach (var row in Stream(z, part.StartsWith("/") ? part.Substring(1) : "xl/" + part, "row"))
                    {
                        // Row and cell references are optional in the file format; without them, position decides.
                        number = row.Attribute("r") != null ? (int)row.Attribute("r") : number + 1;
                        var vals = new List<string>();
                        foreach (var cell in row.Elements(ns + "c"))
                        {
                            string addr = (string)cell.Attribute("r"), type = (string)cell.Attribute("t"), v = (string)cell.Element(ns + "v") ?? "";
                            if (cell.Element(ns + "f") != null || type == "e") throw new Exception((addr ?? "Row " + number) + " contains a formula or Excel error. Paste values first.");
                            if (type == "inlineStr") v = Rich(cell); if (type == "s") v = shared[int.Parse(v)];
                            int idx = vals.Count + 1;
                            if (addr != null) { idx = 0; foreach (var ch in addr.TakeWhile(char.IsLetter)) idx = checked(idx * 26 + ch - 'A' + 1); }
                            if (idx < 1 || idx > 16384) throw new Exception("Invalid cell " + addr);
                            while (vals.Count < idx) vals.Add("");
                            vals[idx - 1] = v;
                        }
                        data.Add(number, vals.ToArray());
                    }
                }
            if (data.Rows.Count == 0) throw new Exception("No data in " + src.Sheet);
            return data;
        }
    }

    public static class Output
    {
        const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        public static string SheetName(string name)
        {
            var clean = new string((name ?? "Sheet1").Where(c => "[]:*?/\\".IndexOf(c) < 0).ToArray()).Trim('\'').Trim();
            if (clean.Length == 0) clean = "Sheet1";
            return clean.Length > 31 ? clean.Substring(0, 31) : clean;
        }

        static string Column(int index)
        {
            var s = "";
            for (int n = index + 1; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s;
            return s;
        }

        static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var b = new StringBuilder(s.Length);
            foreach (var c in s) if (c == '\t' || c == '\n' || c == '\r' || (c >= 0x20 && c != 0xFFFE && c != 0xFFFF)) b.Append(c);
            return b.ToString();
        }

        public class Sheet
        {
            public string Name;
            public string[] Headers;
            public IList<string[]> Rows;
        }

        // Writes one worksheet. Every cell is stored as text, and the columns use the Text number format,
        // so IDs, codes with leading zeros and dates come back exactly as they were written.
        public static void Write(string path, string sheet, string[] headers, IList<string[]> rows) =>
            WriteBook(path, new[] { new Sheet { Name = sheet, Headers = headers, Rows = rows } });

        public static void WriteBook(string path, IList<Sheet> sheets)
        {
            if (sheets.Count == 0 || sheets.Any(x => x.Headers == null || x.Headers.Length == 0)) throw new Exception("Select at least one column.");
            var names = new List<string>();
            foreach (var x in sheets)
            {
                var n = SheetName(x.Name); var unique = n;
                for (int i = 2; names.Contains(unique, StringComparer.OrdinalIgnoreCase); i++) unique = (n.Length > 27 ? n.Substring(0, 27) : n) + " " + i;
                names.Add(unique);
            }
            var temp = path + ".tmp";
            try
            {
                using (var zip = new ZipArchive(File.Create(temp), ZipArchiveMode.Create))
                {
                    Part(zip, "[Content_Types].xml", w =>
                    {
                        w.WriteStartElement("Types", "http://schemas.openxmlformats.org/package/2006/content-types");
                        Element(w, "Default", "Extension", "rels", "ContentType", "application/vnd.openxmlformats-package.relationships+xml");
                        Element(w, "Default", "Extension", "xml", "ContentType", "application/xml");
                        Element(w, "Override", "PartName", "/xl/workbook.xml", "ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
                        for (int i = 0; i < sheets.Count; i++)
                            Element(w, "Override", "PartName", "/xl/worksheets/sheet" + (i + 1) + ".xml", "ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
                        Element(w, "Override", "PartName", "/xl/styles.xml", "ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
                        w.WriteEndElement();
                    });
                    Part(zip, "_rels/.rels", w =>
                    {
                        w.WriteStartElement("Relationships", "http://schemas.openxmlformats.org/package/2006/relationships");
                        Element(w, "Relationship", "Id", "rId1", "Type", Rel + "/officeDocument", "Target", "xl/workbook.xml");
                        w.WriteEndElement();
                    });
                    Part(zip, "xl/_rels/workbook.xml.rels", w =>
                    {
                        w.WriteStartElement("Relationships", "http://schemas.openxmlformats.org/package/2006/relationships");
                        for (int i = 0; i < sheets.Count; i++)
                            Element(w, "Relationship", "Id", "rId" + (i + 1), "Type", Rel + "/worksheet", "Target", "worksheets/sheet" + (i + 1) + ".xml");
                        Element(w, "Relationship", "Id", "rId" + (sheets.Count + 1), "Type", Rel + "/styles", "Target", "styles.xml");
                        w.WriteEndElement();
                    });
                    Part(zip, "xl/workbook.xml", w =>
                    {
                        w.WriteStartElement("workbook", Main);
                        w.WriteAttributeString("xmlns", "r", null, Rel);
                        w.WriteStartElement("sheets", Main);
                        for (int i = 0; i < sheets.Count; i++)
                        {
                            w.WriteStartElement("sheet", Main);
                            w.WriteAttributeString("name", names[i]);
                            w.WriteAttributeString("sheetId", (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                            w.WriteAttributeString("id", Rel, "rId" + (i + 1));
                            w.WriteEndElement();
                        }
                        w.WriteEndElement();
                        w.WriteStartElement("definedNames", Main);
                        for (int i = 0; i < sheets.Count; i++)
                        {
                            w.WriteStartElement("definedName", Main);
                            w.WriteAttributeString("name", "_xlnm._FilterDatabase");
                            w.WriteAttributeString("localSheetId", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            w.WriteAttributeString("hidden", "1");
                            w.WriteString("'" + names[i].Replace("'", "''") + "'!$A$1:$" + Column(sheets[i].Headers.Length - 1) + "$" + (sheets[i].Rows.Count + 1));
                            w.WriteEndElement();
                        }
                        w.WriteEndElement();
                        w.WriteEndElement();
                    });
                    RawPart(zip, "xl/styles.xml",
                        "<styleSheet xmlns=\"" + Main + "\">" +
                        "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
                        "<fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill>" +
                        "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFE8EEF5\"/><bgColor indexed=\"64\"/></patternFill></fill></fills>" +
                        "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
                        "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
                        "<cellXfs count=\"3\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
                        "<xf numFmtId=\"49\" fontId=\"1\" fillId=\"2\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyNumberFormat=\"1\"/>" +
                        "<xf numFmtId=\"49\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/></cellXfs>" +
                        "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>");
                    for (int i = 0; i < sheets.Count; i++)
                    {
                        var x = sheets[i];
                        var widths = x.Headers.Select(h => Math.Max(10, h.Length + 3)).ToArray();
                        foreach (var r in x.Rows.Take(200))
                            for (int k = 0; k < x.Headers.Length && k < r.Length; k++)
                                widths[k] = Math.Min(80, Math.Max(widths[k], (r[k] ?? "").Length + 2));
                        string last = Column(x.Headers.Length - 1) + (x.Rows.Count + 1);
                        Part(zip, "xl/worksheets/sheet" + (i + 1) + ".xml", w =>
                        {
                            w.WriteStartElement("worksheet", Main);
                            w.WriteRaw("<dimension ref=\"A1:" + last + "\"/>");
                            w.WriteRaw("<sheetViews><sheetView workbookViewId=\"0\"" + (i == 0 ? " tabSelected=\"1\"" : "") + "><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
                            w.WriteRaw("<sheetFormatPr defaultRowHeight=\"15\"/><cols>");
                            for (int k = 0; k < x.Headers.Length; k++)
                                w.WriteRaw("<col min=\"" + (k + 1) + "\" max=\"" + (k + 1) + "\" width=\"" + widths[k] + "\" style=\"2\" customWidth=\"1\"/>");
                            w.WriteRaw("</cols>");
                            w.WriteStartElement("sheetData", Main);
                            WriteRow(w, 1, x.Headers, 1);
                            for (int r = 0; r < x.Rows.Count; r++) WriteRow(w, r + 2, x.Rows[r], 2);
                            w.WriteEndElement();
                            w.WriteRaw("<autoFilter ref=\"A1:" + last + "\"/>");
                            w.WriteEndElement();
                        });
                    }
                }
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }
            catch (IOException ex)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
                throw new Exception("Could not save " + Path.GetFileName(path) + ". If it is open in Excel, close it and try again. " + ex.Message, ex);
            }
        }

        static void WriteRow(System.Xml.XmlWriter w, int number, string[] cells, int style)
        {
            w.WriteStartElement("row", Main);
            w.WriteAttributeString("r", number.ToString(System.Globalization.CultureInfo.InvariantCulture));
            for (int i = 0; i < cells.Length; i++)
            {
                var value = Clean(cells[i]);
                // Empty cells are left out; the column style still marks them as text.
                if (value.Length == 0) continue;
                w.WriteStartElement("c", Main);
                w.WriteAttributeString("r", Column(i) + number);
                w.WriteAttributeString("s", style.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (value.Length > 0)
                {
                    w.WriteAttributeString("t", "inlineStr");
                    w.WriteStartElement("is", Main);
                    w.WriteStartElement("t", Main);
                    if (value.Trim() != value) w.WriteAttributeString("xml", "space", null, "preserve");
                    w.WriteString(value);
                    w.WriteEndElement(); w.WriteEndElement();
                }
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }

        static void Element(System.Xml.XmlWriter w, string name, params string[] attributes)
        {
            w.WriteStartElement(name, name == "Relationship" ? "http://schemas.openxmlformats.org/package/2006/relationships" : "http://schemas.openxmlformats.org/package/2006/content-types");
            for (int i = 0; i < attributes.Length; i += 2) w.WriteAttributeString(attributes[i], attributes[i + 1]);
            w.WriteEndElement();
        }

        static void RawPart(ZipArchive zip, string name, string xml)
        {
            using (var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open())
            using (var w = new StreamWriter(stream, new UTF8Encoding(false)))
                w.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml);
        }

        static void Part(ZipArchive zip, string name, Action<System.Xml.XmlWriter> body)
        {
            using (var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open())
            using (var w = System.Xml.XmlWriter.Create(stream, new System.Xml.XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            {
                w.WriteStartDocument(true);
                body(w);
                w.WriteEndDocument();
            }
        }
    }
}
