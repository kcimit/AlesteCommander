using System.Diagnostics;
using System.IO;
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

namespace AlesteCommander.Tests;

public class MarkdownTests
{
    /// <summary>The structure in short, much like HTML.</summary>
    private static string Show(string text) => Show(MarkdownParser.Parse(text));

    internal static string Show(IReadOnlyList<MdBlock> blocks) => string.Concat(blocks.Select(Show));

    private static string Show(MdBlock block) => block switch
    {
        MdHeading h => $"<h{h.Level} {h.Anchor}>{Show(h.Text)}</h>",
        MdParagraph p => $"<p>{Show(p.Text)}</p>",
        MdCode c => $"<pre{(c.Language.Length > 0 ? " " + c.Language : "")}>{c.Text}</pre>",
        MdQuote q => $"<q>{string.Concat(q.Blocks.Select(Show))}</q>",
        MdList l => $"<{(l.Ordered ? "ol " + l.Start : "ul")}{(l.Loose ? " loose" : "")}>{string.Concat(l.Items.Select(i => $"<li{i.Done switch { true => " x", false => " o", null => "" }}{(i.Label is null ? "" : " " + i.Label)}>{string.Concat(i.Blocks.Select(Show))}</li>"))}</>",
        MdTable t => $"<table {string.Concat(t.Columns.Select(c => c.ToString()[0]))}>{string.Join("/", t.Rows.Prepend(t.Header).Select((row, r) => string.Join("|", row.Select((cell, c) => Show(cell) + (t.Spans?[r][c] is { } span and not 1 ? $"{{{span}}}" : "")))))}</table>",
        _ => "<hr>",
    };

    private static string Show(IReadOnlyList<MdInline> inlines) => string.Concat(inlines.Select(i => i switch
    {
        MdText t => t.Text,
        MdCodeSpan c => $"`{c.Text}`",
        MdStyled { Style: MdStyle.Superscript or MdStyle.Subscript } s => $"<{s.Style.ToString()[..3]}>{Show(s.Children)}</{s.Style.ToString()[..3]}>",
        MdStyled s => $"<{s.Style.ToString()[0]}>{Show(s.Children)}</{s.Style.ToString()[0]}>",
        MdLink l => $"[{Show(l.Children)}]({l.Target})",
        MdImage m => $"![{m.Alt}]({m.Source}{(m.Width is { } w ? " " + w : "")})",
        _ => "<br>",
    }));

    [Theory]
    [InlineData("plain text\nin two lines", "<p>plain text in two lines</p>")]
    [InlineData("one  \ntwo\\\nthree", "<p>one<br>two<br>three</p>")]
    [InlineData("a *b* **c** ***d*** ~~e~~ __f__ _g_", "<p>a <I>b</I> <B>c</B> <I><B>d</B></I> <S>e</S> <B>f</B> <I>g</I></p>")]
    [InlineData("some_file_name and 2 * 3 * 4 and ** or ~100", "<p>some_file_name and 2 * 3 * 4 and ** or ~100</p>")]
    [InlineData("**bold *and italic* text**", "<p><B>bold <I>and italic</I> text</B></p>")]
    [InlineData("**not closed and *closed*", "<p>**not closed and <I>closed</I></p>")]
    [InlineData(@"\*no\* \# C:\Temp\new", @"<p>*no* # C:\Temp\new</p>")]
    [InlineData("use `a *b* [c](d)` and `` x`y `` and `open", "<p>use `a *b* [c](d)` and `x`y` and `open</p>")]
    [InlineData("&lt;b&gt; &amp; &auml; &nothing; AT&T", "<p><b> & ä &nothing; AT&T</p>")]
    [InlineData("List<T> and Dictionary<string, int> and a < b", "<p>List<T> and Dictionary<string, int> and a < b</p>")]
    public void Text_and_styles(string text, string expected) => Assert.Equal(expected, Show(text));

