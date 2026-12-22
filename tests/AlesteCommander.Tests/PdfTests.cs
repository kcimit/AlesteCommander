using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlesteCommander.Controls;
using AlesteCommander.Dialogs;
using AlesteCommander.Native;

namespace AlesteCommander.Tests;

[Collection("ui")]
public sealed class PdfTests(UiThread ui)
{
    /// <summary>One page, 100 × 100 points, with the password "test".</summary>
    private const string Locked = """
        JVBERi0xLjMKJeLjz9MKMSAwIG9iago8PAovUHJvZHVjZXIgPGVhNjJiMzc3MzA+Cj4+CmVuZG9iagoyIDAgb2JqCjw8Ci9UeXBlIC9QYWdlcwovQ291bnQgMQovS2lkcyBbIDQgMCBSIF0KPj4KZW5kb2JqCjMgMCBvYmoKPDwKL1R5cGUgL0NhdGFs
        b2cKL1BhZ2VzIDIgMCBSCj4+CmVuZG9iago0IDAgb2JqCjw8Ci9UeXBlIC9QYWdlCi9SZXNvdXJjZXMgPDwKPj4KL01lZGlhQm94IFsgMC4wIDAuMCAxMDAgMTAwIF0KL1BhcmVudCAyIDAgUgo+PgplbmRvYmoKNSAwIG9iago8PAovViAxCi9SIDIK
        L0xlbmd0aCA0MAovUCA0Mjk0OTY3MjkyCi9GaWx0ZXIgL1N0YW5kYXJkCi9PIDxjMjVkMTBmMzUwODhmMDY4OTM2ZmQwOTQ5NGIyY2E5YWFlNThhNDJlMWUzNzAyM2Y5NzA1MzcwNTg1ZjdhYTVjPgovVSA8NDExNjQyY2I4NmU0M2U5ZjQ4MTQzNmM4
        OTFiMzkzNTkzMWI0ZmQ1MmIxY2QyYzU4Mjg3ZmE2NTU3YmFhNWE1ND4KPj4KZW5kb2JqCnhyZWYKMCA2CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDAxNSAwMDAwMCBuIAowMDAwMDAwMDU5IDAwMDAwIG4gCjAwMDAwMDAxMTggMDAwMDAgbiAK
        MDAwMDAwMDE2NyAwMDAwMCBuIAowMDAwMDAwMjYxIDAwMDAwIG4gCnRyYWlsZXIKPDwKL1NpemUgNgovUm9vdCAzIDAgUgovSW5mbyAxIDAgUgovSUQgWyA8MzAzOTM1MzMzMTY2NjMzODYxMzczMDMxNjMzNzMwNjIzNzYzMzczMjMzMzAzMDM2Mzgz
        NTM2MzIzNjM4NjQ2Mz4gPDMwMzkzNTMzMzE2NjYzMzg2MTM3MzAzMTYzMzczMDYyMzc2MzM3MzIzMzMwMzAzNjM4MzUzNjMyMzYzODY0NjM+IF0KL0VuY3J5cHQgNSAwIFIKPj4Kc3RhcnR4cmVmCjQ3NQolJUVPRgo=
        """;

