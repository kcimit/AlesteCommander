using System.Text;

namespace AlesteCommander.Core.Markdown;

public abstract record MdBlock
{
    /// <summary>More names that links use for this place. Word gives a place as many as it needs.</summary>
    public IReadOnlyList<string> Anchors { get; init; } = [];

    /// <summary>All pictures in the text, wherever they stand.</summary>
    public static IEnumerable<MdImage> Images(IEnumerable<MdBlock> blocks) => blocks.SelectMany(block => block switch
    {
        MdHeading heading => Images(heading.Text),
        MdParagraph paragraph => Images(paragraph.Text),
        MdQuote quote => Images(quote.Blocks),
        MdList list => list.Items.SelectMany(i => Images(i.Blocks)),
        MdTable table => table.Rows.Prepend(table.Header).SelectMany(r => r).SelectMany(Images),
        _ => [],
    });

    private static IEnumerable<MdImage> Images(IEnumerable<MdInline> inlines) => inlines.SelectMany(inline => inline switch
    {
        MdImage image => [image],
        MdStyled styled => Images(styled.Children),
        MdLink link => Images(link.Children),
        _ => [],
    });
}

/// <param name="Anchor">The name that links use, made of the text as GitHub does it.</param>
public sealed record MdHeading(int Level, IReadOnlyList<MdInline> Text, string Anchor) : MdBlock;
public sealed record MdParagraph(IReadOnlyList<MdInline> Text) : MdBlock;
public sealed record MdCode(string Text, string Language) : MdBlock;
public sealed record MdQuote(IReadOnlyList<MdBlock> Blocks) : MdBlock;
/// <param name="Loose">There are empty lines between the items, so they stand apart.</param>
public sealed record MdList(bool Ordered, int Start, bool Loose, IReadOnlyList<MdItem> Items) : MdBlock;
public sealed record MdTable(IReadOnlyList<MdAlign> Columns, IReadOnlyList<IReadOnlyList<MdInline>> Header, IReadOnlyList<IReadOnlyList<IReadOnlyList<MdInline>>> Rows) : MdBlock
{
    /// <summary>How many columns each cell covers, first those of the header. Zero: the one before it covers it. Null when every cell has its own column.</summary>
    public IReadOnlyList<IReadOnlyList<int>>? Spans { get; init; }
}
public sealed record MdRule : MdBlock;

/// <param name="Done">Null when the item has no check box.</param>
/// <param name="Label">Stands in front of the item when it is more than a plain number, such as "1.2" or "a)".</param>
public sealed record MdItem(IReadOnlyList<MdBlock> Blocks, bool? Done, string? Label = null);

public enum MdAlign { None, Left, Center, Right }

public abstract record MdInline
{
    /// <summary>Only the characters, without any formatting.</summary>
    public static string PlainText(IEnumerable<MdInline> inlines)
    {
        var text = new StringBuilder();
        Append(inlines);
        return text.ToString();

        void Append(IEnumerable<MdInline> list)
        {
            foreach (MdInline inline in list)
                switch (inline)
                {
                    case MdText t: text.Append(t.Text); break;
                    case MdCodeSpan c: text.Append(c.Text); break;
                    case MdStyled s: Append(s.Children); break;
                    case MdLink l: Append(l.Children); break;
                    case MdImage i: text.Append(i.Alt); break;
                    case MdBreak: text.Append(' '); break;
                }
        }
    }
}

/// <summary>Markdown itself has only the first three.</summary>
public enum MdStyle { Italic, Bold, Strike, Underline, Superscript, Subscript }

public sealed record MdText(string Text) : MdInline;
public sealed record MdCodeSpan(string Text) : MdInline;
public sealed record MdStyled(MdStyle Style, IReadOnlyList<MdInline> Children) : MdInline;
public sealed record MdLink(string Target, IReadOnlyList<MdInline> Children) : MdInline;
/// <param name="Width">In pixels, where the text asks for one.</param>
public sealed record MdImage(string Source, string Alt, double? Width) : MdInline;
public sealed record MdBreak : MdInline;
