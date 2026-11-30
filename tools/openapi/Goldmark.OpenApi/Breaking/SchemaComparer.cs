using System.Globalization;

namespace Goldmark.OpenApi.Breaking;

/// <summary>Where in a document a change is: an anchor (an operation's part, or a component schema) and a path into the instance.</summary>
internal readonly record struct Site(string Anchor, string Path)
{
    /// <summary>The start of a schema at <paramref name="anchor"/>.</summary>
    public static Site At(string anchor) => new(anchor, "$");

    /// <summary>The property <paramref name="name"/> of the instance.</summary>
    public Site Property(string name) => this with { Path = $"{Path}.{name}" };

    /// <summary>Every element of the array.</summary>
    public Site Item() => this with { Path = $"{Path}[]" };

    /// <summary>Every property that isn't declared.</summary>
    public Site Value() => this with { Path = $"{Path}{{}}" };

    /// <summary>The union's alternative at <paramref name="index"/> (in the document the change is about).</summary>
    public Site Alternative(int index) => this with { Path = $"{Path}@{index.ToString(CultureInfo.InvariantCulture)}" };

    /// <summary>The ID of a change by <paramref name="rule"/> here, with the keyword or value it is about.</summary>
    public string Id(string rule, string? detail = null) => $"{rule} {Anchor} {Path}{(detail is null ? "" : "#" + detail)}";

    /// <summary>The place in words.</summary>
    public override string ToString() => $"{Anchor} {Path}";
}

/// <summary>
/// Compares two schemas as a client sees them. In a request the new schema must accept everything the old one did;
/// in a response it must allow no more than the old one and keep every promise it made (a required property, a type,
/// an enum, a bound). References are followed on both sides and compared by what they hold, not by name; a pair of
/// references met again while it is being compared counts as compatible (a cycle), and a pair already compared is
/// not compared again, so a shared component's change is one finding, ID'd by that component, not one per use. Only
/// what depends on the referring site stays outside that memo: whether the value may be null.
/// </summary>
internal sealed class SchemaComparer
{
    private static readonly string[] LowerBounds = ["minimum", "minLength", "minItems"];
    private static readonly string[] UpperBounds = ["maximum", "maxLength", "maxItems"];

    private readonly ContractDocument _old;
    private readonly ContractDocument _new;
    private readonly HashSet<string> _active;
    private readonly HashSet<string>? _reported;
    private readonly List<Change> _changes = [];

    /// <summary>Compares in the two documents; changes are collected in <see cref="Changes"/>.</summary>
    public SchemaComparer(ContractDocument oldDocument, ContractDocument newDocument)
    {
        _old = oldDocument;
        _new = newDocument;
        _active = new HashSet<string>(StringComparer.Ordinal);
        _reported = new HashSet<string>(StringComparer.Ordinal);
    }

    // A probe answers "is this pair compatible?" for a union's alternatives: it shares the pairs being compared (a
    // cycle through it is compatible) but reports nothing and skips nothing as already done.
    private SchemaComparer(SchemaComparer parent)
    {
        _old = parent._old;
        _new = parent._new;
        _active = new HashSet<string>(parent._active, StringComparer.Ordinal);
    }

    /// <summary>The breaking changes found so far.</summary>
    public IReadOnlyList<Change> Changes => _changes;

    /// <summary>What the first comparison of a component schema is reached from, for messages.</summary>
    public string Via { get; set; } = "";

    private readonly record struct Resolved(SchemaNode Node, bool Nullable, string? Name);

    /// <summary>Compares <paramref name="oldSchema"/> with <paramref name="newSchema"/> as seen from <paramref name="direction"/>.</summary>
    public void Compare(SchemaNode oldSchema, SchemaNode newSchema, Direction direction, Site site)
    {
        var o = Resolve(_old, oldSchema);
        var n = Resolve(_new, newSchema);

        // Whether a value may be null is the referring site's: a component used here as nullable and there as is must
        // be compared at each site, not once behind the component's memo.
        if (!TypesChanged(o.Node, n.Node, direction))
        {
            CompareNullability(o.Nullable, n.Nullable, direction, site);
        }

        if (n.Name is not null)
        {
            site = Site.At($"schema:{n.Name}");
        }

        if (o.Name is null || n.Name is null)
        {
            CompareResolved(o.Node, n.Node, direction, site);
            return;
        }

        var key = $"{direction}|{o.Name}|{n.Name}";
        if (_active.Contains(key) || (_reported is not null && !_reported.Add(key)))
        {
            return;
        }

        _active.Add(key);
        try
        {
            CompareResolved(o.Node, n.Node, direction, site);
        }
        finally
        {
            _active.Remove(key);
        }
    }