    /// <summary>A PDF file with pages of these sizes in points. Each is red on top and blue below, and tells its number.</summary>
    private static byte[] Pdf(params (int Width, int Height)[] pages)
    {
        var text = new StringBuilder("%PDF-1.4\n");
        var places = new List<int>();
        Add($"<< /Type /Catalog /Pages 2 0 R >>");
        Add($"<< /Type /Pages /Count {pages.Length} /Kids [{string.Join(" ", pages.Select((_, i) => $"{4 + 2 * i} 0 R"))}] >>");
        Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        for (int i = 0; i < pages.Length; i++)
        {
            var (width, height) = pages[i];
            string content = string.Create(CultureInfo.InvariantCulture, $"1 0 0 rg 0 {height / 2.0} {width} {height / 2.0} re f 0 0 1 rg 0 0 {width} {height / 2.0} re f 1 1 1 rg BT /F1 40 Tf 30 {height - 60} Td (Page {i + 1}) Tj ET");
            Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + 2 * i} 0 R >>");
            Add($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
        }
        int table = text.Length;
        text.Append($"xref\n0 {places.Count + 1}\n0000000000 65535 f \n");
        foreach (int place in places) text.Append($"{place:0000000000} 00000 n \n");
        text.Append($"trailer\n<< /Size {places.Count + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(text.ToString());

        void Add(string item)
        {
            places.Add(text.Length);
            text.Append($"{places.Count} 0 obj\n{item}\nendobj\n");
        }
    }

    private static byte[] A4(int pages) => Pdf([.. Enumerable.Repeat((595, 842), pages)]);

    [Fact]
    public void Windows_draws_the_pages()
    {
        using var temp = new TempDirectory();
        // The path is longer than Windows usually takes.
        string path = Path.Combine(temp.Dir(string.Join('\\', Enumerable.Repeat(new string('d', 60), 5))), "a.pdf");
        File.WriteAllBytes(path, Pdf((300, 600), (720, 72)));
        using (var file = new PdfFile(path))
        {
            Assert.Equal(2, file.PageCount);
            Assert.Equal((400, 800), file.PageSize(0));
            Assert.Equal((960, 96), file.PageSize(1));
            // What Windows refuses becomes the error that the viewer shows.
            Assert.Throws<IOException>(() => file.PageSize(2));
            BitmapSource page = file.Draw(0, 150, 300, default);
            Assert.Equal((150, 300), (page.PixelWidth, page.PixelHeight));
            Assert.Equal((Colors.Red, Colors.Blue), (DocxTests.Pixel(page, 140, 10), DocxTests.Pixel(page, 140, 290)));
            // Only a part, from just above the middle to just below it.
            BitmapSource part = file.Draw(0, 200, 100, default, new Rect(0, 350, 200, 100));
            Assert.Equal((200, 100), (part.PixelWidth, part.PixelHeight));
            Assert.Equal((Colors.Red, Colors.Blue), (DocxTests.Pixel(part, 100, 49), DocxTests.Pixel(part, 100, 50)));
            // Every size is met exactly, although Windows works with the scale of the screen, and the edges stay sharp.
            foreach (int size in new[] { 1, 2, 3, 100, 101, 202, 333, 1000 })
            {
                BitmapSource exact = file.Draw(0, size, size * 2, default);
                Assert.Equal((size, size * 2), (exact.PixelWidth, exact.PixelHeight));
                if (size > 3) Assert.Equal((size, Colors.Red, Colors.Blue, Colors.Blue), (size, DocxTests.Pixel(exact, 0, size - 1), DocxTests.Pixel(exact, 0, size), DocxTests.Pixel(exact, size - 1, size * 2 - 1)));
            }

            var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => file.Draw(0, 3000, 6000, cancel.Token));
            Assert.Equal(150, file.Draw(0, 150, 300, default).PixelWidth);
            // Others can still delete it.
            File.Delete(path);
            file.Dispose();
            Assert.Throws<IOException>(() => file.Draw(0, 10, 10, default));
            Assert.Throws<IOException>(() => file.PageSize(0));
        }
    }