    [Theory]
    [InlineData("[a *b*](c.md \"title\") [x](<a b.md>) [y](a_(b).md)", "<p>[a <I>b</I>](c.md) [x](a b.md) [y](a_(b).md)</p>")]
    [InlineData("[one][1], [Two][] and [two], not [three]\n\n[1]: http://a.b/c 'title'\n[TWO]: <d.md>", "<p>[one](http://a.b/c), [Two](d.md) and [two](d.md), not [three]</p>")]
    [InlineData("> see [a][x]\n>\n> [x]: b.md\n\n- [c][y]\n    - d\n\n      [y]: e.md", "<q><p>see [a](b.md)</p></q><ul><li><p>[c](e.md)</p><ul><li><p>d</p></li></></li></>")]
    [InlineData("```\n[x]: wrong.md\n```\n\n    [x]: wrong.md\n\n[a][x]\n[x]: shown.md\n\n[x]: right.md\n[x]: late.md", "<pre>[x]: wrong.md</pre><pre>[x]: wrong.md</pre><p>[a](right.md) [x](right.md): shown.md</p>")]
    [InlineData("[//]: # (note)\n# Title\n[a]: b.md\n[c]: d.md\n- [a]\n- [c]", "<h1 title>Title</h><ul><li><p>[a](b.md)</p></li><li><p>[c](d.md)</p></li></>")]
    [InlineData("[a]: b.md\n```\n# comment\n```\n# After [a]", "<pre># comment</pre><h1 after-a>After [a](b.md)</h>")]
    [InlineData("[a]: b.md\nx | y\n--|--\n1 | 2\n\n[c]: d.md\nTitle\n===\n[e]: f.md\n---", "<table NN>x|y/1|2</table><h1 title>Title</h><hr>")]
    [InlineData("see https://a.b/c_d?x=1. (http://a.b) or www.a.b, not http://", "<p>see [https://a.b/c_d?x=1](https://a.b/c_d?x=1). ([http://a.b](http://a.b)) or [www.a.b](http://www.a.b), not http://</p>")]
    [InlineData("<https://a.b> <me@a.b>", "<p>[https://a.b](https://a.b) [me@a.b](mailto:me@a.b)</p>")]
    [InlineData("[https://a.b](c)", "<p>[https://a.b](c)</p>")] // a link in a link is not possible
    [InlineData("![pic](a%20b.png) [![badge](https://x/y.svg)](z)", "<p>![pic](a%20b.png) [![badge](https://x/y.svg)](z)</p>")]
    [InlineData("[ ] [] [x]( and ![", "<p>[ ] [] [x]( and ![</p>")]
    public void Links_and_pictures(string text, string expected) => Assert.Equal(expected, Show(text));

    [Theory]
    [InlineData("# One\n## Two ##\n### C#\n#no\n####### no", "<h1 one>One</h><h2 two>Two</h><h3 c>C#</h><p>#no ####### no</p>")]
    [InlineData("Title\n===\nSub *title*\n---\ntext", "<h1 title>Title</h><h2 sub-title>Sub <I>title</I></h><p>text</p>")]
    [InlineData("## A `b` & c!\n## A b  c", "<h2 a-b--c>A `b` & c!</h><h2 a-b--c-1>A b  c</h>")]
    [InlineData("a\n\n---\n* * *\n___", "<p>a</p><hr><hr><hr>")]
    [InlineData("```cs title\nif (a)\n\n  b **c**\n```\nafter", "<pre cs>if (a)\n\n  b **c**</pre><p>after</p>")]
    [InlineData("~~~\n```\n~~~\n    four\n\n     five\n\nend", "<pre>```</pre><pre>four\n\n five</pre><p>end</p>")]
    [InlineData("```\nnever closed", "<pre>never closed</pre>")]
    [InlineData("> a\nb\n> - c\n\n> > d", "<q><p>a b</p><ul><li><p>c</p></li></></q><q><q><p>d</p></q></q>")]
    [InlineData("---\ntitle: x\n---\n# A", "<pre yaml>title: x</pre><h1 a>A</h>")]
    [InlineData("a\r\nb\r\rc", "<p>a b</p><p>c</p>")]
    [InlineData("", "")]
    public void Headings_code_and_quotes(string text, string expected) => Assert.Equal(expected, Show(text));

    [Theory]
    [InlineData("- a\n- b\n  c\n  - d\n    1. e\n- f", "<ul><li><p>a</p></li><li><p>b c</p><ul><li><p>d</p><ol 1><li><p>e</p></li></></li></></li><li><p>f</p></li></>")]
    [InlineData("3. a\n4. b\n\ntext", "<ol 3><li><p>a</p></li><li><p>b</p></li></><p>text</p>")]
    [InlineData("- a\n\n- b", "<ul loose><li><p>a</p></li><li><p>b</p></li></>")]
    [InlineData("- a\n\n  more\n\n      code", "<ul loose><li><p>a</p><p>more</p><pre>code</pre></li></>")]
    [InlineData("- [ ] a\n- [x] b\n* c", "<ul><li o><p>a</p></li><li x><p>b</p></li></><ul><li><p>c</p></li></>")]
    [InlineData("text\n- a\n\nin 2025\n2. is no list", "<p>text</p><ul><li><p>a</p></li></><p>in 2025 2. is no list</p>")]
    [InlineData("-\ta\n\n-", "<ul loose><li><p>a</p></li><li></li></>")]
    [InlineData("1. ```\n   code\n   ```\n2. b", "<ol 1><li><pre>code</pre></li><li><p>b</p></li></>")]
    public void Lists(string text, string expected) => Assert.Equal(expected, Show(text));