    private static Resolved Resolve(ContractDocument document, SchemaNode schema)
    {
        var nullable = schema.Nullable;
        string? name = null;
        var hops = 0;
        while (schema.Ref is { } target)
        {
            if (++hops > document.Components.Count)
            {
                throw new CheckInputException($"the schema '{target}' refers to itself without holding anything");
            }

            name = target;
            schema = document.Components[target];
            nullable |= schema.Nullable;
        }

        return new Resolved(schema, nullable, name);
    }

    private static bool Subset(IReadOnlySet<string> inner, IReadOnlySet<string> outer) =>
        inner.All(type => outer.Contains(type) || (type == "integer" && outer.Contains("number")));

    private static string Prefix(Direction direction) => direction == Direction.Request ? "request" : "response";

    private static string Describe(Resolved schema) =>
        schema.Node.Alternatives is not null
            ? $"{schema.Node.Composition}[{schema.Node.Alternatives.Count}]"
            : schema.Node.Types.SetEquals(SchemaNode.AllTypes) && schema.Nullable
                ? "any value"
                : string.Join('|', schema.Node.Types.Concat(schema.Nullable ? ["null"] : []).DefaultIfEmpty("nothing"));

    private void Report(Site site, string rule, string? detail, string message) =>
        _changes.Add(new Change(
            site.Id(rule, detail),
            site.Anchor.StartsWith("schema:", StringComparison.Ordinal) ? $"{message} at {site} (reached from {Via})" : $"{message} at {site}"));

    private static bool TypesChanged(SchemaNode o, SchemaNode n, Direction direction) =>
        o.Alternatives is null && n.Alternatives is null && !(direction == Direction.Request ? Subset(o.Types, n.Types) : Subset(n.Types, o.Types));

    private void CompareNullability(bool before, bool after, Direction direction, Site site)
    {
        if (direction == Direction.Request && before && !after)
        {
            Report(site, "request-nullable-removed", null, "a request may no longer send null");
        }
        else if (direction == Direction.Response && !before && after)
        {
            Report(site, "response-made-nullable", null, "a response may now hold null");
        }
    }

    private void CompareResolved(SchemaNode o, SchemaNode n, Direction direction, Site site)
    {
        if (o.Alternatives is null && n.Alternatives is null)
        {
            CompareLeaves(o, n, direction, site);
        }
        else
        {
            CompareUnions(o, n, direction, site);
        }
    }

    private void CompareLeaves(SchemaNode o, SchemaNode n, Direction direction, Site site)
    {
        if (TypesChanged(o, n, direction))
        {
            Report(site, $"{Prefix(direction)}-type-changed", null, $"the type changed from {string.Join('|', o.Types)} to {string.Join('|', n.Types)}");
            return;
        }

        if (o.Types.Count == 0 || n.Types.Count == 0)
        {
            return;
        }

        CompareFormat(o, n, direction, site);
        CompareEnum(o, n, direction, site);
        CompareBounds(o, n, direction, site);
        if (direction == Direction.Request && o.Default != n.Default)
        {
            Report(site, "request-default-changed", "default", $"the default changed from {o.Default ?? "none"} to {n.Default ?? "none"}, so a request that leaves the value out means something else");
        }

        if (Has(o, n, "object"))
        {
            CompareObjects(o, n, direction, site);
        }

        if (Has(o, n, "array") && (o.Items is not null || n.Items is not null))
        {
            Compare(o.Items ?? SchemaNode.Any, n.Items ?? SchemaNode.Any, direction, site.Item());
        }
    }

    private static bool Has(SchemaNode o, SchemaNode n, string type) => o.Types.Contains(type) && n.Types.Contains(type);

    private void CompareFormat(SchemaNode o, SchemaNode n, Direction direction, Site site)
    {
        if (o.Format == n.Format)
        {
            return;
        }

        // A client may send what a looser format allows, and may be sent what a stricter one promises.
        var breaking = direction == Direction.Request ? n.Format is not null : o.Format is not null;
        if (breaking)
        {
            Report(site, $"{Prefix(direction)}-format-changed", "format", $"the format changed from {o.Format ?? "none"} to {n.Format ?? "none"}");
        }
    }

