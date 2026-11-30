namespace Goldmark.OpenApi.Breaking;

/// <summary>An input the check can't use: unreadable, not what it should be, or a construct it doesn't understand (exit 2).</summary>
internal class CheckInputException(string message) : Exception(message);

/// <summary>
/// A keyword or structure in an OpenAPI document that the checker has no rule for. It stops the run instead of being
/// skipped, so a new construct can never make a change pass unseen.
/// </summary>
internal sealed class UnsupportedConstructException(string document, string pointer, string keyword, string reason)
    : CheckInputException($"{document}: '{keyword}' at {(pointer.Length == 0 ? "/" : pointer)} is not supported: {reason}")
{
    /// <summary>The keyword (or structure) with no rule.</summary>
    public string Keyword { get; } = keyword;

    /// <summary>Where it stands in the document, as a JSON Pointer.</summary>
    public string Pointer { get; } = pointer;
}
