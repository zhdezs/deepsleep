using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace TrollWrangler;

/// <summary>
/// 最小可用的 PPTX 打包器：每页一张整页 PNG，铺满整张幻灯片。
/// 不引第三方库（不假设用户机器上有 Office / node / python-pptx），直接按 OOXML 结构写 ZIP。
/// 结构：presentation + 1 个 slideMaster + 1 个空白版式 + N 张 slide，每张 slide 只有一张图片。
/// </summary>
public static class PptxWriter
{
    private const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string NsPkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>
    /// 把若干张 PNG 打成一份 .pptx。
    /// </summary>
    /// <param name="outPath">输出文件（.pptx）</param>
    /// <param name="pngs">按放映顺序排好的整页图片</param>
    /// <param name="pageW">页面基准宽（只用来算比例，像素值本身不重要）</param>
    /// <param name="pageH">页面基准高</param>
    public static string Write(string outPath, IReadOnlyList<string> pngs, double pageW, double pageH)
    {
        if (pngs == null || pngs.Count == 0) throw new ArgumentException("没有页面可以导出", nameof(pngs));
        if (pageW <= 0 || pageH <= 0) { pageW = 1280; pageH = 720; }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)) ?? ".");

        // 幻灯片宽固定 13.333 英寸（12192000 EMU），高按页面比例算
        const long cx = 12192000L;
        long cy = (long)Math.Round(cx * pageH / pageW);
        if (cy <= 0) cy = 6858000L;

        int n = pngs.Count;
        // 让人能在导出时先删旧文件重写：不就地改，先写 .tmp 再替换
        string tmp = outPath + ".part";
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }

        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Put(string name, string text)
            {
                var e = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var s = e.Open();
                var bytes = Encoding.UTF8.GetBytes(text);
                s.Write(bytes, 0, bytes.Length);
            }

            Put("[Content_Types].xml", ContentTypes(n));
            Put("_rels/.rels", RootRels());
            Put("ppt/presentation.xml", PresentationXml(n, cx, cy));
            Put("ppt/_rels/presentation.xml.rels", PresentationRels(n));
            Put("ppt/slideMasters/slideMaster1.xml", MasterXml());
            Put("ppt/slideMasters/_rels/slideMaster1.xml.rels", MasterRels());
            Put("ppt/slideLayouts/slideLayout1.xml", LayoutXml());
            Put("ppt/slideLayouts/_rels/slideLayout1.xml.rels", LayoutRels());
            Put("ppt/theme/theme1.xml", ThemeXml());

            for (int i = 0; i < n; i++)
            {
                int k = i + 1;
                Put($"ppt/slides/slide{k}.xml", SlideXml(k, cx, cy));
                Put($"ppt/slides/_rels/slide{k}.xml.rels", SlideRels(k));
                var media = zip.CreateEntry($"ppt/media/image{k}.png", CompressionLevel.NoCompression);
                using var ms = media.Open();
                var bytes = File.ReadAllBytes(pngs[i]);
                ms.Write(bytes, 0, bytes.Length);
            }
        }

        try
        {
            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tmp, outPath);
        }
        catch
        {
            // 目标被 PowerPoint 占着：保留 .part，报给上层
            throw new IOException("写不进 " + outPath + "（可能正被 PowerPoint 打开），临时文件留在 " + tmp);
        }
        return outPath;
    }

    private static string ContentTypes(int n)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">""");
        sb.Append("""<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>""");
        sb.Append("""<Default Extension="xml" ContentType="application/xml"/>""");
        sb.Append("""<Default Extension="png" ContentType="image/png"/>""");
        sb.Append("""<Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>""");
        sb.Append("""<Override PartName="/ppt/slideMasters/slideMaster1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml"/>""");
        sb.Append("""<Override PartName="/ppt/slideLayouts/slideLayout1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml"/>""");
        for (int i = 1; i <= n; i++)
            sb.Append($"""<Override PartName="/ppt/slides/slide{i}.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>""");
        sb.Append("""<Override PartName="/ppt/theme/theme1.xml" ContentType="application/vnd.openxmlformats-officedocument.theme+xml"/>""");
        sb.Append("</Types>");
        return sb.ToString();
    }

    private static string RootRels() =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        $"""<Relationships xmlns="{NsPkgRel}"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/></Relationships>""";

    private static string PresentationXml(int n, long cx, long cy)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append($"""<p:presentation xmlns:a="{NsA}" xmlns:r="{NsR}" xmlns:p="{NsP}" saveSubsetFonts="1">""");
        sb.Append("""<p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rId1"/></p:sldMasterIdLst>""");
        sb.Append("<p:sldIdLst>");
        for (int i = 1; i <= n; i++)
            sb.Append($"""<p:sldId id="{255 + i}" r:id="rId{i + 1}"/>""");
        sb.Append("</p:sldIdLst>");
        sb.Append($"""<p:sldSz cx="{cx}" cy="{cy}"/><p:notesSz cx="6858000" cy="9144000"/>""");
        sb.Append("</p:presentation>");
        return sb.ToString();
    }

    private static string PresentationRels(int n)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append($"""<Relationships xmlns="{NsPkgRel}">""");
        sb.Append("""<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="slideMasters/slideMaster1.xml"/>""");
        for (int i = 1; i <= n; i++)
            sb.Append($"""<Relationship Id="rId{i + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide{i}.xml"/>""");
        sb.Append($"""<Relationship Id="rId{n + 2}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme" Target="theme/theme1.xml"/>""");
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    private static string SlideXml(int k, long cx, long cy)
    {
        return $$"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sld xmlns:a="{{NsA}}" xmlns:r="{{NsR}}" xmlns:p="{{NsP}}">
<p:cSld>
<p:spTree>
<p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
<p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
<p:pic>
<p:nvPicPr><p:cNvPr id="2" name="页面 {{k}}"/><p:cNvPicPr><a:picLocks noChangeAspect="1"/></p:cNvPicPr><p:nvPr/></p:nvPicPr>
<p:blipFill><a:blip r:embed="rId2"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>
<p:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="{{cx}}" cy="{{cy}}"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
</p:pic>
</p:spTree>
</p:cSld>
<p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr>
</p:sld>
""";
    }

    private static string SlideRels(int k) =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        $"""<Relationships xmlns="{NsPkgRel}"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="../media/image{k}.png"/></Relationships>""";

    private static string MasterXml() =>
        $$"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sldMaster xmlns:a="{{NsA}}" xmlns:r="{{NsR}}" xmlns:p="{{NsP}}">
<p:cSld>
<p:bg><p:bgPr><a:solidFill><a:srgbClr val="FFFFFF"/></a:solidFill><a:effectLst/></p:bgPr></p:bg>
<p:spTree>
<p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
<p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
</p:spTree>
</p:cSld>
<p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>
<p:sldLayoutIdLst><p:sldLayoutId id="2147483649" r:id="rId1"/></p:sldLayoutIdLst>
<p:txStyles>
<p:titleStyle><a:lvl1pPr><a:defRPr sz="4400"/></a:lvl1pPr></p:titleStyle>
<p:bodyStyle><a:lvl1pPr><a:defRPr sz="2000"/></a:lvl1pPr></p:bodyStyle>
<p:otherStyle><a:lvl1pPr><a:defRPr/></a:lvl1pPr></p:otherStyle>
</p:txStyles>
</p:sldMaster>
""";

    private static string MasterRels() =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        $"""<Relationships xmlns="{NsPkgRel}"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme" Target="../theme/theme1.xml"/></Relationships>""";

    private static string LayoutXml() =>
        $$"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sldLayout xmlns:a="{{NsA}}" xmlns:r="{{NsR}}" xmlns:p="{{NsP}}" type="blank" preserve="1">
<p:cSld name="空白">
<p:spTree>
<p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
<p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
</p:spTree>
</p:cSld>
<p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr>
</p:sldLayout>
""";

    private static string LayoutRels() =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        $"""<Relationships xmlns="{NsPkgRel}"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="../slideMasters/slideMaster1.xml"/></Relationships>""";

    private static string ThemeXml() =>
        $$"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<a:theme xmlns:a="{{NsA}}" name="DeepSleep">
<a:themeElements>
<a:clrScheme name="DeepSleep">
<a:dk1><a:sysClr val="windowText" lastClr="000000"/></a:dk1>
<a:lt1><a:sysClr val="window" lastClr="FFFFFF"/></a:lt1>
<a:dk2><a:srgbClr val="1B2430"/></a:dk2>
<a:lt2><a:srgbClr val="F4F6F8"/></a:lt2>
<a:accent1><a:srgbClr val="0B55CC"/></a:accent1>
<a:accent2><a:srgbClr val="12A594"/></a:accent2>
<a:accent3><a:srgbClr val="F0A22E"/></a:accent3>
<a:accent4><a:srgbClr val="D9534F"/></a:accent4>
<a:accent5><a:srgbClr val="7A5AF8"/></a:accent5>
<a:accent6><a:srgbClr val="5B6B7B"/></a:accent6>
<a:hlink><a:srgbClr val="0B55CC"/></a:hlink>
<a:folHlink><a:srgbClr val="7A5AF8"/></a:folHlink>
</a:clrScheme>
<a:fontScheme name="DeepSleep">
<a:majorFont><a:latin typeface="Microsoft YaHei"/><a:ea typeface="Microsoft YaHei"/><a:cs typeface=""/></a:majorFont>
<a:minorFont><a:latin typeface="Microsoft YaHei"/><a:ea typeface="Microsoft YaHei"/><a:cs typeface=""/></a:minorFont>
</a:fontScheme>
<a:fmtScheme name="DeepSleep">
<a:fillStyleLst>
<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
<a:solidFill><a:schemeClr val="phClr"><a:tint val="60000"/></a:schemeClr></a:solidFill>
<a:solidFill><a:schemeClr val="phClr"><a:shade val="60000"/></a:schemeClr></a:solidFill>
</a:fillStyleLst>
<a:lnStyleLst>
<a:ln w="6350" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/></a:ln>
<a:ln w="12700" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/></a:ln>
<a:ln w="19050" cap="flat" cmpd="sng" algn="ctr"><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:prstDash val="solid"/></a:ln>
</a:lnStyleLst>
<a:effectStyleLst>
<a:effectStyle><a:effectLst/></a:effectStyle>
<a:effectStyle><a:effectLst/></a:effectStyle>
<a:effectStyle><a:effectLst/></a:effectStyle>
</a:effectStyleLst>
<a:bgFillStyleLst>
<a:solidFill><a:schemeClr val="phClr"/></a:solidFill>
<a:solidFill><a:schemeClr val="phClr"><a:tint val="95000"/></a:schemeClr></a:solidFill>
<a:solidFill><a:schemeClr val="phClr"><a:shade val="95000"/></a:schemeClr></a:solidFill>
</a:bgFillStyleLst>
</a:fmtScheme>
</a:themeElements>
</a:theme>
""";
}
