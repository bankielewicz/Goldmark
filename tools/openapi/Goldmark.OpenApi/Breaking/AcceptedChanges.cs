using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Goldmark.OpenApi.Breaking;

/// <summary>
/// One breaking change the owner reviewed and accepted: its ID as the check prints it, the SHA-256 of the base document
/// (lower-case hex of the file's bytes) it was reviewed against, where the approved plan of the work specifies the
/// change, the reason, and the date of the review (yyyy-MM-dd). A change to the API that no approved plan asked for
/// has no plan to name, so it can't be accepted and the pull request fails (the owner, DEC-048 item 12).
/// </summary>
internal sealed record AcceptedChange(string Id, string Base, string Plan, string Reason, string Date);

/// <summary>Reads <c>spec/openapi/accepted-breaking-changes.json</c>: a JSON array of <see cref="AcceptedChange"/> objects with exactly the members <c>id</c>, <c>base</c>, <c>plan</c>, <c>reason</c> and <c>date</c>.</summary>
internal static partial class AcceptedChanges
{
    private static readonly string[] Members = ["id", "base", "plan", "reason", "date"];

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();

    /// <summary>The entries in <paramref name="json"/>; anything that isn't exactly the format is refused.</summary>
    public static IReadOnlyList<AcceptedChange> Read(string json)
    {
        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException e)
        {
            throw new CheckInputException($"the accepted list is not valid JSON: {e.Message}");
        }

        using (parsed)
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new CheckInputException("the accepted list must be a JSON array of entries");
            }

            var entries = new List<AcceptedChange>();
            var index = 0;
            foreach (var element in parsed.RootElement.EnumerateArray())
            {
                var entry = ReadEntry(element, index++);
                if (entries.Any(e => e.Id == entry.Id && e.Base == entry.Base))
                {
                    throw new CheckInputException($"the accepted list names '{entry.Id}' twice for the same base document");
                }

                entries.Add(entry);
            }

            return entries;
        }
    }

    private static AcceptedChange ReadEntry(JsonElement element, int index)
    {
        var where = $"accepted entry {index.ToString(CultureInfo.InvariantCulture)}";
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new CheckInputException($"{where} must be an object");
        }

        foreach (var member in element.EnumerateObject().Where(m => !Members.Contains(m.Name, StringComparer.Ordinal)))
        {
            throw new CheckInputException($"{where} has the member '{member.Name}', which isn't part of the format (id, base, plan, reason, date)");
        }

        string Text(string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()!
                : throw new CheckInputException($"{where} needs '{name}' as a non-empty string");

        var entry = new AcceptedChange(Text("id"), Text("base"), Text("plan"), Text("reason"), Text("date"));
        if (!Sha256Pattern().IsMatch(entry.Base))
        {
            throw new CheckInputException($"{where}: 'base' must be the SHA-256 of the base document, 64 lower-case hex digits");
        }

        if (!DateOnly.TryParseExact(entry.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new CheckInputException($"{where}: 'date' must be a date as yyyy-MM-dd");
        }

        return entry;
    }
}
