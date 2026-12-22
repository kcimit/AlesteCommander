using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlesteCommander.Controls;
using AlesteCommander.Core.Markdown;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;

namespace AlesteCommander.Tests;

public class DocxTests
{
    private const string Names = """xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:wp="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing" xmlns:m="http://schemas.openxmlformats.org/officeDocument/2006/math" xmlns:v="urn:schemas-microsoft-com:vml" xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006" xmlns:wps="http://schemas.microsoft.com/office/word/2010/wordprocessingShape" """;

    private const string Styles = """
        <w:style w:type="paragraph" w:default="1" w:styleId="Standard"><w:name w:val="Normal"/></w:style>
        <w:style w:type="paragraph" w:styleId="berschrift1"><w:name w:val="heading 1"/><w:basedOn w:val="Standard"/><w:pPr><w:numPr><w:numId w:val="3"/></w:numPr><w:outlineLvl w:val="0"/></w:pPr><w:rPr><w:b/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="berschrift2"><w:name w:val="heading 2"/><w:basedOn w:val="berschrift1"/><w:pPr><w:numPr><w:ilvl w:val="1"/><w:numId w:val="3"/></w:numPr><w:outlineLvl w:val="1"/></w:pPr></w:style>
        <w:style w:type="paragraph" w:styleId="Eigene"><w:name w:val="My own"/><w:basedOn w:val="berschrift2"/><w:pPr><w:numPr><w:numId w:val="0"/></w:numPr></w:pPr></w:style>
        <w:style w:type="paragraph" w:styleId="Titel"><w:name w:val="Title"/></w:style>
        <w:style w:type="paragraph" w:styleId="Verzeichnis1"><w:name w:val="toc 1"/></w:style>
        <w:style w:type="paragraph" w:styleId="Verzeichnis2"><w:name w:val="toc 2"/></w:style>
        <w:style w:type="paragraph" w:styleId="Zitat"><w:name w:val="Quote"/><w:rPr><w:i/></w:rPr></w:style>
        <w:style w:type="character" w:styleId="Fett"><w:name w:val="Strong"/><w:rPr><w:b/></w:rPr></w:style>
        <w:style w:type="table" w:styleId="Gitter"><w:name w:val="Table Grid"/></w:style>
        <w:style w:type="table" w:styleId="Bunt"><w:name w:val="Colorful"/><w:tblStylePr w:type="firstRow"><w:rPr><w:b/></w:rPr></w:tblStylePr></w:style>
        <w:style w:type="paragraph" w:styleId="A"><w:name w:val="A"/><w:basedOn w:val="B"/></w:style>
        <w:style w:type="paragraph" w:styleId="B"><w:name w:val="B"/><w:basedOn w:val="A"/></w:style>
        """;

    private static string Level(int level, string format, string text, int start = 1) => $"""<w:lvl w:ilvl="{level}"><w:start w:val="{start}"/><w:numFmt w:val="{format}"/><w:lvlText w:val="{text}"/></w:lvl>""";

    /// <summary>1: numbers, letters and Roman numbers. 2: dots. 3: headings. 4: as 1, but starts again at 5.</summary>
    private static readonly string Numbering = $"""
        <w:abstractNum w:abstractNumId="10">{Level(0, "decimal", "%1.")}{Level(1, "lowerLetter", "%2)")}{Level(2, "lowerRoman", "(%3)")}</w:abstractNum>
        <w:abstractNum w:abstractNumId="11">{Level(0, "bullet", "")}{Level(1, "bullet", "o")}</w:abstractNum>
        <w:abstractNum w:abstractNumId="12">{Level(0, "upperRoman", "%1")}{Level(1, "decimal", "%1.%2")}</w:abstractNum>
        <w:num w:numId="1"><w:abstractNumId w:val="10"/></w:num>
        <w:num w:numId="2"><w:abstractNumId w:val="11"/></w:num>
        <w:num w:numId="3"><w:abstractNumId w:val="12"/></w:num>
        <w:num w:numId="4"><w:abstractNumId w:val="10"/><w:lvlOverride w:ilvl="0"><w:startOverride w:val="5"/></w:lvlOverride></w:num>
        """;

    /// <summary>5: with a zero in front of the numbers below 10. 6: counts from 0.</summary>
    internal static readonly string MoreNumbering = $"""
        <w:abstractNum w:abstractNumId="20">{Level(0, "decimalZero", "%1.")}</w:abstractNum>
        <w:abstractNum w:abstractNumId="21">{Level(0, "decimal", "%1.", 0)}</w:abstractNum>
        <w:num w:numId="5"><w:abstractNumId w:val="20"/></w:num>
        <w:num w:numId="6"><w:abstractNumId w:val="21"/></w:num>
        """;

    internal static string WithMoreNumbering(string text) => text.Replace("</w:numbering>", MoreNumbering + "</w:numbering>");