    [Theory]
    [InlineData("| A | B |\n|---|:-:|\n| 1 | *2* |\n| `x\\|y` |\n\nend", "<table NC>A|B/1|<I>2</I>/`x|y`|</table><p>end</p>")]
    [InlineData("text\nA | B\n:-- | --:\n1 | 2 | 3", "<p>text</p><table LR>A|B/1|2</table>")]
    [InlineData("A | B\n--- | --- | ---", "<p>A | B --- | --- | ---</p>")]
    [InlineData("| a\nb", "<p>| a b</p>")]
    public void Tables(string text, string expected) => Assert.Equal(expected, Show(text));

    [Theory]
    [InlineData("<p align=\"center\">\n  <img src=\"a.png\" width=\"120\" alt='A'>\n</p>\n\n<div></div>", "<p>![A](a.png 120)</p>")]
    [InlineData("<h1 align=\"center\">\n  Name\n</h1>\ntext", "<h1 name>Name</h><p>text</p>")]
    [InlineData("a<br>b <b>c</b> <a href=\"d\">e</a> <kbd>F5</kbd> H<sub>2</sub>O", "<p>a<br>b <B>c</B> [e](d) `F5` H2O</p>")]
    [InlineData("<!-- a\n\nb -->\ntext <!-- c --> end", "<p>text  end</p>")]
    [InlineData("<!-- never closed\n\ntext", "<p><!-- never closed</p><p>text</p>")]
    [InlineData("<details>\n<summary>More</summary>\n\nhidden\n</details>", "<p>More</p><p>hidden</p>")]
    [InlineData("<pre>a &lt; <b>b</b>\n  c</pre>", "<pre>a < b\n  c</pre>")]
    public void Common_html(string text, string expected) => Assert.Equal(expected, Show(text));