    private void CompareEnum(SchemaNode o, SchemaNode n, Direction direction, Site site)
    {
        if (direction == Direction.Request)
        {
            if (o.Enum is null && n.Enum is not null)
            {
                Report(site, "request-enum-added", "enum", "the values a request may send are now limited to a list");
            }
            else if (o.Enum is not null && n.Enum is not null)
            {
                foreach (var value in o.Enum.Except(n.Enum, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                {
                    Report(site, "request-enum-value-removed", $"enum={value}", $"a request may no longer send {value}");
                }
            }

            return;
        }

        if (o.Enum is not null && n.Enum is null)
        {
            Report(site, "response-enum-removed", "enum", "the values a response holds are no longer limited to a list");
        }
        else if (o.Enum is not null && n.Enum is not null)
        {
            foreach (var value in n.Enum.Except(o.Enum, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                Report(site, "response-enum-value-added", $"enum={value}", $"a response may now hold {value}, which a client may not handle");
            }
        }
    }

    private void CompareBounds(SchemaNode o, SchemaNode n, Direction direction, Site site)
    {
        foreach (var keyword in LowerBounds.Concat(UpperBounds).Order(StringComparer.Ordinal))
        {
            var group = keyword.EndsWith("Length", StringComparison.Ordinal) ? "string" : keyword.EndsWith("Items", StringComparison.Ordinal) ? "array" : "number";
            var applies = group == "number"
                ? (o.Types.Contains("number") || o.Types.Contains("integer")) && (n.Types.Contains("number") || n.Types.Contains("integer"))
                : Has(o, n, group);
            if (!applies)
            {
                continue;
            }

            var before = o.Bounds.TryGetValue(keyword, out var oldBound) ? oldBound : (decimal?)null;
            var after = n.Bounds.TryGetValue(keyword, out var newBound) ? newBound : (decimal?)null;
            var lower = LowerBounds.Contains(keyword, StringComparer.Ordinal);
            var sign = lower ? 1 : -1;

            // What is breaking is a bound that rules out values the other schema allows: tighter in a request, looser in a response.
            var breaking = direction == Direction.Request
                ? after is not null && (before is null || (after - before) * sign > 0)
                : before is not null && (after is null || (after - before) * -sign > 0);
            if (breaking)
            {
                Report(
                    site,
                    direction == Direction.Request ? "request-bound-tightened" : "response-bound-loosened",
                    keyword,
                    $"{keyword} changed from {Show(before)} to {Show(after)}");
            }
        }
    }

    private static string Show(decimal? bound) => bound is null ? "none" : bound.Value.ToString(CultureInfo.InvariantCulture);

    private void CompareObjects(SchemaNode o, SchemaNode n, Direction direction, Site site)
    {
        if (direction == Direction.Request)
        {
            foreach (var (name, property) in o.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (n.Properties.TryGetValue(name, out var replacement))
                {
                    Compare(property, replacement, direction, site.Property(name));
                }
                else
                {
                    Report(site.Property(name), "request-property-removed", null, $"the request property {name} is gone");
                }
            }

            foreach (var name in n.Required.Except(o.Required, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                Report(site.Property(name), "request-property-made-required", null, $"the request property {name} is now required");
            }

            if (n.AdditionalProperties is not null)
            {
                Compare(o.AdditionalProperties ?? SchemaNode.Any, n.AdditionalProperties, direction, site.Value());
            }

            return;
        }

        foreach (var (name, property) in o.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (n.Properties.TryGetValue(name, out var replacement))
            {
                Compare(property, replacement, direction, site.Property(name));
            }
            else
            {
                Report(site.Property(name), "response-property-removed", null, $"the response property {name} is gone");
            }
        }

        foreach (var name in o.Required.Except(n.Required, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!(o.Properties.ContainsKey(name) && !n.Properties.ContainsKey(name)))
            {
                Report(site.Property(name), "response-property-made-optional", null, $"the response property {name} is no longer always there");
            }
        }

        if (o.AdditionalProperties is not null)
        {
            Compare(o.AdditionalProperties, n.AdditionalProperties ?? SchemaNode.Any, direction, site.Value());
        }
    }

    private void CompareUnions(SchemaNode o, SchemaNode n, Direction direction, Site site)
    {
        if (o.Alternatives is not null && n.Alternatives is not null && o.Composition != n.Composition)
        {
            Report(site, $"{Prefix(direction)}-composition-changed", null, $"{o.Composition} became {n.Composition}");
        }

        var before = Alternatives(o);
        var after = Alternatives(n);
        if (direction == Direction.Request)
        {
            for (var i = 0; i < before.Count; i++)
            {
                if (!after.Any(alternative => Compatible(before[i], alternative, direction, site)))
                {
                    Report(site.Alternative(i), "request-alternative-narrowed", null, $"a request may no longer send the alternative {i} ({Describe(Resolve(_old, before[i]))})");
                }
            }
        }
        else
        {
            for (var i = 0; i < after.Count; i++)
            {
                if (!before.Any(alternative => Compatible(alternative, after[i], direction, site)))
                {
                    Report(site.Alternative(i), "response-alternative-added", null, $"a response may now hold the alternative {i} ({Describe(Resolve(_new, after[i]))}), which a client may not handle");
                }
            }
        }
    }

    private static List<SchemaNode> Alternatives(SchemaNode node) =>
        node.Alternatives is { } alternatives ? [.. alternatives] : [node with { Nullable = false }];

    private bool Compatible(SchemaNode o, SchemaNode n, Direction direction, Site site)
    {
        var probe = new SchemaComparer(this);
        probe.Compare(o, n, direction, site);
        return probe._changes.Count == 0;
    }
}
