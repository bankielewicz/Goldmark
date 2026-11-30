using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Goldmark.OpenApi.Breaking;

/// <summary>
/// The whole run of <c>tools/openapi/check-breaking.sh</c> behind one call, so tests need no child process. Arguments:
/// the base document's path (or <c>-</c> when the base revision has none), the document's path, the accepted list's
/// path. Exit codes: 0 no unaccepted breaking change (or nothing to compare), 1 unaccepted breaking changes, each
/// printed on its own line as <c>BREAKING</c>, the ID and the message, separated by tabs; 2 a usage error, an
/// unreadable or malformed input, or a construct the checker doesn't understand.
/// </summary>
internal static class BreakingChangeCheck
{
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Runs the check; normal output goes to <paramref name="output"/>, failures to <paramref name="error"/>.</summary>
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length != 3)
        {
            error.WriteLine("check-breaking: usage: <base document or -> <document> <accepted list>");
            return 2;
        }

        try
        {
            var accepted = AcceptedChanges.Read(ReadText(args[2], "the accepted list"));
            var current = DocumentReader.Read(ReadText(args[1], "the document"), "the document");
            if (args[0] == "-")
            {
                output.WriteLine("check-breaking: no document at the base revision; nothing to compare (the document is understood: OK)");
                return 0;
            }

            var baseText = ReadText(args[0], "the base document");
            var baseHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(baseText)));
            var changes = BreakingChangeFinder.Find(DocumentReader.Read(baseText, "the base document"), current);
            return Report(changes, accepted, baseHash, output, error);
        }
        catch (CheckInputException e)
        {
            error.WriteLine($"check-breaking: {e.Message}");
            return 2;
        }
    }

    private static string ReadText(string path, string what)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new CheckInputException($"{what} can't be read ({path}): {e.Message}");
        }
    }

    private static int Report(IReadOnlyList<Change> changes, IReadOnlyList<AcceptedChange> accepted, string baseHash, TextWriter output, TextWriter error)
    {
        output.WriteLine($"check-breaking: base document sha256 {baseHash}");
        var unaccepted = new List<Change>();
        foreach (var change in changes)
        {
            var entry = accepted.FirstOrDefault(e => e.Base == baseHash && e.Id == change.Id);
            if (entry is null)
            {
                unaccepted.Add(change);
            }
            else
            {
                output.WriteLine($"check-breaking: accepted {change.Id} (plan: {entry.Plan}; {entry.Reason}, {entry.Date})");
            }
        }

        foreach (var entry in accepted)
        {
            if (entry.Base != baseHash)
            {
                output.WriteLine($"check-breaking: stale entry (reviewed against another base document, {entry.Base}): {entry.Id}");
            }
            else if (changes.All(c => c.Id != entry.Id))
            {
                output.WriteLine($"check-breaking: stale entry (no such change now): {entry.Id}");
            }
        }

        if (unaccepted.Count == 0)
        {
            output.WriteLine($"check-breaking: OK ({changes.Count} breaking change(s), all accepted)");
            return 0;
        }

        foreach (var change in unaccepted)
        {
            output.WriteLine($"BREAKING\t{change.Id}\t{change.Message}");
        }

        output.WriteLine("check-breaking: a change to v1 that this check names must be specified in the approved plan of the work before it is built.");
        output.WriteLine("check-breaking: to accept one after the owner's review, add an entry like these (naming where the plan specifies it, the owner's reason and the review's date) to spec/openapi/accepted-breaking-changes.json:");
        foreach (var change in unaccepted)
        {
            output.WriteLine($"  {{\"id\": {JsonSerializer.Serialize(change.Id, Readable)}, \"base\": \"{baseHash}\", \"plan\": \"\", \"reason\": \"\", \"date\": \"\"}}");
        }

        error.WriteLine($"check-breaking: FAIL: {unaccepted.Count} breaking change(s) not accepted");
        return 1;
    }
}
