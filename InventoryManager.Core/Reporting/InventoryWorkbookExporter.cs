using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace InventoryManager.Core.Reporting;

/// <summary>Read-only saved-inventory snapshot. Uses native Open XML; Excel need not be installed.</summary>
public static class InventoryWorkbookExporter
{
    private const string Spreadsheet="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Relationships="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private sealed record Sheet(string Name,string[] Headers,List<string[]> Rows);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(in Guid id,uint flags,IntPtr token,out IntPtr path);
    public static string DownloadsDirectory()
    {
        var id=new Guid("374DE290-123F-4565-9164-39C4925E467B");
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(in id,0,IntPtr.Zero,out var pointer));
        try{return Marshal.PtrToStringUni(pointer)??throw new IOException("Windows Downloads folder could not be resolved.");}
        finally{Marshal.FreeCoTaskMem(pointer);}
    }
    public static string Export(string inventoryPath,string outputPath)
    {
        // Do not use InventoryStore.Load: its legacy migrations can write to the source.
        var inventoryBytes=File.ReadAllBytes(inventoryPath);
        using var inventory=JsonDocument.Parse(inventoryBytes);
        var records=inventory.RootElement.ValueKind switch {
            JsonValueKind.Array=>inventory.RootElement.EnumerateArray().ToArray(),
            JsonValueKind.Object=>new[]{inventory.RootElement},
            _=>throw new InvalidDataException("Inventory must contain an array of saved records.")};
        if(records.Any(r=>r.ValueKind!=JsonValueKind.Object))throw new InvalidDataException("Inventory contains a malformed record; the export was not completed.");
        var accessoryPath=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inventoryPath))!,"accessories.json");
        var accessoryBytes=File.Exists(accessoryPath)?File.ReadAllBytes(accessoryPath):null;
        using var accessory=accessoryBytes is null?null:JsonDocument.Parse(accessoryBytes);
        var accessories=Array.Empty<JsonElement>();var categories=Array.Empty<JsonElement>();
        if(accessory is not null)
        {
            if(!accessory.RootElement.TryGetProperty("Items",out var items)||items.ValueKind!=JsonValueKind.Array ||
                !accessory.RootElement.TryGetProperty("Categories",out var cats)||cats.ValueKind!=JsonValueKind.Array)
                throw new InvalidDataException("Accessories data is invalid; the full export was not completed.");
            accessories=items.EnumerateArray().ToArray();categories=cats.EnumerateArray().ToArray();
            if(accessories.Any(r=>r.ValueKind!=JsonValueKind.Object))throw new InvalidDataException("An accessory record is malformed.");
        }
        var eastern=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,"Eastern Standard Time");
        var overview=new Sheet("Summary",["Item","Value"],[
            ["Full inventory snapshot",eastern.ToString("yyyy-MM-dd HH:mm:ss zzz")+" (Eastern)"],
            ["Inventory records",records.Length.ToString()], ["Accessory items",accessories.Length.ToString()],
            ["Scope","All saved records, all statuses and all stored fields. No screen filters or AD lookups."],
            ["All Staff","Saved All Staff records are included in Inventory. Live AD-only People results are not stored inventory and are not queried."],
            ["Source inventory",Path.GetFullPath(inventoryPath)], ["Inventory SHA256",Convert.ToHexString(SHA256.HashData(inventoryBytes))],
            ["Source accessories",accessoryBytes is null?"No accessories file exists":accessoryPath],
            ["Accessories SHA256",accessoryBytes is null?"Not applicable":Convert.ToHexString(SHA256.HashData(accessoryBytes))],
            ["Snapshot timing","Sources read separately during this run; this is the saved data at export time, including catch-up runs."],
            ["Values","Stored values are exported as text to preserve identifiers and prevent spreadsheet formulas from running."]]);
        foreach(var group in records.GroupBy(r=>r.TryGetProperty("Status",out var status)?status.ToString():"(blank)").OrderBy(g=>g.Key))
            overview.Rows.Add(["Inventory status: "+group.Key,group.Count().ToString()]);
        var sheets=new[]{overview,FromObjects("Inventory",records,new[]{"Id","Status"}.Concat(InventorySchema.FieldDefs.Select(f=>f.Key))),
            FromObjects("Accessories",accessories,["Id","Category","AssetTag","Model","SerialNumber","Username","AssignedName","Location","Notes","Retired"]),
            new Sheet("Accessory categories",["Category","Items"],categories.Select(c=>new[]{c.ToString(),accessories.Count(a=>a.TryGetProperty("Category",out var category)&&category.ToString()==c.ToString()).ToString()}).ToList())};
        outputPath=Path.GetFullPath(outputPath);Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temp=outputPath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var zip=new ZipArchive(stream,ZipArchiveMode.Create))
            {
                Write(zip,"[Content_Types].xml",w=>{
                    w.WriteStartElement("Types","http://schemas.openxmlformats.org/package/2006/content-types");
                    Empty(w,"Default",("Extension","rels"),("ContentType","application/vnd.openxmlformats-package.relationships+xml"));
                    Empty(w,"Default",("Extension","xml"),("ContentType","application/xml"));
                    Empty(w,"Override",("PartName","/xl/workbook.xml"),("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"));
                    for(var i=1;i<=sheets.Length;i++)Empty(w,"Override",("PartName",$"/xl/worksheets/sheet{i}.xml"),("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"));
                    Empty(w,"Override",("PartName","/xl/styles.xml"),("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"));w.WriteEndElement();});
                Write(zip,"_rels/.rels",w=>{w.WriteStartElement("Relationships","http://schemas.openxmlformats.org/package/2006/relationships");Empty(w,"Relationship",("Id","rId1"),("Type",Relationships+"/officeDocument"),("Target","xl/workbook.xml"));w.WriteEndElement();});
                Write(zip,"xl/workbook.xml",w=>{w.WriteStartElement("workbook",Spreadsheet);w.WriteStartElement("sheets",Spreadsheet);for(var i=0;i<sheets.Length;i++){w.WriteStartElement("sheet",Spreadsheet);w.WriteAttributeString("name",sheets[i].Name);w.WriteAttributeString("sheetId",(i+1).ToString());w.WriteAttributeString("r","id",Relationships,"rId"+(i+1));w.WriteEndElement();}w.WriteEndElement();w.WriteEndElement();});
                Write(zip,"xl/_rels/workbook.xml.rels",w=>{w.WriteStartElement("Relationships","http://schemas.openxmlformats.org/package/2006/relationships");for(var i=1;i<=sheets.Length;i++)Empty(w,"Relationship",("Id","rId"+i),("Type",Relationships+"/worksheet"),("Target",$"worksheets/sheet{i}.xml"));Empty(w,"Relationship",("Id","styles"),("Type",Relationships+"/styles"),("Target","styles.xml"));w.WriteEndElement();});
                Write(zip,"xl/styles.xml",w=>w.WriteRaw("<styleSheet xmlns=\""+Spreadsheet+"\"><fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><color rgb=\"FFFFFFFF\"/><name val=\"Calibri\"/></font></fonts><fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill><fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF17465E\"/><bgColor indexed=\"64\"/></patternFill></fill></fills><borders count=\"1\"><border/></borders><cellStyleXfs count=\"1\"><xf/></cellStyleXfs><cellXfs count=\"2\"><xf fontId=\"0\" fillId=\"0\" borderId=\"0\" numFmtId=\"0\" xfId=\"0\"/><xf fontId=\"1\" fillId=\"2\" borderId=\"0\" numFmtId=\"0\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\"/></cellXfs><cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>"));
                for(var i=0;i<sheets.Length;i++){var sheet=sheets[i];Write(zip,$"xl/worksheets/sheet{i+1}.xml",w=>WriteSheet(w,sheet));}
            }
            // Never overwrite an earlier monthly snapshot or a file the user already has open.
            File.Move(temp,outputPath,false);return outputPath;
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    private static Sheet FromObjects(string name,JsonElement[] rows,IEnumerable<string> preferred)
    {
        var keys=preferred.Concat(rows.SelectMany(r=>r.EnumerateObject().Select(p=>p.Name))).Distinct(StringComparer.Ordinal).ToArray();
        return new(name,keys,rows.Select(r=>keys.Select(k=>r.TryGetProperty(k,out var value)?value.ValueKind==JsonValueKind.Null?"":value.ValueKind==JsonValueKind.String?value.GetString()!:value.GetRawText():"").ToArray()).ToList());
    }
    private static void Write(ZipArchive zip,string name,Action<XmlWriter> action)
    {
        using var stream=zip.CreateEntry(name,CompressionLevel.Optimal).Open();using var writer=XmlWriter.Create(stream,new(){Encoding=new UTF8Encoding(false)});action(writer);
    }
    private static void Empty(XmlWriter w,string name,params (string Key,string Value)[] attrs){w.WriteStartElement(name,w.LookupPrefix(Spreadsheet) is not null?Spreadsheet:w.LookupPrefix("http://schemas.openxmlformats.org/package/2006/content-types") is not null?"http://schemas.openxmlformats.org/package/2006/content-types":"http://schemas.openxmlformats.org/package/2006/relationships");foreach(var a in attrs)w.WriteAttributeString(a.Key,a.Value);w.WriteEndElement();}
    private static string Column(int index){var name="";for(index++;index>0;index=(index-1)/26)name=(char)('A'+(index-1)%26)+name;return name;}
    private static void WriteSheet(XmlWriter w,Sheet sheet)
    {
        if(sheet.Headers.Length>16384||sheet.Rows.Count>1048575)throw new InvalidDataException("Inventory exceeds Excel worksheet limits.");
        w.WriteStartElement("worksheet",Spreadsheet);w.WriteStartElement("sheetViews",Spreadsheet);w.WriteStartElement("sheetView",Spreadsheet);w.WriteAttributeString("workbookViewId","0");Empty(w,"pane",("ySplit","1"),("topLeftCell","A2"),("activePane","bottomLeft"),("state","frozen"));w.WriteEndElement();w.WriteEndElement();
        w.WriteStartElement("cols",Spreadsheet);for(var c=0;c<sheet.Headers.Length;c++)Empty(w,"col",("min",(c+1).ToString()),("max",(c+1).ToString()),("width",sheet.Name=="Summary"?(c==0?"30":"110"):Math.Clamp(Math.Max(sheet.Headers[c].Length,sheet.Rows.Select(r=>r[c].Length).DefaultIfEmpty().Max())+2,14,50).ToString()),("customWidth","1"));w.WriteEndElement();
        w.WriteStartElement("sheetData",Spreadsheet);var rowNumber=0;
        foreach(var row in new[]{sheet.Headers}.Concat(sheet.Rows))
        {
            rowNumber++;w.WriteStartElement("row",Spreadsheet);w.WriteAttributeString("r",rowNumber.ToString());
            for(var c=0;c<row.Length;c++){
                if(row[c].Length>32767)throw new InvalidDataException($"{sheet.Name} row {rowNumber}, column {sheet.Headers[c]} exceeds Excel's text limit; no data was truncated.");
                w.WriteStartElement("c",Spreadsheet);w.WriteAttributeString("r",Column(c)+rowNumber);w.WriteAttributeString("t","inlineStr");if(rowNumber==1)w.WriteAttributeString("s","1");w.WriteStartElement("is",Spreadsheet);w.WriteStartElement("t",Spreadsheet);w.WriteAttributeString("xml","space",null,"preserve");w.WriteString(row[c]);w.WriteEndElement();w.WriteEndElement();w.WriteEndElement();
            }w.WriteEndElement();
        }w.WriteEndElement();Empty(w,"autoFilter",("ref",$"A1:{Column(sheet.Headers.Length-1)}{sheet.Rows.Count+1}"));w.WriteEndElement();
    }
}