    /// <summary>A Word document with this inside of its body.</summary>
    /// <param name="rename">Gives the parts of the document other names.</param>
    internal static MemoryStream Docx(string body, string links = "", string notes = "", IEnumerable<(string Name, byte[] Bytes)>? more = null, Func<string, string>? change = null, Func<string, string>? rename = null)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("[Content_Types].xml", "<Types/>");
            Add("_rels/.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="officeDocument" Target="word/document.xml"/></Relationships>""");
            Add("word/document.xml", $"<w:document {Names}><w:body>{body}<w:sectPr/></w:body></w:document>");
            Add("word/styles.xml", $"<w:styles {Names}>{Styles}</w:styles>");
            Add("word/numbering.xml", $"<w:numbering {Names}>{Numbering}</w:numbering>");
            Add("word/footnotes.xml", $"<w:footnotes {Names}>{notes}</w:footnotes>");
            Add("word/_rels/document.xml.rels", $"<Relationships>{links}</Relationships>");
            foreach (var (name, bytes) in more ?? [])
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(bytes);
            }

            void Add(string name, string text)
            {
                using Stream entry = zip.CreateEntry(rename?.Invoke(name) ?? name).Open();
                entry.Write(Encoding.UTF8.GetBytes(change?.Invoke(text) ?? text));
            }
        }
        stream.Position = 0;
        return stream;
    }

    internal static string Run(string text, string look = "") => $"""<w:r><w:rPr>{look}</w:rPr><w:t xml:space="preserve">{text}</w:t></w:r>""";
    internal static string P(string text, string look = "") => $"<w:p><w:pPr>{look}</w:pPr>{(text.StartsWith('<') ? text : Run(text))}</w:p>";
    internal static string Styled(string style, string text) => P(text, $"""<w:pStyle w:val="{style}"/>""");
    internal static string Item(int list, int level, string text) => P(text, $"""<w:numPr><w:ilvl w:val="{level}"/><w:numId w:val="{list}"/></w:numPr>""");
    internal static string Cell(string content, int span = 1) => $"""<w:tc><w:tcPr><w:gridSpan w:val="{span}"/></w:tcPr>{content}</w:tc>""";
    internal static string Table(string style, params string[] rows) => $"""<w:tbl><w:tblPr><w:tblStyle w:val="{style}"/><w:tblLook w:firstRow="1"/></w:tblPr>{string.Concat(rows.Select(r => r.StartsWith("<w:tr>") ? r : $"<w:tr>{r}</w:tr>"))}</w:tbl>""";
    internal static string Picture(string id, int width = 100) => $"""<w:r><w:drawing><wp:inline><wp:extent cx="{width * 9525}" cy="9525"/><wp:docPr id="1" name="x" descr="Alt"/><a:graphic><a:blip r:embed="{id}"/></a:graphic></wp:inline></w:drawing></w:r>""";
    private static string Field(string code, string result) => $"""<w:r><w:fldChar w:fldCharType="begin"/></w:r><w:r><w:instrText>{code}</w:instrText></w:r><w:r><w:fldChar w:fldCharType="separate"/></w:r>{result}<w:r><w:fldChar w:fldCharType="end"/></w:r>""";

    private static string Read(string body, string links = "", string notes = "", Func<string, string>? change = null)
    {
        DocxText text = DocxReader.Read(Docx(body, links, notes, change: change), 300_000, default);
        Assert.Null(text.Note);
        return MarkdownTests.Show(text.Blocks);
    }

    [Fact]
    public void Text_and_styles()
    {
        Assert.Equal("<p>one two <B>bold</B> and <I><B>both</B></I></p>".Replace("<I><B>both</B></I>", "<B><I>both</I></B>"),
            Read(P(Run("one") + Run(" t") + Run("wo ") + Run("bo", "<w:b/>") + Run("ld", """<w:b w:val="1"/>""") + Run(" and ", """<w:b w:val="0"/>""") + Run("both", "<w:b/><w:i/>"))));
        Assert.Equal("<p>10<Sup>-6</Sup>H<Sub>2</Sub>O <U>u</U> <S>s</S></p>",
            Read(P(Run("10") + Run("-6", """<w:vertAlign w:val="superscript"/>""") + Run("H") + Run("2", """<w:vertAlign w:val="subscript"/>""") + Run("O ") + Run("u", """<w:u w:val="single"/>""") + Run(" ") + Run("s", "<w:strike/>"))));
        // From styles, which a run can take back. Styles that are made from each other end nowhere.
        Assert.Equal("<p><B>strong</B></p><q><p><I>quoted</I> not</p></q><p>round</p>", Read(P(Run("strong", """<w:rStyle w:val="Fett"/>""")) + Styled("Zitat", Run("quoted") + Run(" not", """<w:i w:val="false"/>""")) + Styled("A", "round")));
        // What was deleted or is hidden does not show, what was inserted does. Empty paragraphs are only distance.
        Assert.Equal("<p>new\tand<br>next‑line</p>", Read(P($"<w:del>{Run("old")}</w:del><w:ins>{Run("new")}</w:ins>{Run("secret", "<w:vanish/>")}<w:r><w:tab/><w:t>and</w:t><w:br/><w:br w:type=\"page\"/><w:t>next</w:t><w:noBreakHyphen/><w:t>line</w:t></w:r>") + P("") + "<w:p/>"));
        Assert.Equal("<p>in a field</p>", Read($"<w:sdt><w:sdtPr/><w:sdtContent>{P($"<w:sdt><w:sdtContent>{Run("in a field")}</w:sdtContent></w:sdt>")}</w:sdtContent></w:sdt>"));
        Assert.Equal("<p>α≤☐✓é</p>", Read(P("""<w:r><w:sym w:font="Symbol" w:char="F061"/><w:sym w:font="Symbol" w:char="F0A3"/><w:sym w:font="Wingdings" w:char="F0A8"/></w:r><w:r><w:rPr><w:rFonts w:ascii="Wingdings"/></w:rPr><w:t>&#xF0FC;</w:t></w:r><w:r><w:sym w:font="Arial" w:char="00E9"/></w:r>""")));
    }

    [Fact]
    public void Headings()
    {
        Assert.Equal("<h1 >Paper</h><h1 >I First</h><h2 >I.1 In it</h><h2 >I.2 Next</h><h1 >II Second</h><h2 >II.1 In it</h><h2 >without a number</h><h3 >by itself</h><p>text</p>",
            Read(Styled("Titel", "Paper") + Styled("berschrift1", "First") + Styled("berschrift2", "In it") + Styled("berschrift2", "Next") + Styled("berschrift1", "") + Styled("berschrift1", "Second") + Styled("berschrift2", "In it")
                + Styled("Eigene", "without a number") + P("by itself", """<w:outlineLvl w:val="2"/>""") + P("text", """<w:pStyle w:val="berschrift1"/><w:numPr><w:numId w:val="0"/></w:numPr><w:outlineLvl w:val="9"/>""").Replace("<w:rPr></w:rPr>", """<w:rPr><w:b w:val="0"/></w:rPr>""")));
        // Without any styles, the names of a program that does not know them must not stop it.
        Assert.Equal("<p>plain</p>", MarkdownTests.Show(DocxReader.Read(Docx(Styled("Heading1", "plain"), change: t => t.Contains("<w:styles") ? "broken <" : t), 1000, default).Blocks));
    }

    [Fact]
    public void Lists()
    {
        Assert.Equal("<ol 1><li><p>one</p></li><li><p>two</p><ol 1><li a)><p>deep</p><ol 1><li (i)><p>deeper</p></li><li (ii)><p>more</p></li></></li><li b)><p>back</p></li></></li><li><p>three</p></li></><p>between</p><ol 4><li><p>four</p><ul><li><p>dot</p></li></></li></>",
            Read(Item(1, 0, "one") + Item(1, 0, "two") + Item(1, 1, "deep") + Item(1, 2, "deeper") + Item(1, 2, "more") + Item(1, 1, "back") + Item(1, 0, "three") + P("between") + Item(1, 0, "four") + Item(2, 1, "dot")));
        Assert.Equal("<ol 1><li><p>one</p></li></><ol 5><li><p>five</p></li><li><p>six</p></li></><ul><li><p>dot</p></li></><p>no list</p>", Read(Item(1, 0, "one") + Item(4, 0, "five") + Item(4, 0, "six") + Item(2, 0, "dot") + Item(99, 0, "no list")));
        // It begins deeper than it goes on.
        Assert.Equal("<ul><li><p>deep</p></li></><ul><li><p>flat</p></li></>", Read(Item(2, 1, "deep") + Item(2, 0, "flat")));
        // Only the labels that are not the plain number are kept, so the view has to count on by itself.
        Assert.Equal("<ol 1><li 01.><p>a</p></li><li 02.><p>a</p></li><li 03.><p>a</p></li><li 04.><p>a</p></li><li 05.><p>a</p></li><li 06.><p>a</p></li><li 07.><p>a</p></li><li 08.><p>a</p></li><li 09.><p>a</p></li><li><p>a</p></li></><ol 0><li><p>zero</p></li><li><p>one</p></li></>",
            Read(string.Concat(Enumerable.Repeat(Item(5, 0, "a"), 10)) + Item(6, 0, "zero") + Item(6, 0, "one"), change: WithMoreNumbering));
    }

    [Fact]
    public void The_parts_are_found_by_their_kind()
    {
        // Office 365 sometimes calls the main part document2.xml, and those beside it can have other names as well.
        static string Rename(string name) => name.Replace("document.xml", "document2.xml").Replace("styles.xml", "look.xml").Replace("footnotes.xml", "notes.xml");
        const string links = """<Relationship Id="s" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="look.xml"/><Relationship Id="f" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/footnotes" Target="notes.xml"/>""";
        DocxText text = DocxReader.Read(Docx(Styled("berschrift1", "Head") + P(Run("a") + """<w:r><w:footnoteReference w:id="5"/></w:r>"""), links, $"""<w:footnote w:id="5">{P("the note")}</w:footnote>""",
            change: t => t.Replace("word/document.xml", "word/document2.xml"), rename: Rename), 1000, default);
        Assert.Equal("<h1 >I Head</h><p>a[<Sup>1</Sup>](#note 1)</p><hr><p><Sup>1</Sup> the note</p>", MarkdownTests.Show(text.Blocks));
    }

    [Fact]
    public void Links_fields_and_places()
    {
        const string links = """<Relationship Id="r1" Target="https://example.org/a?b=1&amp;c" TargetMode="External"/><Relationship Id="r2" Target="other.docx" TargetMode="External"/>""";
        Assert.Equal("<p>[<B>w</B>eb](https://example.org/a?b=1&c) [file](other.docx#there) [place](#here)</p>",
            Read(P($"""<w:hyperlink r:id="r1">{Run("w", "<w:b/>")}{Run("eb", "<w:u/>")}</w:hyperlink>{Run(" ")}<w:hyperlink r:id="r2" w:anchor="there">{Run("file")}</w:hyperlink>{Run(" ")}<w:hyperlink w:anchor="here">{Run("place")}</w:hyperlink>"""), links));
        Assert.Equal("<p>page 7, [site](http://a.b/c), [there](#x) and [simple](http://d)</p>",
            Read(P(Run("page ") + Field(" PAGE ", Run("7")) + Run(", ") + Field(" HYPERLINK \"http://a.b/c\" \\o \"tip\" ", Run("site")) + Run(", ") + Field("HYPERLINK \\l \"x\"", Run("the") + Field("PAGEREF", Run("re"))) + Run(" and ") + $"""<w:fldSimple w:instr=" HYPERLINK &quot;http://d&quot; ">{Run("simple")}</w:fldSimple>""")));
        // The table of contents is one field over many paragraphs. Its lines stand close together.
        string contents = Styled("Verzeichnis1", """<w:r><w:fldChar w:fldCharType="begin"/></w:r><w:r><w:instrText>TOC</w:instrText></w:r><w:r><w:fldChar w:fldCharType="separate"/></w:r>""" + $"""<w:hyperlink w:anchor="_Toc1">{Run("One")}<w:r><w:tab/></w:r>{Run("1")}</w:hyperlink>""")
            + Styled("Verzeichnis2", Run("Two")) + P("""<w:r><w:fldChar w:fldCharType="end"/></w:r>""");
        IReadOnlyList<MdBlock> blocks = DocxReader.Read(Docx(contents + """<w:bookmarkStart w:id="1" w:name="between"/>""" + P("""<w:bookmarkStart w:id="2" w:name="_Toc1"/>""" + Run("Text")) + P("more")), 1000, default).Blocks;
        Assert.Equal("<p>[One\t1](#_Toc1)<br> Two</p><p>Text</p><p>more</p>", MarkdownTests.Show(blocks));
        Assert.Equal([0, 2, 0], blocks.Select(b => b.Anchors.Count));
        Assert.Equal(["between", "_Toc1"], blocks[1].Anchors);
    }

    [Fact]
    public void Tables()
    {
        string right = """<w:jc w:val="right"/>""";
        Assert.Equal("<table NR>Name|Size/a|1/b|22</table>", Read(Table("Bunt", Cell(P("Name")) + Cell(P("Size")), Cell(P("a")) + Cell(P("1", right)), Cell(P("b")) + Cell(P("22", right)))));
        // This style has no look for a first row, and one cell is different.
        Assert.Equal("<table NN>|/Name|Size/a|1</table>", Read(Table("Gitter", Cell(P("Name")) + Cell(P("Size")), Cell(P("a")) + Cell(P("1", right)))));
        Assert.Equal("<table NNN>||/wide{2}|{0}|c/a|b|c/short||</table>", Read(Table("Gitter", Cell(P("wide"), 2) + Cell(P("c")), Cell(P("a")) + Cell(P("b")) + Cell(P("c")), Cell(P("short")))));
        // A cell can hold everything, but shows lines.
        Assert.Equal("<table NN>|/first<br><B>I Head</B><br>1. one<br>a) deep<br>• dot|x  |  y<br>z</table>".Replace("<br>a) deep", "<br> a) deep"),
            Read(Table("Gitter", Cell(P("first") + Styled("berschrift1", "Head") + Item(1, 0, "one") + Item(1, 1, "deep") + Item(2, 0, "dot")) + Cell(Table("Gitter", Cell(P("x")) + Cell(P("y")), Cell(P("z")))))));
        // One cell is only a frame.
        Assert.Equal("<h1 >I Head</h><p>text</p>", Read(Table("Gitter", Cell(Styled("berschrift1", "Head") + P("text")))));
        Assert.Equal("", Read(Table("Gitter")));
    }

    [Fact]
    public void Pictures_boxes_and_notes()
    {
        const string links = """<Relationship Id="p1" Target="media/a.png"/><Relationship Id="p2" Target="/word/media/b.emf"/><Relationship Id="p3" Target="http://example.org/spy.png" TargetMode="External"/>""";
        Assert.Equal("<p>![Alt](word/media/a.png 100) ![](word/media/b.emf 96)</p><p>![Alt](http://example.org/spy.png 100)![Alt]( 100)</p>",
            Read(P(Picture("p1") + Run(" ") + """<w:r><w:object><v:shape style="position:absolute;width:72pt;height:9pt"><v:imagedata r:id="p2"/></v:shape></w:object></w:r>""") + P(Picture("p3") + Picture("none")), links));
        // The same box is there for newer and for older programs.
        string box = $"<w:txbxContent>{P("in the box")}</w:txbxContent>";
        Assert.Equal("<p>around</p><q><p>in the box</p></q><p>after</p>",
            Read(P($"""<w:r><mc:AlternateContent><mc:Choice Requires="wps"><w:drawing><wp:anchor><wps:wsp><wps:txbx>{box}</wps:txbx></wps:wsp></wp:anchor></w:drawing></mc:Choice><mc:Fallback><w:pict><v:textbox>{box}</v:textbox></w:pict></mc:Fallback></mc:AlternateContent></w:r>{Run("around")}""") + P("after")));
        string Note(int id) => $"""<w:r><w:footnoteReference w:id="{id}"/></w:r>""";
        Assert.Equal("<p>a[<Sup>1</Sup>](#note 1) b[<Sup>2</Sup>](#note 2)[<Sup>1</Sup>](#note 1)</p><hr><p><Sup>1</Sup> five<br>lines</p><p><Sup>2</Sup> </p>",
            Read(P(Run("a") + Note(5) + Run(" b") + Note(6) + Note(5)), notes: $"""<w:footnote w:id="0">{P("line")}</w:footnote><w:footnote w:id="5">{P("<w:r><w:footnoteRef/></w:r>" + Run(" five"))}{P("lines")}</w:footnote>"""));
    }

    [Fact]
    public void Formulas()
    {
        string T(string text) => $"<m:r><m:t>{text}</m:t></m:r>";
        Assert.Equal("<p>x=(a<Sup>2</Sup>+√(b+c))/2, ∑<Sub>i</Sub><Sup>n</Sup>[k|l]</p>",
            Read(P($"""<m:oMath>{T("x=")}<m:f><m:num><m:sSup><m:e>{T("a")}</m:e><m:sup>{T("2")}</m:sup></m:sSup>{T("+")}<m:rad><m:deg/><m:e>{T("b+c")}</m:e></m:rad></m:num><m:den>{T("2")}</m:den></m:f></m:oMath>{Run(", ")}<m:oMathPara><m:oMath><m:nary><m:naryPr><m:chr m:val="∑"/></m:naryPr><m:sub>{T("i")}</m:sub><m:sup>{T("n")}</m:sup><m:e><m:d><m:dPr><m:begChr m:val="["/><m:endChr m:val="]"/></m:dPr><m:e>{T("k")}</m:e><m:e>{T("l")}</m:e></m:d></m:e></m:nary></m:oMath></m:oMathPara>""")));
    }

    [Fact]
    public void The_strict_format_has_other_names() =>
        Assert.Equal("<h1 >I Head</h><ul><li><p>dot</p></li></>", Read(Styled("berschrift1", "Head") + Item(2, 0, "dot"), change: t => t.Replace("http://schemas.openxmlformats.org/wordprocessingml/2006/main", "http://purl.oclc.org/ooxml/wordprocessingml/main")));

    [Fact]
    public void Odd_and_damaged_files()
    {
        static string Problem(byte[] bytes) => Assert.Throws<InvalidDataException>(() => DocxReader.Read(new MemoryStream(bytes), 1000, default)).Message;
        Problem([]);
        Problem("no zip at all"u8.ToArray());
        Assert.Contains("password", Problem([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. new byte[1000]]));
        byte[] good = Docx(P("text")).ToArray();
        Problem(good[..(good.Length / 2)]);
        var other = new MemoryStream();
        using (var zip = new ZipArchive(other, ZipArchiveMode.Create, true)) zip.CreateEntry("a.txt");
        Assert.Contains("not a Word document", Problem(other.ToArray()));
        Assert.Contains("damaged", Problem(Docx("", change: t => t.Contains("<w:body>") ? "<w:document" : t).ToArray()));
        Assert.Contains("not a Word document", Problem(Docx("", change: t => t.Contains("<w:body>") ? "<other/>" : t).ToArray()));
        // Entities that grow without end are refused.
        Assert.Contains("damaged", Problem(Docx("", change: t => t.Contains("<w:body>") ? $"<!DOCTYPE d [<!ENTITY a \"aaaa\">]><w:document {Names}><w:body>{P("&a;")}</w:body></w:document>" : t).ToArray()));

        // What was read before the damage is shown.
        DocxText cut = DocxReader.Read(Docx(P("good") + "<w:p><w:r></w:p>"), 1000, default);
        Assert.StartsWith("<p>good</p><hr>", MarkdownTests.Show(cut.Blocks));
        Assert.Contains("damaged", cut.Note);

        // So deep that following it down would end the program.
        const int deep = 100_000;
        foreach (string name in new[] { "w:sdt", "w:ins" })
        {
            string open = $"<{name}>", close = $"</{name}>";
            Read(P("a") + string.Concat(Enumerable.Repeat(open, deep)) + string.Concat(Enumerable.Repeat(close, deep)));
            Read(P(Run("a") + string.Concat(Enumerable.Repeat(open, deep)) + string.Concat(Enumerable.Repeat(close, deep))));
        }
        Read(P($"<w:r><w:drawing>{string.Concat(Enumerable.Repeat("<a:g>", deep))}{string.Concat(Enumerable.Repeat("</a:g>", deep))}</w:drawing></w:r><m:oMath>{string.Concat(Enumerable.Repeat("<m:e>", deep))}{string.Concat(Enumerable.Repeat("</m:e>", deep))}</m:oMath>"));
    }

    [Fact]
    public void Of_a_very_long_document_only_the_beginning_is_read()
    {
        DocxText text = DocxReader.Read(Docx(string.Concat(Enumerable.Repeat(P("0123456789"), 1000))), 3000, default);
        Assert.InRange(text.Blocks.Count, 100, 105);
        Assert.Contains("Only the beginning", text.Note);
        // One table that is as long, and one paragraph that is packed small and becomes huge.
        text = DocxReader.Read(Docx(Table("Gitter", [.. Enumerable.Repeat(Cell(P("0123456789")) + Cell(P("x")), 1000)])), 3000, default);
        Assert.InRange(((MdTable)text.Blocks[0]).Rows.Count, 50, 70);
        text = DocxReader.Read(Docx(P("first") + P(new string('x', 60_000_000))), 3000, default);
        Assert.StartsWith("<p>first</p>", MarkdownTests.Show(text.Blocks));
        Assert.Contains("too large", text.Note);
        // Also within one paragraph: of many runs, of a single long one, and of a formula.
        foreach (string paragraph in new[] { P(string.Concat(Enumerable.Repeat(Run("0123456789"), 10_000))), P(new string('y', 100_000)), P($"<m:oMath>{string.Concat(Enumerable.Repeat("<m:r><m:t>0123456789</m:t></m:r>", 10_000))}</m:oMath>") })
        {
            text = DocxReader.Read(Docx(paragraph), 3000, default);
            Assert.InRange(MdInline.PlainText(((MdParagraph)text.Blocks[0]).Text).Length, 2900, 3000);
            Assert.Contains("Only the beginning", text.Note);
        }
        // Cells without any text and the numbers of notes take room as well.
        text = DocxReader.Read(Docx(Table("Gitter", [.. Enumerable.Repeat("<w:tc/><w:tc/>", 1000)])), 3000, default);
        Assert.InRange(((MdTable)text.Blocks[0]).Rows.Count, 60, 80);
        Assert.Contains("Only the beginning", text.Note);
        text = DocxReader.Read(Docx(P(string.Concat(Enumerable.Range(1, 10_000).Select(i => $"""<w:r><w:footnoteReference w:id="{i}"/></w:r>""")))), 3000, default);
        Assert.InRange(MarkdownTests.Show(text.Blocks).Split("#note").Length - 1, 1000, 1050);
        Assert.Contains("Only the beginning", text.Note);
        var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => DocxReader.Read(Docx(P("a")), 1000, cancel.Token));
    }

    // ---------------------------------------------------------------- drawings

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateEnhMetaFileW(nint device, string? file, in Int32Rect frame, string? text);
    [DllImport("gdi32.dll")] private static extern nint CloseEnhMetaFile(nint device);
    [DllImport("gdi32.dll")] private static extern bool DeleteEnhMetaFile(nint drawing);
    [DllImport("gdi32.dll")] private static extern int GetEnhMetaFileBits(nint drawing, int size, byte[]? bytes);
    [DllImport("gdi32.dll")] private static extern int GetWinMetaFileBits(nint drawing, int size, byte[]? bytes, int mode, nint device);
    [DllImport("gdi32.dll")] private static extern bool Rectangle(nint device, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint device, nint item);
    [DllImport("gdi32.dll")] private static extern nint GetStockObject(int index);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint device);

    /// <summary>Two inches wide and one high, with black in the upper left. The WMF once with the header that tells its size, and once without.</summary>
    internal static (byte[] Emf, byte[] Wmf, byte[] PlainWmf) Drawings()
    {
        nint device = CreateEnhMetaFileW(0, null, new Int32Rect(0, 0, 5080, 2540), null);
        SelectObject(device, GetStockObject(4)); // black
        Rectangle(device, 0, 0, 40, 40);
        nint drawing = CloseEnhMetaFile(device), screen = GetDC(0);
        byte[] emf = new byte[GetEnhMetaFileBits(drawing, 0, null)], wmf = new byte[GetWinMetaFileBits(drawing, 0, null, 8, screen)];
        GetEnhMetaFileBits(drawing, emf.Length, emf);
        GetWinMetaFileBits(drawing, wmf.Length, wmf, 8, screen);
        ReleaseDC(0, screen);
        DeleteEnhMetaFile(drawing);
        byte[] header = new byte[22];
        BitConverter.TryWriteBytes(header, 0x9AC6CDD7);
        BitConverter.TryWriteBytes(header.AsSpan(10), (short)2000);
        BitConverter.TryWriteBytes(header.AsSpan(12), (short)1000);
        BitConverter.TryWriteBytes(header.AsSpan(14), (short)1000);
        return (emf, [.. header, .. wmf], wmf);
    }

    [Fact]
    public void Old_drawings_are_drawn_on_white_paper()
    {
        var (emf, wmf, plain) = Drawings();
        foreach (byte[] bytes in new[] { emf, wmf })
        {
            BitmapSource bitmap = Metafile.Load(bytes, 1000)!;
            Assert.Equal((384, 192), (bitmap.PixelWidth, bitmap.PixelHeight));
            Assert.Equal((Colors.Black, Colors.White), (Pixel(bitmap, 5, 5), Pixel(bitmap, 380, 180)));
            Assert.Equal(100, Metafile.Load(bytes, 100)!.PixelWidth);
        }
        // Without a size, it keeps the shape that it gives itself, and not that of the screen.
        foreach (byte[] bytes in new[] { plain, BareWmf() })
        {
            BitmapSource bitmap = Metafile.Load(bytes, 1000)!;
            Assert.Equal(2.0, (double)bitmap.PixelWidth / bitmap.PixelHeight, 0.03);
            Assert.Equal((Colors.Black, Colors.White), (Pixel(bitmap, 2, 2), Pixel(bitmap, bitmap.PixelWidth - 3, bitmap.PixelHeight - 3)));
        }
        Assert.Null(Metafile.Load([], 1000));
        Assert.Null(Metafile.Load(new byte[200], 1000));
        for (int length = 1; length < emf.Length; length += 7) Metafile.Load(emf[..length], 1000);
        for (int length = 1; length < wmf.Length; length += 7) Metafile.Load(wmf[..length], 1000);
        var random = new Random(1);
        for (int i = 0; i < 300; i++)
        {
            byte[] damaged = [.. i % 2 == 0 ? emf : wmf];
            for (int n = 0; n < 4; n++) damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
            Metafile.Load(damaged, 300);
        }
    }

    /// <summary>A plain WMF drawing as other programs write it, without a copy of an EMF inside: 200 by 100 of its units, with black in the upper left.</summary>
    private static byte[] BareWmf()
    {
        short[] words =
        [
            1, 9, 0x0300, 44, 0, 1, 7, 0, 0, // the header: in memory, 44 words long, one object, no record longer than 7 words
            4, 0, 0x0103, 8,                  // its units can be stretched
            5, 0, 0x020B, 0, 0,               // where its window begins
            5, 0, 0x020C, 100, 200,           // how large it is, height first
            7, 0, 0x02FC, 0, 0, 0, 0,         // a black brush
            4, 0, 0x012D, 0,                  // which is taken
            7, 0, 0x041B, 20, 20, 0, 0,       // a square, bottom and right first
            3, 0, 0,                          // the end
        ];
        return [.. words.SelectMany(w => BitConverter.GetBytes(w))];
    }

    /// <summary>A white picture of this size.</summary>
    internal static byte[] Png(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4)));
        var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>As PNG files check their parts.</summary>
    internal static uint Crc(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320 : 0);
        }
        return ~crc;
    }

    internal static Color Pixel(BitmapSource bitmap, int x, int y)
    {
        byte[] pixel = new byte[4];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }
}

