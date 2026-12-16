using System.IO.Compression;
using System.Text;

namespace Filer.Host.Storage;

/// <summary>The bridge accepts only a built-in identifier, never a template path or arbitrary bytes.</summary>
internal static class NewFileTemplates
{
    public static byte[] GetContent(CreateFileOptions? options, string volumeId, string path)
    {
        if (options?.TemplateId is not { } id)
            return []; // Ordinary create/truncate, including filesystem driver calls.

        if (options.Overwrite || id.Length is < 2 or > 4 ||
            !string.Equals(Path.GetExtension(path), "." + id, StringComparison.OrdinalIgnoreCase))
            throw InvalidTemplate();

        byte[] content = id switch
        {
            "txt" or "md" or "csv" or "py" => [],
            "json" => "{}\n"u8.ToArray(),
            "yaml" => "---\n{}\n"u8.ToArray(),
            "html" => "<!doctype html>\n<html lang=\"zh-CN\">\n<head>\n  <meta charset=\"utf-8\">\n  <title></title>\n</head>\n<body>\n</body>\n</html>\n"u8.ToArray(),
            "docx" => Package(Word),
            "xlsx" => Package(Excel),
            "pptx" => Package(PowerPoint),
            _ => throw InvalidTemplate(),
        };
        return content.Length <= 64 * 1024 ? content : throw InvalidTemplate();

        StorageException InvalidTemplate() => new(StorageErrorCode.InvalidOperation,
            "新建文件需要使用匹配扩展名的内置模板，且不能覆盖已有文件。", volumeId, path);
    }

    private const string OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Presentation = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";

