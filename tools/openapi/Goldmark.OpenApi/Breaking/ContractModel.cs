namespace Goldmark.OpenApi.Breaking;

/// <summary>Whose point of view a schema is compared from: what a client sends or what it receives.</summary>
internal enum Direction
{
    /// <summary>The new schema must accept everything the old one accepted.</summary>
    Request,

    /// <summary>The new schema must allow nothing the old one didn't, and promise what the old one promised.</summary>
    Response,
}

/// <summary>
/// A JSON Schema as the checker understands it: a reference, a union of alternatives, or one set of constraints. Null is
/// never one of <see cref="Types"/>: <c>type: ["null", ...]</c> and a <c>{type: null}</c> alternative both read as
/// <see cref="Nullable"/>, so the two spellings of "may be null" are the same schema.
/// </summary>
internal sealed record SchemaNode
{
    /// <summary>Every JSON type but null: what a schema with no <c>type</c> allows.</summary>
    public static readonly IReadOnlySet<string> AllTypes = new SortedSet<string>(["array", "boolean", "integer", "number", "object", "string"], StringComparer.Ordinal);

    /// <summary>A schema that allows anything (<c>{}</c>).</summary>
    public static readonly SchemaNode Any = new() { Types = AllTypes, Nullable = true };

    /// <summary>The name of the <c>#/components/schemas</c> entry this schema points to; set alone with <see cref="Nullable"/>.</summary>
    public string? Ref { get; init; }

    /// <summary>The value may be null.</summary>
    public bool Nullable { get; init; }

    /// <summary><c>anyOf</c> or <c>oneOf</c>, when this is a union; alternatives are never null alone (that is <see cref="Nullable"/>).</summary>
    public string? Composition { get; init; }

    /// <summary>The union's alternatives, in the document's order.</summary>
    public IReadOnlyList<SchemaNode>? Alternatives { get; init; }

    /// <summary>The JSON types allowed, without null.</summary>
    public IReadOnlySet<string> Types { get; init; } = AllTypes;

    /// <summary>The <c>format</c>, as written.</summary>
    public string? Format { get; init; }

    /// <summary>The <c>enum</c> values as canonical JSON text, or null when the schema has no enum.</summary>
    public IReadOnlyList<string>? Enum { get; init; }

    /// <summary>The <c>default</c> as canonical JSON text, or null.</summary>
    public string? Default { get; init; }

    /// <summary>The declared properties.</summary>
    public IReadOnlyDictionary<string, SchemaNode> Properties { get; init; } = new Dictionary<string, SchemaNode>();

    /// <summary>The names that must be present.</summary>
    public IReadOnlySet<string> Required { get; init; } = new SortedSet<string>(StringComparer.Ordinal);

    /// <summary>The schema of every array element, or null when unconstrained.</summary>
    public SchemaNode? Items { get; init; }

    /// <summary>The schema of every property not declared, or null when unconstrained.</summary>
    public SchemaNode? AdditionalProperties { get; init; }

    /// <summary><c>minimum</c>, <c>maximum</c>, <c>minLength</c>, <c>maxLength</c>, <c>minItems</c> and <c>maxItems</c> that are set.</summary>
    public IReadOnlyDictionary<string, decimal> Bounds { get; init; } = new Dictionary<string, decimal>();

    /// <summary>True for a schema that allows no type and so no value but null.</summary>
    public bool NullOnly => Ref is null && Alternatives is null && Types.Count == 0 && Nullable;
}

/// <summary>A parameter of an operation.</summary>
internal sealed record ParameterNode(string In, string Name, bool Required, SchemaNode Schema)
{
    /// <summary>What names it among the operation's parameters; header names ignore case.</summary>
    public string Key => $"{In}:{(In == "header" ? Name.ToLowerInvariant() : Name)}";

    /// <summary>The name as an ID shows it.</summary>
    public string Label => $"{In}:{Name}";
}

/// <summary>A response header.</summary>
internal sealed record HeaderNode(string Name, bool Required, SchemaNode Schema);

/// <summary>A request body: whether it is required and its schema per media type.</summary>
internal sealed record RequestBodyNode(bool Required, IReadOnlyDictionary<string, SchemaNode> Content);

/// <summary>One declared status of an operation.</summary>
internal sealed record ResponseNode(IReadOnlyDictionary<string, HeaderNode> Headers, IReadOnlyDictionary<string, SchemaNode> Content);

/// <summary>One alternative of an operation's security: every scheme in it is needed, each with its scopes.</summary>
internal sealed record SecurityAlternative(IReadOnlyDictionary<string, IReadOnlySet<string>> Schemes)
{
    /// <summary>The alternative as an ID shows it: schemes in order, with their scopes.</summary>
    public string Text => Schemes.Count == 0
        ? "(none)"
        : string.Join('+', Schemes.Select(s => s.Value.Count == 0 ? s.Key : $"{s.Key}[{string.Join(',', s.Value)}]"));
}

/// <summary>One operation: a method on a path.</summary>
internal sealed record OperationNode(
    string Method,
    string Path,
    string? OperationId,
    IReadOnlyDictionary<string, ParameterNode> Parameters,
    RequestBodyNode? RequestBody,
    IReadOnlyDictionary<string, ResponseNode> Responses,
    IReadOnlyList<SecurityAlternative> Security)
{
    /// <summary>The operation as an ID shows it, such as <c>GET /api/v1/cis/{id}</c>.</summary>
    public string Label => $"{Method} {Path}";
}

/// <summary>A security scheme's definition, apart from its description.</summary>
internal sealed record SecuritySchemeNode(string Type, string? Name, string? In, string? Scheme);

/// <summary>An OpenAPI document reduced to what the checker compares.</summary>
internal sealed record ContractDocument(
    IReadOnlyDictionary<string, SchemaNode> Components,
    IReadOnlyDictionary<string, SecuritySchemeNode> SecuritySchemes,
    IReadOnlyDictionary<string, OperationNode> Operations);

/// <summary>A breaking change: a stable ID, which an accepted entry names, and a sentence for people.</summary>
internal sealed record Change(string Id, string Message);