    [Fact]
    public void What_cannot_be_shown_says_why()
    {
        using var temp = new TempDirectory();
        string Problem(string name, byte[] bytes)
        {
            File.WriteAllBytes(temp[name], bytes);
            string message = Assert.Throws<IOException>(() => PdfPages.Open(temp[name], default)).Message;
            File.Move(temp[name], temp[name + ".closed"]);
            using (File.Open(temp[name + ".closed"], FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } // nothing holds it any more
            return message;
        }
        Assert.Contains("password", Problem("locked.pdf", Convert.FromBase64String(Locked)));
        Assert.Contains("damaged", Problem("empty.pdf", []));
        Assert.Contains("damaged", Problem("text.pdf", "no PDF at all"u8.ToArray()));
        Assert.Contains("damaged", Problem("cut.pdf", A4(3)[..700]));
        Assert.Throws<FileNotFoundException>(() => new PdfFile(temp["none.pdf"]));
    }

    [Fact]
    public Task Pdf_files_are_shown_page_by_page() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Directory.CreateDirectory(temp["left"]);
            File.WriteAllBytes(temp[@"left\a.pdf"], A4(300));
            File.WriteAllBytes(temp[@"left\b.pdf"], Convert.FromBase64String(Locked));
        });
        var (window, view) = await MarkdownViewTests.OpenAsync(test, test.Temp[@"left\a.pdf"], test.Temp[@"left\b.pdf"]);
        await Ui.Until(() => view.IsPdf && view.Pdf.IsDrawn, "the first page");
        PdfView pdf = view.Pdf;
        Assert.StartsWith("a.pdf    page 1 of 300", view.Status);
        await Ui.Shot(window, "pdf");
        // There is no text to search in.
        Assert.DoesNotContain(Ui.All<Button>(view), b => b.IsVisible && b.ToolTip is string s && s.StartsWith("Find"));
        Ui.Key(view, Key.F7);
        Assert.False(Ui.All<TextBox>(view).Single().IsVisible);

        Ui.Key(view, Key.Right);
        Ui.Key(view, Key.Right);
        Assert.Equal(2, pdf.CurrentPage);
        Ui.Key(view, Key.Left);
        Assert.StartsWith("a.pdf    page 2 of 300", view.Status);
        window.UpdateLayout();
        double offset = pdf.VerticalOffset;
        Ui.Key(view, Key.PageDown);
        window.UpdateLayout();
        Assert.InRange(pdf.VerticalOffset - offset, pdf.ViewportHeight / 2, pdf.ViewportHeight - 1);
        Ui.Key(view, Key.PageUp);
        window.UpdateLayout();
        Assert.Equal(offset, pdf.VerticalOffset, 3);
        Ui.Key(view, Key.End);
        Assert.Equal(299, pdf.CurrentPage);
        window.UpdateLayout();
        Assert.Equal(pdf.ScrollableHeight, pdf.VerticalOffset, 3);
        await Ui.Until(() => pdf.IsDrawn, "the last page");
        Ui.Key(view, Key.Home);
        Assert.Equal(0, pdf.CurrentPage);

        // The whole page, and back to the whole width.
        double wide = pdf.Zoom;
        Ui.Key(view, Key.F);
        Assert.True(pdf.Zoom < wide);
        Assert.InRange(pdf.Zoom * 842 * 96 / 72, pdf.ViewportHeight * 0.8, pdf.ViewportHeight);
        Ui.Key(view, Key.F);
        Assert.Equal(wide, pdf.Zoom, 6);
        window.Width -= 100;
        await Ui.Until(() => pdf.Zoom < wide || wide == 1.5, "the smaller width");

        // The size changes, but not the place in the middle of the window.
        pdf.GoToPage(100);
        pdf.ScrollBy(300);
        double Middle() => (pdf.VerticalOffset + pdf.ViewportHeight / 2 - 12 * (pdf.CurrentPage + 1)) / pdf.Zoom;
        window.UpdateLayout();
        double middle = Middle();
        foreach (Key key in new[] { Key.Add, Key.Add, Key.Add, Key.Subtract, Key.Multiply, Key.Add })
        {
            Ui.Key(view, key);
            window.UpdateLayout();
            Assert.InRange(Middle(), middle - 10, middle + 10); // the lower scroll bar takes some room when it comes
        }
        Assert.Equal(1.25, pdf.Zoom, 6);
        // So large that only a part of the page is drawn finely.
        pdf.ZoomTo(100);
        Assert.Equal(8, pdf.Zoom);
        await Ui.Until(() => pdf.IsDrawn, "a part of the page");
        await Ui.Shot(window, "pdf-large");
        pdf.ScrollBy(3000);
        Assert.False(pdf.IsDrawn);
        await Ui.Until(() => pdf.IsDrawn, "another part");

        // While somebody scrolls on, what lies between is left out.
        pdf.ZoomTo(1);
        for (int page = 0; page < 300; page++) pdf.GoToPage(page);
        await Ui.Until(() => pdf.IsDrawn, "the last page", 2000);

        Ui.Key(view, Key.D1);
        await Ui.Until(() => !view.IsPdf, "the bytes");
        await Ui.Until(() => Ui.All<ByteView>(view).Single().Length > 0, "the text");
        Ui.Key(view, Key.D6);
        await Ui.Until(() => view.IsPdf && view.Pdf.IsDrawn, "the pages again");
        Ui.Key(view, Key.N);
        await Ui.Until(() => view.Status.StartsWith("b.pdf"), "the next file");
        Assert.False(view.IsPdf);
        Assert.Contains("password", view.Status);
        window.Close();
        // Closing takes a moment in the background, but then nothing holds the file.
        await Ui.Until(() => { using (File.Open(test.Temp[@"left\a.pdf"], FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true; }, "the end of reading");
    });

    [Fact]
    public Task Pages_can_have_different_sizes() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Directory.CreateDirectory(temp["left"]);
            File.WriteAllBytes(temp[@"left\a.pdf"], Pdf((595, 842), (595, 842), (2384, 3370), (3, 3), (595, 842)));
        });
        var (window, view) = await MarkdownViewTests.OpenAsync(test, test.Temp[@"left\a.pdf"]);
        await Ui.Until(() => view.IsPdf && view.Pdf.IsDrawn, "the first page");
        window.UpdateLayout();
        // The usual pages fill the width, and stand in the middle although one is much wider.
        PdfView pdf = view.Pdf;
        Assert.InRange(pdf.Zoom * 595 * 96 / 72, pdf.ViewportWidth * 0.7, pdf.ViewportWidth);
        Assert.Equal(pdf.ScrollableWidth / 2, pdf.HorizontalOffset, 1);
        Assert.True(pdf.ScrollableWidth > 100);
        for (int page = 0; page < 5; page++)
        {
            pdf.GoToPage(page);
            await Ui.Until(() => pdf.IsDrawn, $"page {page}");
        }
        window.Close();
    });

    [Fact]
    public Task The_quick_view_shows_pdf_files_too() => ui.Run(async () =>
    {
        await using TestWindow test = await TestWindow.OpenAsync(temp =>
        {
            Directory.CreateDirectory(temp["left"]);
            for (int i = 0; i < 8; i++) File.WriteAllBytes(temp[$@"left\{i}.pdf"], A4(20));
        });
        test.Main.Active.SelectName("0.pdf");
        await test.Press("Ctrl+Q");
        await Ui.Until(() => test.Main.Right_.PreviewHost.Child is ViewerControl { IsPdf: true }, "the preview");
        var preview = (ViewerControl)test.Main.Right_.PreviewHost.Child;
        Assert.DoesNotContain("F:", preview.Status); // the keys belong to the panels
        // Going on before a file was shown leaves none of them open.
        for (int i = 1; i < 8; i++)
        {
            test.Main.Active.SelectName($"{i}.pdf");
            if (i % 2 == 0) await Task.Delay(i * 4);
        }
        await Ui.Until(() => preview.Path.EndsWith("7.pdf") && preview.Status.StartsWith("7.pdf") && preview.IsPdf && preview.Pdf.IsDrawn, "the last one");
        await Ui.Shot(test.Main, "pdf-quickview");
        for (int i = 0; i < 7; i++) await Ui.Until(() => { using (File.Open(test.Temp[$@"left\{i}.pdf"], FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true; }, $"the end of reading {i}");
        await test.Press("Ctrl+Q");
        await Ui.Until(() => { using (File.Open(test.Temp[@"left\7.pdf"], FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true; }, "the end of reading the last one");
    });
}
