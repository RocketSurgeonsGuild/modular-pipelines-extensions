using System.Xml;
using System.Xml.Linq;

namespace Rocket.Surgery.ModularPipelines.Extensions.Modules;

/// <summary>
///     Removes elements from an MSBuild file's text, leaving every other character as it was. Writing the document back with an
///     <see cref="XmlWriter" /> instead would escape the <c>-&gt;</c> of item transforms, put each element's attributes on one line, and
///     change how empty elements and quotes are written.
/// </summary>
internal static class XmlTextEdits
{
    /// <summary>Parses the text keeping its whitespace and where each element starts, as <see cref="RemoveElements" /> needs.</summary>
    public static XDocument Parse(string text) => XDocument.Parse(text, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);

    /// <summary>
    ///     Removes the elements, each with the whitespace before it, and the item group of each when nothing but them is left in it.
    /// </summary>
    /// <param name="text">The text <paramref name="elements" /> were parsed from with <see cref="Parse" />.</param>
    /// <param name="elements">The elements to remove.</param>
    /// <returns>The text without them.</returns>
    public static string RemoveElements(string text, IReadOnlyCollection<XElement> elements)
    {
        if (elements.Count == 0) return text;

        var removing = elements.ToHashSet();
        var targets = new HashSet<XElement>();
        foreach (var element in removing)
        {
            // An item group left with nothing but whitespace goes too.
            targets.Add(
                element.Parent is { } parent
             && parent.Parent is { }
             && parent.Elements().All(removing.Contains)
             && !parent.Nodes().OfType<XComment>().Any()
                    ? parent
                    : element
            );
        }

        var lineStarts = LineStarts(text);
        var ranges = targets
                    .Select(element => Span(text, lineStarts, element))
                    .OrderBy(range => range.Start)
                    .ToList();

        // Remove from the end, so the earlier offsets still hold; a range inside one already removed is skipped.
        var result = text;
        var floor = int.MaxValue;
        for (var i = ranges.Count - 1; i >= 0; i--)
        {
            var (start, end) = ranges[i];
            if (end > floor) continue;

            result = result.Remove(start, end - start);
            floor = start;
        }

        return result;
    }

    /// <summary>The element's text, from the line break before it to the end of its end tag.</summary>
    private static (int Start, int End) Span(string text, List<int> lineStarts, XElement element)
    {
        var info = (IXmlLineInfo)element;
        if (!info.HasLineInfo()) throw new InvalidOperationException("The document was not parsed with line information.");

        // The reader puts an element at its name, just after the '<'.
        var position = lineStarts[info.LineNumber - 1] + info.LinePosition - 1;
        var start = text.LastIndexOf('<', Math.Min(position, text.Length - 1));
        var end = EndOfElement(text, start, element.Name.LocalName);

        // Its indentation and the line break before it, so a blank line that separates groups of entries stays.
        var lineStart = start;
        while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t') lineStart--;
        if (lineStart > 0 && text[lineStart - 1] == '\n')
        {
            lineStart--;
            if (lineStart > 0 && text[lineStart - 1] == '\r') lineStart--;
        }

        return (lineStart, end);
    }

    /// <summary>Where the element that starts at <paramref name="start" /> ends: after its start tag when empty, else its end tag.</summary>
    private static int EndOfElement(string text, int start, string name)
    {
        var index = EndOfStartTag(text, start, out var isEmpty);
        if (isEmpty) return index;

        var depth = 1;
        while (depth > 0)
        {
            var open = text.IndexOf('<', index);
            if (open < 0) throw new InvalidOperationException($"<{name}> is not closed.");

            if (At(open, "<!--"))
            {
                index = text.IndexOf("-->", open, StringComparison.Ordinal) + 3;
            }
            else if (At(open, "<![CDATA["))
            {
                index = text.IndexOf("]]>", open, StringComparison.Ordinal) + 3;
            }
            else if (At(open, "</"))
            {
                index = text.IndexOf('>', open) + 1;
                if (IsName(open + 2)) depth--;
            }
            else
            {
                index = EndOfStartTag(text, open, out var nestedIsEmpty);
                if (IsName(open + 1) && !nestedIsEmpty) depth++;
            }
        }

        return index;

        bool At(int offset, string value) => string.CompareOrdinal(text, offset, value, 0, value.Length) == 0;

        // The name, and not a longer one that starts with it.
        bool IsName(int offset) =>
            At(offset, name)
         && offset + name.Length < text.Length
         && text[offset + name.Length] is '>' or '/' or ' ' or '\t' or '\r' or '\n';
    }

    /// <summary>The offset after the <c>&gt;</c> of the tag that starts at <paramref name="start" />, skipping quoted attribute values.</summary>
    private static int EndOfStartTag(string text, int start, out bool isEmpty)
    {
        char? quote = null;
        for (var i = start + 1; i < text.Length; i++)
        {
            var character = text[i];
            if (quote is { } open)
            {
                if (character == open) quote = null;
            }
            else if (character is '"' or '\'')
            {
                quote = character;
            }
            else if (character == '>')
            {
                isEmpty = text[i - 1] == '/';
                return i + 1;
            }
        }

        throw new InvalidOperationException("A tag is not closed.");
    }

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') starts.Add(i + 1);
        }

        return starts;
    }
}
