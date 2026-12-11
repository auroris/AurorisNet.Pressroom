using AngleSharp.Html.Parser;

namespace Pressroom.Rendering;

/// <summary>Checks the actual HTML tree, including malformed markup repaired by the HTML parser.</summary>
public static class DocumentValidator
{
    public static bool HasBaseElement(string html)
        => ParseHasBase(html, isScripting: true) || ParseHasBase(html, isScripting: false);

    private static bool ParseHasBase(string html, bool isScripting)
    {
        using var document = new HtmlParser(new HtmlParserOptions { IsScripting = isScripting }).ParseDocument(html);
        return document.QuerySelector("base") is not null;
    }
}