    /// <summary>Everything here would overflow the stack or take minutes if it were read carelessly.</summary>
    [Theory]
    [InlineData(">")]
    [InlineData("- ")]
    [InlineData("[")]
    [InlineData("[](")]
    [InlineData("![a](")]
    [InlineData("*a **b ")]
    [InlineData("*a_ ")]
    [InlineData("a* ")]
    [InlineData("`a``")]
    [InlineData("<b>")]
    [InlineData("<!--")]
    [InlineData("<!--\n")]
    [InlineData("<a href=")]
    [InlineData("&")]
    [InlineData("\\")]
    [InlineData("http://a)")]
    [InlineData("|")]
    [InlineData("|a\n")]
    [InlineData("a\n-\n")]
    [InlineData("<pre>\n")]
    public void Odd_files_are_read_quickly(string part)
    {
        string text = string.Concat(Enumerable.Repeat(part, 300_000 / part.Length));
        var watch = Stopwatch.StartNew();
        MarkdownParser.Parse(text);
        MarkdownParser.Parse(text + "\n" + new string(')', 1000) + new string(']', 1000) + "**" + string.Concat(Enumerable.Repeat("</b>", 1000)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"{watch.Elapsed}");
    }

    [Fact]
    public void Reading_can_be_cancelled() =>
        Assert.Throws<OperationCanceledException>(() => MarkdownParser.Parse("text", new CancellationToken(canceled: true)));

    [Theory]
    [InlineData("a.png", @"C:\docs\a.png")]
    [InlineData("./img/a%20b.png?raw=true", @"C:\docs\img\a b.png")]
    [InlineData("../a.md#part", @"C:\a.md")]
    [InlineData("file:///D:/a.png", @"D:\a.png")]
    [InlineData("#part", null)]
    [InlineData("https://a.b/c.png", null)]
    [InlineData("data:image/png;base64,AAAA", null)]
    [InlineData(@"\\server\share\a.png", null)] // Windows would sign in there
    [InlineData("//server/share/a.png", null)]
    [InlineData("file://server/share/a.png", null)]
    [InlineData(@"\%3F%3F\UNC\server\share\a.png", null)] // another spelling of the same
    [InlineData("file:///%2F%3F%3F/UNC/server/share/a.png", null)]
    public void Only_files_on_this_computer_are_opened(string target, string? expected) => Assert.Equal(expected, MarkdownView.LocalFile(target, @"C:\docs\readme.md"));

    [Fact]
    public void Files_beside_a_text_on_a_share_are_opened()
    {
        Assert.Equal(@"\\server\share\docs\a.png", MarkdownView.LocalFile("a.png", @"\\server\share\docs\readme.md"));
        Assert.Null(MarkdownView.LocalFile(@"\\other\share\a.png", @"\\server\share\docs\readme.md"));
    }

    [Fact]
    public void Columns_share_the_room()
    {
        Assert.Equal([100, 200], MarkdownView.Fit([100, 200], 1000));
        double[] widths = MarkdownView.Fit([100, 2000, 1000], 1000);
        Assert.Equal(100, widths[0]);
        Assert.Equal(1000, widths.Sum(), 3);
        Assert.True(widths[1] > widths[2]);
    }
}

[Collection("ui")]
public sealed class MarkdownViewTests(UiThread ui)
{
    private const string Sample = """
        # Aleste *Commander*

        A file manager with **two panels**, see [the web](https://example.com/a?b=c) and [the notes](docs/notes.md#second-part) or [below](#keys).

        ![A picture](docs/picture.png) and ![missing](docs/none.png) and ![badge](https://example.com/badge.svg)

        ## Lists

        - First with `code`
        - Second
          1. inner one
          2. inner two
             - [x] done
             - [ ] open

        > A quote with some text that is a little longer than the others.
        >
        > ```powershell
        > dotnet build -c Release
        > ```

        ## Keys

        | Key | What it does | Count |
        | --- | :-- | --: |
        | F3 | Shows a file, and this text is long enough that it has to be wrapped somewhere in the middle, whatever the width of the window is, so that the columns must share the room | 1 |
        | Ctrl+B | Flat view | 1234 |

        ---

        The needle is **in** here, and another Needle.
        """;

