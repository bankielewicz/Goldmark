namespace Goldmark.OpenApi.Breaking;

/// <summary>
/// Finds what a client written against one OpenAPI document would meet as a break in another (US-54): a removed
/// operation, parameter, status, media type, header or property, a new required input, a narrowed request, a widened
/// response, a changed <c>operationId</c>, a tightened security requirement. Additions, descriptions, tags, examples and
/// <c>deprecated</c> are not breaking.
/// </summary>
internal static class BreakingChangeFinder
{
    /// <summary>The breaking changes from <paramref name="oldDocument"/> to <paramref name="newDocument"/>, by ID.</summary>
    public static IReadOnlyList<Change> Find(ContractDocument oldDocument, ContractDocument newDocument)
    {
        var changes = new List<Change>();
        var schemas = new SchemaComparer(oldDocument, newDocument);

        foreach (var (key, before) in oldDocument.Operations)
        {
            if (newDocument.Operations.TryGetValue(key, out var after))
            {
                CompareOperation(before, after, schemas, changes);
            }
            else
            {
                changes.Add(new Change($"operation-removed {before.Label}", $"the operation {before.Label} is gone (or its method or path changed)"));
            }
        }

        CompareSecuritySchemes(oldDocument, newDocument, changes);
        changes.AddRange(schemas.Changes);
        return [.. changes.GroupBy(c => c.Id, StringComparer.Ordinal).Select(g => g.First()).OrderBy(c => c.Id, StringComparer.Ordinal)];
    }

    private static void CompareOperation(OperationNode before, OperationNode after, SchemaComparer schemas, List<Change> changes)
    {
        if (before.OperationId is not null && before.OperationId != after.OperationId)
        {
            changes.Add(new Change($"operation-id-changed {before.Label}", $"{before.Label}: operationId {before.OperationId} became {after.OperationId ?? "none"}, and a generated client names its method after it"));
        }

        CompareParameters(before, after, schemas, changes);
        CompareRequestBody(before, after, schemas, changes);
        CompareResponses(before, after, schemas, changes);
        CompareSecurity(before, after, changes);
    }

    private static void CompareParameters(OperationNode before, OperationNode after, SchemaComparer schemas, List<Change> changes)
    {
        foreach (var (key, parameter) in before.Parameters)
        {
            var anchor = $"{before.Label} {parameter.Label}";
            if (!after.Parameters.TryGetValue(key, out var replacement))
            {
                changes.Add(new Change($"parameter-removed {anchor}", $"{anchor} is gone"));
                continue;
            }

            if (replacement.Required && !parameter.Required)
            {
                changes.Add(new Change($"parameter-made-required {anchor}", $"{anchor} is now required"));
            }

            schemas.Via = anchor;
            schemas.Compare(parameter.Schema, replacement.Schema, Direction.Request, Site.At(anchor));
        }

        foreach (var (key, parameter) in after.Parameters.Where(p => p.Value.Required))
        {
            if (!before.Parameters.ContainsKey(key))
            {
                var anchor = $"{before.Label} {parameter.Label}";
                changes.Add(new Change($"parameter-added-required {anchor}", $"{anchor} is new and required"));
            }
        }
    }

    private static void CompareRequestBody(OperationNode before, OperationNode after, SchemaComparer schemas, List<Change> changes)
    {
        if (before.RequestBody is not { } body)
        {
            if (after.RequestBody is { Required: true })
            {
                changes.Add(new Change($"request-body-added-required {before.Label}", $"{before.Label} now needs a request body"));
            }

            return;
        }

        if (after.RequestBody is not { } replacement)
        {
            changes.Add(new Change($"request-body-removed {before.Label}", $"{before.Label} no longer takes a request body"));
            return;
        }

        if (replacement.Required && !body.Required)
        {
            changes.Add(new Change($"request-body-made-required {before.Label}", $"the request body of {before.Label} is now required"));
        }

        foreach (var (media, schema) in body.Content)
        {
            var anchor = $"{before.Label} request {media}";
            if (!replacement.Content.TryGetValue(media, out var replacementSchema))
            {
                changes.Add(new Change($"request-media-type-removed {anchor}", $"{before.Label} no longer takes {media}"));
                continue;
            }

            schemas.Via = anchor;
            schemas.Compare(schema, replacementSchema, Direction.Request, Site.At(anchor));
        }
    }

    private static void CompareResponses(OperationNode before, OperationNode after, SchemaComparer schemas, List<Change> changes)
    {
        foreach (var (status, response) in before.Responses)
        {
            var statusAnchor = $"{before.Label} {status}";
            if (!after.Responses.TryGetValue(status, out var replacement))
            {
                changes.Add(new Change($"response-status-removed {statusAnchor}", $"{before.Label} no longer answers {status}"));
                continue;
            }

            foreach (var (key, header) in response.Headers)
            {
                var headerAnchor = $"{statusAnchor} header:{header.Name}";
                if (!replacement.Headers.TryGetValue(key, out var replacementHeader))
                {
                    changes.Add(new Change($"response-header-removed {headerAnchor}", $"the {status} answer of {before.Label} no longer sends {header.Name}"));
                    continue;
                }

                if (header.Required && !replacementHeader.Required)
                {
                    changes.Add(new Change($"response-header-made-optional {headerAnchor}", $"the {status} answer of {before.Label} no longer always sends {header.Name}"));
                }

                schemas.Via = headerAnchor;
                schemas.Compare(header.Schema, replacementHeader.Schema, Direction.Response, Site.At(headerAnchor));
            }

            foreach (var (media, schema) in response.Content)
            {
                var mediaAnchor = $"{statusAnchor} {media}";
                if (!replacement.Content.TryGetValue(media, out var replacementSchema))
                {
                    changes.Add(new Change($"response-media-type-removed {mediaAnchor}", $"the {status} answer of {before.Label} no longer comes as {media}"));
                    continue;
                }

                schemas.Via = mediaAnchor;
                schemas.Compare(schema, replacementSchema, Direction.Response, Site.At(mediaAnchor));
            }
        }
    }

    private static void CompareSecurity(OperationNode before, OperationNode after, List<Change> changes)
    {
        // A client that satisfies an old alternative must satisfy some new one: one that asks for no more schemes and no more scopes.
        foreach (var alternative in before.Security)
        {
            if (!after.Security.Any(replacement => Asks(replacement, alternative)))
            {
                changes.Add(new Change(
                    $"security-tightened {before.Label} {alternative.Text}",
                    $"{before.Label} asks for more than {alternative.Text}: a client that had it is no longer let in"));
            }
        }
    }

    private static bool Asks(SecurityAlternative replacement, SecurityAlternative alternative) =>
        replacement.Schemes.All(scheme =>
            alternative.Schemes.TryGetValue(scheme.Key, out var scopes) && scheme.Value.IsSubsetOf(scopes));

    private static void CompareSecuritySchemes(ContractDocument oldDocument, ContractDocument newDocument, List<Change> changes)
    {
        foreach (var (name, scheme) in oldDocument.SecuritySchemes)
        {
            if (!newDocument.SecuritySchemes.TryGetValue(name, out var replacement))
            {
                changes.Add(new Change($"security-scheme-removed {name}", $"the security scheme {name} is gone"));
            }
            else if (scheme != replacement)
            {
                changes.Add(new Change($"security-scheme-changed {name}", $"the security scheme {name} changed: {Show(scheme)} became {Show(replacement)}"));
            }
        }
    }

    private static string Show(SecuritySchemeNode scheme) =>
        string.Join(' ', new[] { scheme.Type, scheme.Scheme, scheme.In, scheme.Name }.Where(part => part is not null));
}