[Collection("ui")]
public sealed class DocxViewTests(UiThread ui)
{
    /// <summary>A black dot in the middle, and nothing around it.</summary>
    private static byte[] TransparentPng()
    {
        byte[] pixels = new byte[60 * 60 * 4];
        for (int y = 20; y < 40; y++) for (int x = 20; x < 40; x++) pixels[(y * 60 + x) * 4 + 3] = 255;
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(60, 60, 96, 96, PixelFormats.Bgra32, null, pixels, 240)));
        var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void Files(TempDirectory temp)
    {
        const string links = """<Relationship Id="p1" Target="media/a.png"/><Relationship Id="p2" Target="media/b.emf"/><Relationship Id="p3" Target="http://example.org/spy.png" TargetMode="External"/><Relationship Id="r1" Target="notes.md" TargetMode="External"/>""";
        string body = DocxTests.Styled("Titel", "A document") + DocxTests.P($"""{DocxTests.Run("See ")}<w:hyperlink w:anchor="end">{DocxTests.Run("the end")}</w:hyperlink>{DocxTests.Run(" or ")}<w:hyperlink r:id="r1">{DocxTests.Run("the notes")}</w:hyperlink>{DocxTests.Run(". 10")}{DocxTests.Run("-6", "<w:vertAlign w:val=\"superscript\"/>")}""")
            + DocxTests.Item(1, 0, "one") + DocxTests.Item(1, 1, "a letter in front of a text that is so long that it needs more than one line in this window, and the second line begins below the first word and not below the letter") + DocxTests.Item(1, 1, "short")
            + DocxTests.Table("Bunt", DocxTests.Cell(DocxTests.P("Head")) + DocxTests.Cell(DocxTests.P("wide"), 2), DocxTests.Cell(DocxTests.P("a")) + DocxTests.Cell(DocxTests.P("b")) + DocxTests.Cell(DocxTests.P("c")))
            + DocxTests.P(DocxTests.Picture("p1", 60) + DocxTests.Picture("p2", 192) + DocxTests.Picture("p3"))
            + string.Concat(Enumerable.Range(1, 60).Select(i => DocxTests.P($"Paragraph {i}"))) + DocxTests.P("""<w:bookmarkStart w:id="9" w:name="end"/>""" + DocxTests.Run("The needle at the end")) + string.Concat(Enumerable.Repeat(DocxTests.P("more"), 60));
        Directory.CreateDirectory(temp["left"]);
        File.WriteAllBytes(temp[@"left\text.docx"], DocxTests.Docx(body, links, more: [("word/media/a.png", TransparentPng()), ("word/media/b.emf", DocxTests.Drawings().Emf)]).ToArray());
        temp.File(@"left\notes.md", "# Notes");
        temp.File(@"left\broken.docx", "this is no document");
    }

    [Fact]
    public Task Word_documents_are_shown_formatted() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        var (window, view) = await MarkdownViewTests.OpenAsync(test, test.Temp[@"left\text.docx"], test.Temp[@"left\broken.docx"]);
        await Ui.Until(() => view.IsFormatted, "the document");
        FlowDocument document = view.Page.Document;
        Assert.Contains("Word document", view.Status);
        Assert.DoesNotContain("1: as text", view.Status);

        // The label is a part of the text, and the lines below begin behind it.
        Paragraph label = MarkdownViewTests.Elements<Paragraph>(document).First(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains("a) a letter"));
        Assert.True(label.TextIndent < 0 && label.Margin.Left == -label.TextIndent);
        Assert.Equal([1, 2, 1, 1, 1], MarkdownViewTests.Elements<TableCell>(document).Select(c => c.ColumnSpan));
        Assert.Contains(MarkdownViewTests.Elements<Span>(document), s => s.BaselineAlignment == BaselineAlignment.Superscript);

        List<Image> images = [.. MarkdownViewTests.Elements<InlineUIContainer>(document).Select(c => (Image)c.Child)];
        await Ui.Until(() => images.Take(2).All(i => i.Source is not null), "the pictures");
        Assert.Equal((60, 192), (images[0].Width, images[1].Width));
        // Black on white, also around a picture without a background, and not black on the dark window.
        window.UpdateLayout();
        var shot = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        shot.Render(view);
        Point dot = images[0].TransformToAncestor(view).Transform(default);
        Assert.Equal((Colors.White, Colors.Black), (DocxTests.Pixel(shot, (int)dot.X + 5, (int)dot.Y + 5), DocxTests.Pixel(shot, (int)dot.X + 30, (int)dot.Y + 30)));
        Assert.Equal(Colors.Black, ((SolidColorBrush)label.Foreground).Color);
        // The scroll bar needs something dark behind it.
        Assert.Equal((Colors.White, ((SolidColorBrush)view.FindResource("Ac.Window")).Color), (DocxTests.Pixel(shot, shot.PixelWidth - 16, 5), DocxTests.Pixel(shot, shot.PixelWidth - 2, 5)));
        // The one on the internet is not loaded.
        await Ui.Until(() => MarkdownViewTests.Elements<InlineUIContainer>(view.Page.Document).Count() == 2, "the end of loading");
        Assert.Contains("[Alt]", new TextRange(document.ContentStart, document.ContentEnd).Text);
        await Ui.Shot(window, "docx");

        // Other encodings mean nothing here.
        Ui.Key(view, Key.A);
        Assert.Same(document, view.Page.Document);
        List<Hyperlink> links = [.. MarkdownViewTests.Elements<Hyperlink>(document)];
        links[0].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        await Ui.Until(() => view.Page.Offset > 500, "the end");
        Assert.True(view.Page.Find("needle", false, false));
        Assert.Equal("needle", view.Page.Selection.Text);

        double before = view.Page.Offset;
        links[1].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
        await Ui.Until(() => view.Path.EndsWith("notes.md") && view.IsFormatted && view.Status.StartsWith("notes.md"), "the notes");
        Assert.Equal(Colors.White, ((SolidColorBrush)view.Page.Document.Foreground).Color); // Markdown stays dark
        Assert.Null(view.Page.Document.Background);
        Ui.Key(view, Key.Back);
        await Ui.Until(() => view.Path.EndsWith("text.docx") && Math.Abs(view.Page.Offset - before) < 5, "the same place");

        Ui.Key(view, Key.D3);
        await Ui.Until(() => !view.IsFormatted, "the bytes");
        Assert.Contains("Hex", view.Status);
        Ui.Key(view, Key.D6);
        await Ui.Until(() => view.IsFormatted, "the document again");

        // What is no document shows what it is.
        Ui.Key(view, Key.N);
        await Ui.Until(() => view.Path.EndsWith("broken.docx") && view.Status.StartsWith("broken.docx"), "the next file");
        Assert.False(view.IsFormatted);
        await Ui.Until(() => view.Status.Contains("19 bytes"), "its bytes");
        window.Close();
    });

    [Fact]
    public Task Numbers_and_pictures_keep_their_sizes() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            const string links = """<Relationship Id="p1" Target="media/a.png"/><Relationship Id="p2" Target="media/tall.png"/>""";
            string Beside(int width, string text) => DocxTests.Table("Gitter", DocxTests.Cell(DocxTests.P(DocxTests.Picture("p1", width))) + DocxTests.Cell(DocxTests.P(text)));
            string body = string.Concat(Enumerable.Range(1, 11).Select(i => DocxTests.Item(5, 0, $"item {i}"))) + DocxTests.P("between") + DocxTests.Item(6, 0, "zero") + DocxTests.Item(6, 0, "one")
                + Beside(300, "beside") + Beside(3000, "beside a very wide picture") + DocxTests.P(DocxTests.Picture("p2"));
            Directory.CreateDirectory(temp["left"]);
            File.WriteAllBytes(temp[@"left\sizes.docx"], DocxTests.Docx(body, links, more: [("word/media/a.png", TransparentPng()), ("word/media/tall.png", DocxTests.Png(400, 4000))], change: DocxTests.WithMoreNumbering).ToArray());
        });
        var (window, view) = await MarkdownViewTests.OpenAsync(test, test.Temp[@"left\sizes.docx"]);
        await Ui.Until(() => view.IsFormatted, "the document");
        FlowDocument document = view.Page.Document;

        // From 10 on, the number has no zero in front, and a list can begin with 0.
        List<string> lines = [.. MarkdownViewTests.Elements<Paragraph>(document).Select(p => new TextRange(p.ContentStart, p.ContentEnd).Text.TrimStart('\t'))]; // WPF puts a tab where the marker of a list would be
        Assert.Equal(["09.\u2002item 9", "10.\u2002item 10", "11.\u2002item 11"], lines.Where(l => l.EndsWith("item 9") || l.EndsWith("item 10") || l.EndsWith("item 11")));
        Assert.Equal(["0.\u2002zero", "1.\u2002one"], lines.Where(l => l.EndsWith("zero") || l.EndsWith("one")));

        List<Image> images = [.. MarkdownViewTests.Elements<InlineUIContainer>(document).Select(c => (Image)c.Child)];
        await Ui.Until(() => images.Count == 3 && images.All(i => i.Source is not null), "the pictures");
        window.UpdateLayout();
        // A picture in a table makes its column as wide as it is where there is room, and does not reach into the next one where there is not.
        List<Table> tables = [.. MarkdownViewTests.Elements<Table>(document)];
        Assert.True(tables[0].Columns[0].Width.Value >= 300, $"{tables[0].Columns[0].Width}");
        Assert.Equal(300, images[0].ActualWidth, 0.5);
        Assert.InRange(images[1].ActualWidth, 100, tables[1].Columns[0].Width.Value - 18);
        // A tall picture is as sharp as a wide one: it is reduced to its width.
        Assert.InRange(((BitmapSource)images[2].Source).PixelWidth, 200, 400);
        await Ui.Shot(window, "docx-sizes");
        window.Close();
    });

    [Fact]
    public Task Pictures_that_would_unpack_to_gigabytes_are_left_out() => ui.Run(() =>
    {
        using var temp = new TempDirectory();
        byte[] small = DocxTests.Png(60, 60), huge = [.. small];
        // The same, but it says that it has 40000 by 40000 pixels.
        BinaryPrimitives.WriteInt32BigEndian(huge.AsSpan(16), 40_000);
        BinaryPrimitives.WriteInt32BigEndian(huge.AsSpan(20), 40_000);
        BinaryPrimitives.WriteUInt32BigEndian(huge.AsSpan(29), DocxTests.Crc(huge.AsSpan(12, 17)));
        File.WriteAllBytes(temp["a.docx"], DocxTests.Docx(DocxTests.P("text"), more: [("word/media/small.png", small), ("word/media/huge.png", huge)]).ToArray());
        Assert.NotNull(MarkdownView.LoadFromDocx(temp["a.docx"], "word/media/small.png"));
        Assert.Null(MarkdownView.LoadFromDocx(temp["a.docx"], "word/media/huge.png"));
        Assert.Null(ViewerControl.Decode(new MemoryStream(small), null, mostPixels: 3599));
        Assert.NotNull(ViewerControl.Decode(new MemoryStream(small), null, mostPixels: 3600));
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_quick_view_shows_documents_and_lets_go_of_them() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        test.Main.Active.SelectName("text.docx");
        await test.Press("Ctrl+Q");
        await Ui.Until(() => test.Main.Right_.PreviewHost.Child is ViewerControl { IsFormatted: true }, "the preview");
        var preview = (ViewerControl)test.Main.Right_.PreviewHost.Child;
        await Ui.Until(() => MarkdownViewTests.Elements<InlineUIContainer>(preview.Page.Document).Count() == 2, "the pictures");
        File.Delete(test.Temp[@"left\text.docx"]);
        Assert.False(File.Exists(test.Temp[@"left\text.docx"]));
        await test.Press("Ctrl+Q");
    });
}
