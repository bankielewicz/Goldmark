namespace Goldmark.OpenApi;

/// <summary>JSON Pointers (RFC 6901), which name where in a document or an instance a rule or a violation is.</summary>
internal static class JsonPointer
{
    /// <summary>The whole document.</summary>
    public const string Root = "";

    /// <summary><paramref name="pointer"/> with one more reference token: a member's name, escaped.</summary>
    public static string Append(string pointer, string name) =>
        pointer + "/" + name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    /// <summary><paramref name="pointer"/> with one more reference token: an array index.</summary>
    public static string Append(string pointer, int index) =>
        pointer + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