    private static byte[] Package(Action<OfficePackage> build)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var package = new OfficePackage(zip);
            build(package);
            package.WriteTypes();
        }
        return buffer.ToArray();
    }

    private sealed class OfficePackage(ZipArchive zip)
    {
        private readonly StringBuilder _parts = new();

        public void Part(string path, string type, string xml)
        {
            _parts.Append($"<Override PartName=\"/{path}\" ContentType=\"application/vnd.openxmlformats-officedocument.{type}+xml\"/>");
            Write(path, xml);
        }

        public void Relationships(string path, params (string Type, string Target)[] links)
        {
            var xml = new StringBuilder("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            for (var i = 0; i < links.Length; i++)
                xml.Append($"<Relationship Id=\"rId{i + 1}\" Type=\"{OfficeRelationships}/{links[i].Type}\" Target=\"{links[i].Target}\"/>");
            Write(path, xml.Append("</Relationships>").ToString());
        }

        public void WriteTypes() => Write("[Content_Types].xml", $"""
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              {_parts}
            </Types>
            """);

        private void Write(string path, string xml)
        {
            var entry = zip.CreateEntry(path);
            entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var output = entry.Open();
            output.Write(Encoding.UTF8.GetBytes(xml));
        }
    }

    private static void Word(OfficePackage package)
    {
        package.Relationships("_rels/.rels", ("officeDocument", "word/document.xml"));
        package.Part("word/document.xml", "wordprocessingml.document.main", """
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body><w:p/></w:body>
            </w:document>
            """);
    }

    private static void Excel(OfficePackage package)
    {
        package.Relationships("_rels/.rels", ("officeDocument", "xl/workbook.xml"));
        package.Part("xl/workbook.xml", "spreadsheetml.sheet.main", $"""
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="{OfficeRelationships}">
              <sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets>
            </workbook>
            """);
        package.Relationships("xl/_rels/workbook.xml.rels", ("worksheet", "worksheets/sheet1.xml"));
        package.Part("xl/worksheets/sheet1.xml", "spreadsheetml.worksheet", """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData/></worksheet>
            """);
    }

    private static void PowerPoint(OfficePackage package)
    {
        const string namespaces = $"xmlns:p=\"{Presentation}\" xmlns:a=\"{Drawing}\" xmlns:r=\"{OfficeRelationships}\"";
        const string blankSlide = """
            <p:cSld><p:spTree>
              <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
              <p:grpSpPr/>
            </p:spTree></p:cSld>
            """;
        package.Relationships("_rels/.rels", ("officeDocument", "ppt/presentation.xml"));
        package.Part("ppt/presentation.xml", "presentationml.presentation.main", $"""
            <p:presentation {namespaces}>
              <p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rId1"/></p:sldMasterIdLst>
              <p:sldIdLst><p:sldId id="256" r:id="rId2"/></p:sldIdLst>
              <p:sldSz cx="12192000" cy="6858000" type="screen16x9"/>
              <p:notesSz cx="6858000" cy="9144000"/>
            </p:presentation>
            """);
        package.Relationships("ppt/_rels/presentation.xml.rels",
            ("slideMaster", "slideMasters/slideMaster1.xml"), ("slide", "slides/slide1.xml"),
            ("theme", "theme/theme1.xml"), ("presProps", "presProps.xml"));
        package.Part("ppt/presProps.xml", "presentationml.presProps", $"<p:presentationPr {namespaces}/>");
        package.Part("ppt/slides/slide1.xml", "presentationml.slide", $"<p:sld {namespaces}>{blankSlide}</p:sld>");
        package.Relationships("ppt/slides/_rels/slide1.xml.rels", ("slideLayout", "../slideLayouts/slideLayout1.xml"));
        package.Part("ppt/slideLayouts/slideLayout1.xml", "presentationml.slideLayout",
            $"<p:sldLayout {namespaces} type=\"blank\" preserve=\"1\">{blankSlide}</p:sldLayout>");
        package.Relationships("ppt/slideLayouts/_rels/slideLayout1.xml.rels", ("slideMaster", "../slideMasters/slideMaster1.xml"));
        package.Part("ppt/slideMasters/slideMaster1.xml", "presentationml.slideMaster", $"""
            <p:sldMaster {namespaces}>
              {blankSlide}
              <p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3"
                        accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>
              <p:sldLayoutIdLst><p:sldLayoutId id="2147483649" r:id="rId1"/></p:sldLayoutIdLst>
            </p:sldMaster>
            """);
        package.Relationships("ppt/slideMasters/_rels/slideMaster1.xml.rels",
            ("slideLayout", "../slideLayouts/slideLayout1.xml"), ("theme", "../theme/theme1.xml"));
        package.Part("ppt/theme/theme1.xml", "theme", BlankTheme);
    }

    // DrawingML requires three styles in each list, even for a completely blank slide.
    private const string Font = """<a:latin typeface="Calibri"/><a:ea typeface=""/><a:cs typeface=""/>""";
    private const string Fill = """<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>""";
    private const string Line = $"<a:ln>{Fill}</a:ln>";
    private const string Effect = "<a:effectStyle><a:effectLst/></a:effectStyle>";
    private const string BlankTheme = $"""
        <a:theme xmlns:a="{Drawing}" name="Default"><a:themeElements>
          <a:clrScheme name="Default">
            <a:dk1><a:srgbClr val="000000"/></a:dk1><a:lt1><a:srgbClr val="FFFFFF"/></a:lt1>
            <a:dk2><a:srgbClr val="24304A"/></a:dk2><a:lt2><a:srgbClr val="ECEFF4"/></a:lt2>
            <a:accent1><a:srgbClr val="3268AC"/></a:accent1><a:accent2><a:srgbClr val="EF7F26"/></a:accent2>
            <a:accent3><a:srgbClr val="696969"/></a:accent3><a:accent4><a:srgbClr val="E3B12B"/></a:accent4>
            <a:accent5><a:srgbClr val="43A3C5"/></a:accent5><a:accent6><a:srgbClr val="479470"/></a:accent6>
            <a:hlink><a:srgbClr val="0000FF"/></a:hlink><a:folHlink><a:srgbClr val="800080"/></a:folHlink>
          </a:clrScheme>
          <a:fontScheme name="Default"><a:majorFont>{Font}</a:majorFont><a:minorFont>{Font}</a:minorFont></a:fontScheme>
          <a:fmtScheme name="Default">
            <a:fillStyleLst>{Fill}{Fill}{Fill}</a:fillStyleLst><a:lnStyleLst>{Line}{Line}{Line}</a:lnStyleLst>
            <a:effectStyleLst>{Effect}{Effect}{Effect}</a:effectStyleLst>
            <a:bgFillStyleLst>{Fill}{Fill}{Fill}</a:bgFillStyleLst>
          </a:fmtScheme>
        </a:themeElements></a:theme>
        """;
}