    internal static async Task<(ViewerWindow Window, ViewerControl View)> OpenAsync(TestWindow test, params string[] files)
    {
        var window = new ViewerWindow(test.Main, files, 0) { Left = -20000, Top = 0, Height = 420, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
        window.Show();
        ViewerControl view = Ui.All<ViewerControl>(window).Single();
        await Ui.Until(() => view.Status.Length > 0, "the text");
        return (window, view);
    }

    internal static IEnumerable<T> Elements<T>(FlowDocument document) where T : class
    {
        for (TextPointer? p = document.ContentStart; p is not null; p = p.GetNextContextPosition(LogicalDirection.Forward))
            if (p.GetPointerContext(LogicalDirection.Forward) is TextPointerContext.ElementStart or TextPointerContext.EmbeddedElement && p.GetAdjacentElement(LogicalDirection.Forward) is T element) yield return element;
    }

    private static void Files(TempDirectory temp)
    {
        temp.File(@"left\readme.md", Sample);
        temp.File(@"left\other.txt", "plain");
        temp.File(@"left\docs\notes.md", "# Notes\n" + string.Concat(Enumerable.Repeat("text\n\n", 200)) + "## Second part\n" + string.Concat(Enumerable.Repeat("more\n\n", 200)));
        var encoder = new PngBitmapEncoder();
        byte[] pixels = new byte[300 * 80 * 4];
        for (int i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 1], pixels[i + 2]) = ((byte)(i / 1200 * 3), 120, 200);
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(300, 80, 96, 96, PixelFormats.Bgr32, null, pixels, 1200)));
        using FileStream stream = File.Create(temp[@"left\docs\picture.png"]);
        encoder.Save(stream);
    }

    [Fact]
    public Task Markdown_is_shown_formatted() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        test.Main.Left_.SelectName("readme.md");
        await Ui.Post(() => _ = test.Main.RunCommandAsync("cm_View"));
        ViewerWindow window = await Ui.Window<ViewerWindow>();
        ViewerControl view = Ui.All<ViewerControl>(window).Single();
        await Ui.Until(() => view.IsFormatted, "the formatted text");
        FlowDocument document = view.Page.Document;
        Assert.Equal(3, Elements<Paragraph>(document).Count(p => p.FontSize > 18));
        Assert.Equal(["Aleste Commander", "Lists", "Keys"], Elements<Paragraph>(document).Where(p => p.FontSize > 18).Select(p => new TextRange(p.ContentStart, p.ContentEnd).Text));
        await Ui.Until(() => Elements<Image>(document).SingleOrDefault()?.Source is not null, "the picture, and only that one");
        string text = new TextRange(document.ContentStart, document.ContentEnd).Text;
        Assert.Contains("[missing]", text);
        Assert.Contains("[badge]", text);
        Assert.StartsWith("readme.md    ", view.Status);
        Assert.EndsWith("1: as text", view.Status);
        await Ui.Shot(window, "markdown");
        view.Page.ScrollToEdge(true);
        await Ui.Shot(window, "markdown-end");
        Assert.Contains("100 %", view.Status);

        // The characters of the file, and back.
        Ui.Key(view, Key.D1);
        await Ui.Until(() => !view.IsFormatted && view.Status.Contains("Text"), "the plain text");
        Ui.Key(view, Key.D6);
        await Ui.Until(() => view.IsFormatted, "the formatted text again");
        window.Close();
    });

    [Fact]
    public Task Links_lead_to_files_and_back() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        string readme = test.Temp[@"left\readme.md"];
        var (window, view) = await OpenAsync(test, readme, test.Temp[@"left\other.txt"]);
        var opened = new List<string>();
        view.OpenAddress = opened.Add;
        Hyperlink[] links = Elements<Hyperlink>(view.Page.Document).ToArray();
        Assert.Equal(3, links.Length);
        links[0].DoClick();
        await Ui.Until(() => opened.Count == 1, "the address");
        Assert.Equal("https://example.com/a?b=c", opened[0]);
        Assert.Equal(readme, view.Path);

        view.Page.GoTo(40);
        await Ui.Until(() => view.Page.Offset == 40, "scrolling");
        links[1].DoClick();
        await Ui.Until(() => view.Path.EndsWith("notes.md") && view.Page.Offset > 1000, "the second part of the notes");
        Assert.StartsWith("notes.md – Viewer  [Backspace", window.Title);
        Paragraph heading = Elements<Paragraph>(view.Page.Document).Single(p => p.FontSize is > 20 and < 25);
        Assert.InRange(heading.ContentStart.GetCharacterRect(LogicalDirection.Forward).Top, 0, 60); // at the top of the window

        Ui.Key(view, Key.Back);
        await Ui.Until(() => view.Path == readme && view.Page.Offset == 40, "the place of the link");
        Assert.Equal("readme.md – Viewer  [1/2]", window.Title);
        Ui.Key(view, Key.Back);
        Assert.Equal(readme, view.Path);

        // Programs are shown like any other file, and never started.
        File.WriteAllText(readme, "[run](tool.cmd) [gone](nothing.md)");
        File.WriteAllText(test.Temp[@"left\tool.cmd"], "echo started> started.txt");
        Ui.Key(view, Key.F2);
        await Ui.Until(() => Elements<Hyperlink>(view.Page.Document).Count() == 2, "the changed text");
        links = Elements<Hyperlink>(view.Page.Document).ToArray();
        links[1].DoClick();
        await Ui.Until(() => view.Status.StartsWith("Not found: ") && view.Status.EndsWith("nothing.md"), "the message");
        links[0].DoClick();
        await Ui.Until(() => view.Path.EndsWith("tool.cmd") && !view.IsFormatted, "the program as text");
        Assert.Single(opened);

        Ui.Key(view, Key.N);
        await Ui.Until(() => view.Path.EndsWith("other.txt"), "the next file");
        window.Close();
    });

    [Fact]
    public Task Formatted_text_can_be_searched() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        var (window, view) = await OpenAsync(test, test.Temp[@"left\readme.md"]);
        MarkdownView page = view.Page;
        Assert.True(page.Find("needle is in here", false, false)); // across the bold word
        Assert.Equal("needle is in here", page.Selection.Text);
        await Ui.Until(() => page.Offset > 0, "scrolling");
        Assert.True(page.Find("needle", false, false));
        Assert.Equal("needle", page.Selection.Text); // still the same place, with fewer letters
        Assert.True(page.Find("needle", false, false));
        Assert.Equal("Needle", page.Selection.Text);
        Assert.False(page.Find("needle", false, false));
        Assert.True(page.Find("needle", false, false, fromEdge: true));
        Assert.Equal("needle", page.Selection.Text);
        Assert.True(page.Find("needle", false, true, fromEdge: true));
        Assert.Equal("Needle", page.Selection.Text);
        Assert.True(page.Find("needle", true, true));
        Assert.Equal("needle", page.Selection.Text);
        Assert.False(page.Find("needle", false, true));
        // More letters: the place that is selected may still be the right one. Fewer, too.
        Assert.True(page.Find("needle is", false, false));
        Assert.Equal("needle is", page.Selection.Text);
        Assert.True(page.Find("needle", false, false));
        Assert.Equal("needle", page.Selection.Text);
        Assert.True(page.Find("needle is", false, true));
        Assert.Equal("needle is", page.Selection.Text);
        Assert.False(page.Find("no such text", false, false));
        Assert.True(page.Find("Commander", true, true));
        foreach (double zoom in new double[] { 100, 250, 60 })
        {
            page.Zoom = zoom;
            foreach (string word in new[] { "Needle", "Commander", "inner two", "Needle", "two panels" })
            {
                Assert.True(page.Find(word, true, false, fromEdge: true));
                page.UpdateLayout();
                ScrollContentPresenter shown = Ui.All<ScrollContentPresenter>(page).First();
                Rect place = page.Selection.Start.GetCharacterRect(LogicalDirection.Forward);
                Assert.InRange(place.Top, 0, shown.ActualHeight - place.Height);
            }
            await Ui.Shot(window, $"markdown-zoom-{zoom}");
        }
        Ui.Key(view, Key.A, repeated: false);
        await Ui.Until(() => view.Status.Contains("ANSI"), "the other encoding");
        window.Close();
    });

    [Fact]
    public Task The_search_begins_where_the_text_is_read() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
            temp.File(@"left\long.md", "| a | b |\n|---|---|\n| needle | needle |\n\n" + string.Concat(Enumerable.Range(1, 200).Select(i => $"{i}: a needle, **needle{i}**\n\n"))));
        var (window, view) = await OpenAsync(test, test.Temp[@"left\long.md"]);
        MarkdownView page = view.Page;
        page.GoTo(3000);
        await Ui.Until(() => page.Offset == 3000, "scrolling");
        Assert.True(page.Find("needle", false, false));
        int Number() => int.Parse(new TextRange(page.Selection.Start.Paragraph!.ContentStart, page.Selection.Start).Text.Split(':')[0]);
        int first = Number();
        Assert.InRange(first, 50, 150);
        Assert.Equal(3000, page.Offset, 40.0); // the first one in the window, so it hardly moves
        Assert.True(page.Selection.Start.GetCharacterRect(LogicalDirection.Forward).Bottom > 0);
        Assert.True(page.Find($"needle{first}", false, false));
        Assert.Equal($"needle{first}", page.Selection.Text);

        // Backward, the ones above the window.
        page.GoTo(3000);
        page.Selection.Select(page.Document.ContentStart, page.Document.ContentStart);
        await Ui.Until(() => page.Offset == 3000, "scrolling back");
        Assert.True(page.Find("needle", false, true));
        Assert.InRange(Number(), first - 1, first);
        page.ScrollToEdge(true);
        page.Selection.Select(page.Document.ContentStart, page.Document.ContentStart);
        page.UpdateLayout();
        Assert.False(page.Find("11: a needle", false, false));
        window.Close();
    });

    [Fact]
    public Task A_double_click_follows_a_link_once() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        string readme = test.Temp[@"left\readme.md"];
        var (window, view) = await OpenAsync(test, readme, test.Temp[@"left\other.txt"]);
        Hyperlink link = Elements<Hyperlink>(view.Page.Document).ElementAt(1);
        link.DoClick();
        link.DoClick();
        await Ui.Until(() => view.Path.EndsWith("notes.md"), "the notes");
        link.DoClick(); // still the old link, but the path is the new one already
        await Ui.Until(() => view.Page.Offset > 1000, "the second part of the notes");
        Ui.Key(view, Key.Back);
        await Ui.Until(() => view.Path == readme && Elements<Hyperlink>(view.Page.Document).Count() == 3, "the way back");
        Assert.False(view.GoBack());

        // Another file was opened before the link was followed.
        Elements<Hyperlink>(view.Page.Document).ElementAt(1).DoClick();
        Ui.Key(view, Key.N);
        await Task.Delay(300);
        Assert.EndsWith("other.txt", view.Path);
        Assert.False(view.GoBack());
        window.Close();
    });

    [Fact]
    public Task Large_and_unreadable_files() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            temp.File(@"left\large.md", string.Concat(Enumerable.Repeat(Sample + "\n\n", 250)));
            temp.File(@"left\huge.md", "# x\n" + new string('x', 1 << 20));
            temp.File(@"left\docs\none.png", "no picture");
        });
        var watch = Stopwatch.StartNew();
        var (window, view) = await OpenAsync(test, test.Temp[@"left\large.md"]);
        Assert.True(view.IsFormatted);
        // Neither the pictures nor the ones that are none may take a layout each.
        await Ui.Until(() => Elements<Image>(view.Page.Document).Count() == 250 && Elements<Image>(view.Page.Document).All(i => i.Source is not null), "all pictures", 20000);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"{watch.Elapsed}");
        window.Close();

        (window, view) = await OpenAsync(test, test.Temp[@"left\huge.md"]);
        Assert.False(view.IsFormatted);
        Assert.Contains("too large to be formatted", view.Status);
        window.Close();

        using (new FileStream(test.Temp[@"left\readme.md"], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (window, view) = await OpenAsync(test, test.Temp[@"left\readme.md"]);
            Assert.False(view.IsFormatted);
            Assert.Contains("readme.md", view.Status);
            window.Close();
        }
    });

    [Theory]
    [InlineData("<img src='docs/picture.png' width='1e999'> <img src='docs/picture.png' width='99999999'> <img src='docs/picture.png' width='0.001'>")]
    [InlineData("a\0b \u0001 \ud800 \ufffe `\0` [\0](\0) ![\0](\0.png) &#0; &#xD800;\n\n```\n\0\u001b\n```")]
    [InlineData("[a](http://) [b](http://[) [c](%zz) [d](C:) [e](::) [f](docs/picture.png) ![g](con.png) [h](<>)")]
    [InlineData("999999999. a\n\n0. b\n\n|\n|-|\n\n| | |\n|-|-|\n| |")]
    [InlineData("[![x](docs/picture.png) https://a.b <https://a.b> <a href='c'>d</a> [e](f)](g)")]
    [InlineData("- [ ]  \n- [x] ```\n  a\n- [ ] - [ ] b\n- [ ] # c")]
    public Task Odd_texts_are_shown(string text) => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp => { Files(temp); temp.File(@"left\odd.md", text); });
        string path = test.Temp[@"left\odd.md"];
        var (window, view) = await OpenAsync(test, path);
        Assert.True(view.IsFormatted);
        view.UpdateLayout();
        await Ui.Until(() => Elements<Image>(view.Page.Document).All(i => i.Source is not null), "the pictures");
        view.UpdateLayout();
        view.OpenAddress = _ => { };
        for (int i = 0; i < Elements<Hyperlink>(view.Page.Document).Count(); i++)
        {
            Elements<Hyperlink>(view.Page.Document).ElementAt(i).DoClick();
            await Task.Delay(30);
            if (view.Path == path) continue;
            Ui.Key(view, Key.Back);
            await Ui.Until(() => view.Path == path && view.IsFormatted, "the way back");
        }
        window.Close();
    });

    private static (TextBox Field, Func<string> Note) FindBar(ViewerControl view)
    {
        TextBox field = Ui.All<TextBox>(view).Single();
        return (field, () => Ui.All<TextBlock>((DependencyObject)VisualTreeHelper.GetParent(field)).Last().Text);
    }

    private static Button Tool(ViewerControl view, string hint) => Ui.All<Button>(view).Single(b => b.ToolTip is string s && s.StartsWith(hint));
    private static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    [Fact]
    public Task Text_can_be_searched_in_a_visible_bar() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Files(temp);
            temp.File(@"left\long.txt", string.Concat(Enumerable.Range(0, 2000).Select(i => $"line {i}\r\n")) + "Ends here, end");
        });
        var (window, view) = await OpenAsync(test, test.Temp[@"left\long.txt"], test.Temp[@"left\readme.md"], test.Temp[@"left\docs\picture.png"]);
        ByteView bytes = Ui.All<ByteView>(view).Single();
        Assert.False(Ui.All<TextBox>(view).Single().IsVisible);
        Ui.Key(view, Key.F7);
        var (field, note) = FindBar(view);
        Assert.True(field.IsVisible);
        field.Text = "END";
        Ui.Key(field, Key.Enter);
        await Ui.Until(() => bytes.SelectedText() == "End", "the first place");
        Assert.True(bytes.Top > 1900);
        await Ui.Shot(window, "find");
        Ui.Key(field, Key.F3);
        await Ui.Until(() => bytes.SelectedText() == "end", "the second place");
        Assert.Equal("", note());
        Press(Tool(view, "Next"));
        await Ui.Until(() => note() == "Continued from the beginning", "the way around");
        Assert.Equal("End", bytes.SelectedText());
        Press(Tool(view, "Previous"));
        await Ui.Until(() => note() == "Continued from the end", "the way around backward");
        Assert.Equal("end", bytes.SelectedText());
        Ui.All<CheckBox>(view).Single().IsChecked = true;
        Ui.Key(field, Key.Enter);
        await Ui.Until(() => note() == "Not found", "the message");
        field.Text = "line 5";
        Assert.Equal("", note());

        // Letters go into the field and are no commands, such as N for the next file. Esc closes only the bar.
        Ui.Key(field, Key.N);
        Ui.Key(field, Key.D3);
        Assert.EndsWith("long.txt", view.Path);
        Ui.Key(field, Key.Escape);
        Assert.False(field.IsVisible);
        Assert.True(window.IsVisible);

        // It stays for the next file, which is formatted here, and has no use for a picture.
        Press(Tool(view, "Find"));
        field.Text = "Needle";
        Ui.Key(view, Key.N);
        await Ui.Until(() => view.IsFormatted, "the formatted text");
        Assert.True(field.IsVisible);
        Ui.Key(field, Key.Enter);
        Assert.Equal("Needle", view.Page.Selection.Text);
        await Ui.Shot(window, "find-markdown");
        Ui.Key(view, Key.N);
        await Ui.Until(() => view.IsImage, "the picture");
        Assert.False(field.IsVisible);
        Ui.Key(view, Key.F7);
        Assert.False(field.IsVisible);
        window.Close();
    });

    [Fact]
    public Task Quick_view_formats_and_searches_too() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(Files);
        test.Main.Active.SelectName("readme.md");
        await test.Press("Ctrl+Q");
        await Ui.Until(() => test.Main.Right_.PreviewHost.Child is ViewerControl { IsFormatted: true }, "the preview");
        await Ui.Shot(test.Main, "markdown-quickview");
        var preview = (ViewerControl)test.Main.Right_.PreviewHost.Child;
        Assert.DoesNotContain("1: as text", preview.Status); // the keys belong to the panels
        Press(Tool(preview, "Find"));
        var (field, note) = FindBar(preview);
        field.Text = "needle";
        Ui.Key(field, Key.Enter);
        Assert.Equal("needle", preview.Page.Selection.Text);
        Ui.Key(field, Key.F7); // makes no directory
        Assert.DoesNotContain(Application.Current.Windows.OfType<InputDialog>(), _ => true);
        Ui.Key(field, Key.Escape);
        Assert.False(field.IsVisible);
        Assert.NotNull(test.Main.Right_.PreviewHost.Child);
        test.Main.Active.SelectName("other.txt");
        await Ui.Until(() => test.Main.Right_.PreviewHost.Child is ViewerControl { IsFormatted: false } view && view.Path.EndsWith("other.txt"), "the text file");
        await test.Press("Ctrl+Q");
    });

    [Fact]
    public Task A_search_ends_with_its_file() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            using (FileStream large = File.Create(temp[@"left\large.txt"])) large.SetLength(600L << 20);
            temp.File(@"left\next.txt", string.Concat(Enumerable.Repeat("line\r\n", 500)) + "needle");
        });
        var (window, view) = await OpenAsync(test, test.Temp[@"left\large.txt"], test.Temp[@"left\next.txt"]);
        ByteView bytes = Ui.All<ByteView>(view).Single();
        Ui.Key(view, Key.F7);
        var (field, note) = FindBar(view);
        field.Text = "needle";
        Ui.Key(field, Key.Enter);
        await Task.Delay(50);
        Ui.Key(view, Key.N);
        Assert.EndsWith("next.txt", view.Path);
        await Ui.Until(() => Mouse.OverrideCursor is null, "the end of the search");
        Assert.Equal((false, 0, ""), (bytes.HasSelection, bytes.Top, note()));
        Ui.Key(field, Key.Enter);
        await Ui.Until(() => bytes.SelectedText() == "needle", "the search in this file");
        window.Close();
    });
}
