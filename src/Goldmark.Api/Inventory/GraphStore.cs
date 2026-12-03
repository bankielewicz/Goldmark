using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Goldmark.Api.Data;

namespace Goldmark.Api.Inventory;

/// <summary>A CI on screen 6. <c>Grouped</c>: reached only as a member of a group, so the graph draws its group instead.</summary>
internal sealed record GraphNode(Guid Id, string Name, string Type,
    [property: AllowedValues(LifecycleStates.Active, LifecycleStates.Retired)] string LifecycleState, int Hops, bool Grouped);

/// <summary>A relationship on screen 6: its hops are its farther end's; <c>Group</c> names the group it leads into, if any.</summary>
internal sealed record GraphRelationship(Guid Id, string Type, Guid From, Guid To, string? RedundancyGroup, int Hops, string? Group);

/// <summary>
/// More than <see cref="GraphQuery.GroupAbove"/> neighbours of one CI (<c>Hub</c>) sharing the walk's direction, the
/// relationship type and the CI type, drawn as one counted node (DEC-046 item 5); the walk doesn't go past them.
/// </summary>
internal sealed record GraphGroup(string Id, Guid Hub,
    [property: AllowedValues(RelationshipDirections.Dependencies, RelationshipDirections.Dependents)] string Direction, string RelationshipType,
    string CiType, int Hops, int Count, IReadOnlyList<Guid> Members);

/// <summary>
/// Screen 6's graph (US-40; DEC-046 items 4 and 5): every CI and relationship the table view lists, the groups,
/// how many things the graph draws at each hop (a CI drawn on its own, or a group, counts one; index 0 is the focus
/// CI), and whether the walk stopped at <see cref="GraphStore.MaxRelationships"/> before the depth asked for.
/// </summary>
internal sealed record GraphResult(Guid Focus, int Depth,
    [property: AllowedValues(GraphQuery.Both, RelationshipDirections.Dependencies, RelationshipDirections.Dependents)] string Direction, IReadOnlyList<GraphNode> Nodes,
    IReadOnlyList<GraphRelationship> Relationships, IReadOnlyList<GraphGroup> Groups, IReadOnlyList<int> CountsByHop, bool Truncated);

/// <summary>
/// The graph read's parameters (screen 6's address, <c>docs/integration/deep-links.md</c>): the focus CI, the depth
/// (1 to 6, 3 by default; item 10), the direction, the CI types and relationship types shown (all when none is
/// given), retired CIs (left out by default) and grouping (on by default; item 5's switch). <c>AsOf</c> is the past
/// moment to read the graph at (US-42, FR-IM-4; DEC-047), or null for now.
/// </summary>
internal sealed record GraphQuery(Guid Ci, int Depth, string Direction, IReadOnlyList<string> Types, IReadOnlyList<string> RelationshipTypes,
    bool Retired, bool Group, DateTime? AsOf = null)
{
    public const int DefaultDepth = 3;
    public const int MaxDepth = 6;

    /// <summary>More neighbours than this, of one CI with one direction, relationship type and CI type, become a group.</summary>
    public const int GroupAbove = 10;

    public const string Both = "both";

    public static readonly IReadOnlyList<string> Directions = [Both, RelationshipDirections.Dependencies, RelationshipDirections.Dependents];

    public bool WalksDependencies => Direction != RelationshipDirections.Dependents;

    public bool WalksDependents => Direction != RelationshipDirections.Dependencies;

    /// <summary>The query from the request, or the field errors (each parameter named once).</summary>
    public static (GraphQuery? Query, Dictionary<string, string[]> Errors) Parse(IQueryCollection query, IReadOnlyList<CiTypeInfo> types,
        IReadOnlyList<RelationshipTypeInfo> relationshipTypes)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var ci = Guid.Empty;
        if (query["ci"].ToString() is not { Length: > 0 } c)
        {
            errors["ci"] = ["Required"];
        }
        else if (!Guid.TryParseExact(c, "D", out ci))
        {
            errors["ci"] = ["InvalidId"];
        }

        var depth = DefaultDepth;
        if (query["depth"].ToString() is { Length: > 0 } d
            && (!int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out depth) || depth is < 1 or > MaxDepth))
        {
            errors["depth"] = ["InvalidDepth"];
        }

        var direction = query["direction"].ToString() is { Length: > 0 } dir ? dir : Both;
        if (!Directions.Contains(direction, StringComparer.Ordinal))
        {
            errors["direction"] = ["InvalidDirection"];
        }

        var typeNames = new List<string>();
        foreach (var name in query["type"])
        {
            if (CiTypeCatalog.Find(types, name) is { } type)
            {
                typeNames.Add(type.Name);
            }
            else
            {
                errors["type"] = ["UnknownType"];
            }
        }

        var relationshipTypeNames = new List<string>();
        foreach (var name in query["relationshipType"])
        {
            if (relationshipTypes.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)) is { } relationshipType)
            {
                relationshipTypeNames.Add(relationshipType.Name);
            }
            else
            {
                errors["relationshipType"] = ["UnknownRelationshipType"];
            }
        }

        var retired = Boolean(query, "retired", false, errors);
        var group = Boolean(query, "group", true, errors);
        return errors.Count > 0
            ? (null, errors)
            : (new GraphQuery(ci, depth, direction, [.. typeNames.Distinct(StringComparer.Ordinal)],
                [.. relationshipTypeNames.Distinct(StringComparer.Ordinal)], retired, group), errors);
    }

    /// <summary>The query as an export's audit entry records it (DEC-046 item 7); <c>asOf</c> only for an export of the past.</summary>
    public object Describe() => AsOf is { } moment
        ? new { depth = Depth, direction = Direction, types = Types, relationshipTypes = RelationshipTypes, retired = Retired, group = Group, asOf = Inventory.AsOf.Text(moment) }
        : new { depth = Depth, direction = Direction, types = Types, relationshipTypes = RelationshipTypes, retired = Retired, group = Group };

    private static bool Boolean(IQueryCollection query, string name, bool fallback, Dictionary<string, string[]> errors)
    {
        switch (query[name].ToString())
        {
            case "":
                return fallback;
            case "true":
                return true;
            case "false":
                return false;
            default:
                errors[name] = ["InvalidBoolean"];
                return fallback;
        }
    }
}

/// <summary>
/// Walks the relationships around a CI for screen 6 (US-40; DEC-046 items 4 and 5), hop by hop in batched queries
/// (FR-IM-3's alternative to one recursive CTE): the dependencies walk follows <c>UQ_Relationship (FromCiId, …)</c>
/// away from the focus CI, the dependents walk <c>IX_Relationship_ToCi</c>, and neither turns round. Each walk keeps its
/// own visited set, so a CI both walks reach is expanded by each in its direction; its hops are the fewer. At each hop
/// a CI's neighbours of one relationship type and CI type that the graph doesn't already draw or group become a group
/// when there are more than <see cref="GraphQuery.GroupAbove"/> of them, before the next hop, and a walk stops at a
/// group (its own or the other walk's). After the dependents walk, the other members of each redundancy group it
/// reached (same drawn dependent, same text under <see cref="RedundancyGroups"/>) come in at their true hop, one past
/// their dependent's, and are not expanded. A CI is drawn once, on its own or in one group (owner, 2026-11-05): at the
/// end a CI another path draws leaves its group, one two groups took stays in the first, an empty group goes, and a
/// relationship belongs to a group only as its hub's own relationship into it. Retired CIs (unless asked for) and CIs
/// or relationships of types not shown are left out, and the walk doesn't pass through them; the focus CI is always
/// shown. The walk stops before a hop that would take it past <see cref="MaxRelationships"/>, so every hop it returns
/// is complete.
/// </summary>
internal sealed class GraphStore(DbSession db)
{
    /// <summary>
    /// The most relationships one read returns (and an export holds), so a hub never makes the walk unbounded: the design
    /// target's CI count (NFR-PERF-1), which a CI's relationships of one type can't pass there (owner, 2026-10-25). An
    /// estate past it needs a server-paged table view, not a larger number.
    /// </summary>
    public const int MaxRelationships = 25_000;

    private const string HopSelect = """
        SELECT TOP (@take) r.Id, r.FromCiId, r.ToCiId, r.RelationshipTypeId, r.RedundancyGroup, c.CiTypeId AS FarTypeId,
            rt.Name AS RelationshipTypeName
        """;

    private const string HopColumns = HopSelect + """

        FROM cmdb.Relationship AS r
        JOIN cmdb.RelationshipType AS rt ON rt.Id = r.RelationshipTypeId
        """;

    // The same walk through the relationships in force at @at, past the CIs as they were then (US-42, FR-IM-4): one
    // ended since is walked, one added since is not, and a CI retired since is still a CI in use.
    private const string HopColumnsAsOf = AsOf.Declare + HopSelect
        + "\nFROM cmdb.Relationship" + AsOf.Clause + " AS r"
        + "\nJOIN cmdb.RelationshipType" + AsOf.Clause + " AS rt ON rt.Id = r.RelationshipTypeId";

    private const string FarCiAsOf = "\nJOIN cmdb.Ci" + AsOf.Clause + " AS c ON c.Id = ";

    private const string HopFilters = """

            AND (@relationshipTypes IS NULL OR r.RelationshipTypeId IN (SELECT CAST(value AS int) FROM OPENJSON(@relationshipTypes)))
            AND (@types IS NULL OR c.CiTypeId IN (SELECT CAST(value AS int) FROM OPENJSON(@types)))
            AND (@retired = 1 OR c.LifecycleState <> 'Retired')
        """;

    private const string DependenciesHopWhere = """

        WHERE r.TenantId = @tenant AND r.FromCiId IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON(@ids))
        """ + HopFilters + ";";

    private const string DependentsHopWhere = """

        WHERE r.TenantId = @tenant AND r.ToCiId IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON(@ids))
        """ + HopFilters + ";";

    private const string DependenciesHopSql = HopColumns + "\nJOIN cmdb.Ci AS c ON c.Id = r.ToCiId" + DependenciesHopWhere;

    private const string DependentsHopSql = HopColumns + "\nJOIN cmdb.Ci AS c ON c.Id = r.FromCiId" + DependentsHopWhere;

    private const string DependenciesHopAsOfSql = HopColumnsAsOf + FarCiAsOf + "r.ToCiId" + DependenciesHopWhere;

    private const string DependentsHopAsOfSql = HopColumnsAsOf + FarCiAsOf + "r.FromCiId" + DependentsHopWhere;

    /// <summary>The members read's page: the dependents' relationships in any redundancy group, after <c>@after</c>.</summary>
    private const int MembersPage = MaxRelationships;

    private const string MembersWhere = """

        WHERE r.TenantId = @tenant AND r.RedundancyGroup IS NOT NULL
            AND r.FromCiId IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON(@ids))
            AND (@after IS NULL OR r.Id > @after)
        """ + HopFilters + """

        ORDER BY r.Id;
        """;

    private const string MembersSql = HopColumns + "\nJOIN cmdb.Ci AS c ON c.Id = r.ToCiId" + MembersWhere;

    private const string MembersAsOfSql = HopColumnsAsOf + FarCiAsOf + "r.ToCiId" + MembersWhere;

    private const string NodeColumns = "SELECT c.Id, c.Name, c.CiTypeId, c.LifecycleState, t.Name AS TypeName";

    private const string NodeFilter = "\nWHERE c.TenantId = @tenant AND c.Id IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON(@ids));";

    private const string NodesSql = NodeColumns + "\nFROM cmdb.Ci AS c\nJOIN cmdb.CiType AS t ON t.Id = c.CiTypeId" + NodeFilter;

    private const string NodesAsOfSql = AsOf.Declare + NodeColumns
        + "\nFROM cmdb.Ci" + AsOf.Clause + " AS c\nJOIN cmdb.CiType" + AsOf.Clause + " AS t ON t.Id = c.CiTypeId" + NodeFilter;

    /// <summary>
    /// The graph, or null when the focus CI doesn't exist. The lists are the request's, read before the walk, and only
    /// resolve the filters' names: each type's name in the answer is read with the row that has it, so a type added and
    /// used after the lists were read has its name too.
    /// </summary>
    public async Task<GraphResult?> WalkAsync(GraphQuery query, IReadOnlyList<CiTypeInfo> types, IReadOnlyList<RelationshipTypeInfo> relationshipTypes)
    {
        var filter = new Filter(
            query.Types.Count == 0 ? null : JsonSerializer.Serialize(query.Types.Select(n => types.First(t => t.Name == n).Id)),
            query.RelationshipTypes.Count == 0 ? null : JsonSerializer.Serialize(query.RelationshipTypes.Select(n => relationshipTypes.First(r => r.Name == n).Id)),
            query.Retired, AsOf.Stamp(query.AsOf));
        var hops = new Dictionary<Guid, int> { [query.Ci] = 0 };
        var drawn = new HashSet<Guid> { query.Ci };
        var boxed = new HashSet<Guid>();
        var edges = new Dictionary<Guid, Edge>();
        var groups = new List<Group>();
        var walks = new List<Walk>();
        if (query.WalksDependencies)
        {
            walks.Add(new Walk(Forward: true, query.Ci));
        }

        if (query.WalksDependents)
        {
            walks.Add(new Walk(Forward: false, query.Ci));
        }

        var truncated = false;
        for (var hop = 1; hop <= query.Depth && !truncated && walks.Any(w => w.Frontier.Count > 0); hop++)
        {
            // This hop's additions, applied only if the hop fits under the limit. Both walks decide from the graph as the
            // hop began, so neither decision depends on which walk reads first.
            var newEdges = new Dictionary<Guid, Edge>();
            var readByDependents = new HashSet<Guid>();
            var newGroups = new List<Group>();
            var reached = new List<(Walk Walk, HashSet<Guid> Expanded, HashSet<Guid> Stopped)>();
            foreach (var walk in walks.Where(w => w.Frontier.Count > 0))
            {
                // Through a loop the hop reads again relationships the graph already holds: they don't count toward the
                // limit, so a full answer means new ones alone would pass it.
                var frontier = walk.Frontier.ToHashSet();
                var known = edges.Values.Concat(newEdges.Values).Count(e => frontier.Contains(walk.Near(e.Row)));
                var take = MaxRelationships - edges.Count - newEdges.Count + known + 1;
                var rows = await HopAsync(walk.Forward, walk.Frontier, filter, take);
                if (rows.Count >= take)
                {
                    truncated = true;
                    break;
                }

                var groupedKeys = new HashSet<(Guid Near, int RelationshipTypeId, int FarTypeId)>();
                if (query.Group)
                {
                    foreach (var g in rows.Where(r => Open(walk, walk.Far(r))).GroupBy(r => (walk.Near(r), r.RelationshipTypeId, r.FarTypeId)))
                    {
                        var members = g.Select(walk.Far).Distinct().ToList();
                        if (members.Count > GraphQuery.GroupAbove)
                        {
                            newGroups.Add(new Group(g.Key.Item1, walk.Forward, g.Key.RelationshipTypeId, g.Key.FarTypeId, hop, members));
                            groupedKeys.Add(g.Key);
                        }
                    }
                }

                // A CI in a group, or put in one now, stops the walk; one the graph draws is expanded in this direction too.
                var expanded = new HashSet<Guid>();
                var stopped = new HashSet<Guid>();
                foreach (var row in rows)
                {
                    if (!edges.ContainsKey(row.Id))
                    {
                        newEdges.TryAdd(row.Id, new Edge(row, Dependents: !walk.Forward));
                    }

                    // The dependents walk reached its dependent through it, whichever walk recorded it first (item 4).
                    if (!walk.Forward)
                    {
                        readByDependents.Add(row.Id);
                    }

                    var far = walk.Far(row);
                    if (!walk.Visited.Contains(far))
                    {
                        var stops = !drawn.Contains(far)
                            && (boxed.Contains(far) || groupedKeys.Contains((walk.Near(row), row.RelationshipTypeId, row.FarTypeId)));
                        (stops ? stopped : expanded).Add(far);
                    }
                }

                reached.Add((walk, expanded, stopped));
            }

            if (truncated || edges.Count + newEdges.Count > MaxRelationships)
            {
                truncated = true;
                break;
            }

            foreach (var (id, edge) in newEdges)
            {
                edges[id] = edge;
            }

            foreach (var id in readByDependents)
            {
                edges[id] = edges[id] with { Dependents = true };
            }

            groups.AddRange(newGroups);
            foreach (var group in newGroups)
            {
                boxed.UnionWith(group.Members);
            }

            foreach (var (walk, expanded, stopped) in reached)
            {
                foreach (var ci in expanded.Concat(stopped))
                {
                    walk.Visited.Add(ci);
                    hops[ci] = Math.Min(hops.GetValueOrDefault(ci, int.MaxValue), hop);
                }

                drawn.UnionWith(expanded);
                walk.Frontier = [.. expanded];
            }
        }

        if (!truncated && query.WalksDependents)
        {
            truncated = !await AddRedundancyMembersAsync(edges, hops, drawn, filter);
        }

        var nodes = await NodesAsync(hops.Keys, filter.AsOf);
        if (!nodes.ContainsKey(query.Ci))
        {
            return null;
        }

        // A group's members are nodes and its relationships are among the graph's, so their rows name its types.
        var typeNames = new Dictionary<int, string>();
        foreach (var node in nodes.Values)
        {
            typeNames[node.CiTypeId] = node.TypeName;
        }

        var relationshipTypeNames = new Dictionary<int, string>();
        foreach (var edge in edges.Values)
        {
            relationshipTypeNames[edge.Row.RelationshipTypeId] = edge.Row.RelationshipTypeName;
        }

        // The groups as drawn: a CI another path draws leaves its group, one two groups took stays in the first (in a
        // fixed order: hop, dependencies first, hub, relationship type, CI type), and an empty group goes.
        var final = new List<(Group Group, string Id, List<Guid> Members)>();
        var groupOf = new Dictionary<Guid, (Group Group, string Id)>();
        foreach (var group in groups.OrderBy(g => g.Hops).ThenBy(g => g.Forward ? 0 : 1).ThenBy(g => g.Hub)
            .ThenBy(g => g.RelationshipTypeId).ThenBy(g => g.CiTypeId))
        {
            var members = group.Members.Where(m => !drawn.Contains(m) && !groupOf.ContainsKey(m)).ToList();
            if (members.Count > 0)
            {
                var id = $"g{final.Count + 1}";
                final.Add((group, id, members));
                foreach (var member in members)
                {
                    groupOf[member] = (group, id);
                }
            }
        }

        // A relationship is a group's line only as the hub's own relationship of the group's type into it.
        string? GroupOf(HopRow row) =>
            groupOf.TryGetValue(row.ToCiId, out var into) && into.Group.Forward && into.Group.Hub == row.FromCiId
                && into.Group.RelationshipTypeId == row.RelationshipTypeId ? into.Id
            : groupOf.TryGetValue(row.FromCiId, out var from) && !from.Group.Forward && from.Group.Hub == row.ToCiId
                && from.Group.RelationshipTypeId == row.RelationshipTypeId ? from.Id
            : null;

        // Each drawn CI and each group counts once, at its hop.
        var counts = new int[hops.Values.Concat(final.Select(g => g.Group.Hops)).Max() + 1];
        foreach (var (ci, hop) in hops)
        {
            if (drawn.Contains(ci))
            {
                counts[hop]++;
            }
        }

        foreach (var (group, _, _) in final)
        {
            counts[group.Hops]++;
        }

        return new GraphResult(query.Ci, query.Depth, query.Direction,
            [.. hops.Select(h => (Node: nodes[h.Key], Hops: h.Value))
                .OrderBy(n => n.Hops).ThenBy(n => n.Node.Name, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Node.Id)
                .Select(n => new GraphNode(n.Node.Id, n.Node.Name, n.Node.TypeName, n.Node.LifecycleState, n.Hops, !drawn.Contains(n.Node.Id)))],
            [.. edges.Values.Select(e => new GraphRelationship(e.Row.Id, e.Row.RelationshipTypeName, e.Row.FromCiId, e.Row.ToCiId,
                    e.Row.RedundancyGroup, Math.Max(hops[e.Row.FromCiId], hops[e.Row.ToCiId]), GroupOf(e.Row)))
                .OrderBy(r => r.Hops).ThenBy(r => r.Type, StringComparer.Ordinal).ThenBy(r => r.Id)],
            [.. final.Select(f => new GraphGroup(f.Id, f.Group.Hub,
                f.Group.Forward ? RelationshipDirections.Dependencies : RelationshipDirections.Dependents,
                relationshipTypeNames[f.Group.RelationshipTypeId], typeNames[f.Group.CiTypeId], f.Group.Hops, f.Members.Count, f.Members))],
            counts, truncated);

        // New to the walk, and neither drawn nor in a group when the hop began: only these can form a group.
        bool Open(Walk walk, Guid ci) => !walk.Visited.Contains(ci) && !drawn.Contains(ci) && !boxed.Contains(ci);
    }

    /// <summary>
    /// DEC-046 item 4: for each relationship the dependents walk reached a drawn dependent through that has a redundancy
    /// group, the dependent's other relationships in the same group, with their far ends at one hop past the dependent,
    /// drawn (one that was in a group leaves it), also when the graph already holds the relationship (a loop: owner,
    /// 2026-11-15). False when they would take the graph past the limit; nothing is added then. The dependents'
    /// relationships in any group are read page by page, so those already in the graph and those in other groups never
    /// count toward the limit (the texts are matched here, not in SQL).
    /// </summary>
    private async Task<bool> AddRedundancyMembersAsync(Dictionary<Guid, Edge> edges, Dictionary<Guid, int> hops, HashSet<Guid> drawn, Filter filter)
    {
        var reachedThrough = edges.Values.Where(e => e.Dependents && drawn.Contains(e.Row.FromCiId) && e.Row.RedundancyGroup is not null).ToList();
        if (reachedThrough.Count == 0)
        {
            return true;
        }

        // Each dependent's group texts in a set under RedundancyGroups.Comparer: a member row is one lookup, so the pass
        // stays linear however many groups a dependent has.
        var groupsOf = new Dictionary<Guid, HashSet<string>>();
        foreach (var edge in reachedThrough)
        {
            if (!groupsOf.TryGetValue(edge.Row.FromCiId, out var texts))
            {
                groupsOf[edge.Row.FromCiId] = texts = new HashSet<string>(RedundancyGroups.Comparer);
            }

            texts.Add(edge.Row.RedundancyGroup!);
        }

        var dependents = groupsOf.Keys.ToList();
        var members = new List<HopRow>();
        var held = new List<HopRow>();
        Guid? after = null;
        while (true)
        {
            var rows = await MembersAsync(dependents, filter, after);
            foreach (var row in rows.Where(r => r.RedundancyGroup is not null && groupsOf[r.FromCiId].Contains(r.RedundancyGroup)))
            {
                (edges.ContainsKey(row.Id) ? held : members).Add(row);
            }

            if (edges.Count + members.Count > MaxRelationships)
            {
                return false;
            }

            if (rows.Count < MembersPage)
            {
                break;
            }

            after = rows[^1].Id;
        }

        foreach (var row in members.Concat(held))
        {
            edges.TryAdd(row.Id, new Edge(row, Dependents: false));
            hops[row.ToCiId] = Math.Min(hops.GetValueOrDefault(row.ToCiId, int.MaxValue), hops[row.FromCiId] + 1);
            drawn.Add(row.ToCiId);
        }

        return true;
    }

    private async Task<IReadOnlyList<HopRow>> HopAsync(bool forward, IReadOnlyList<Guid> frontier, Filter filter, int take)
    {
        var parameters = Parameters(frontier, filter, take);
        return (forward, filter.AsOf is null) switch
        {
            (true, true) => await db.QueryAsync<HopRow>(DependenciesHopSql, parameters),
            (false, true) => await db.QueryAsync<HopRow>(DependentsHopSql, parameters),
            (true, false) => await db.QueryAsync<HopRow>(DependenciesHopAsOfSql, parameters),
            (false, false) => await db.QueryAsync<HopRow>(DependentsHopAsOfSql, parameters),
        };
    }

    private Task<IReadOnlyList<HopRow>> MembersAsync(IReadOnlyList<Guid> dependents, Filter filter, Guid? after)
    {
        var parameters = new
        {
            asOf = filter.AsOf,
            take = MembersPage,
            tenant = Tenants.Default,
            ids = JsonSerializer.Serialize(dependents.Select(i => i.ToString("D"))),
            types = filter.TypeIds,
            relationshipTypes = filter.RelationshipTypeIds,
            retired = filter.Retired,
            after,
        };
        return filter.AsOf is null ? db.QueryAsync<HopRow>(MembersSql, parameters) : db.QueryAsync<HopRow>(MembersAsOfSql, parameters);
    }

    private async Task<Dictionary<Guid, NodeRow>> NodesAsync(IEnumerable<Guid> ids, string? asOf)
    {
        var parameters = new { asOf, tenant = Tenants.Default, ids = JsonSerializer.Serialize(ids.Select(i => i.ToString("D"))) };
        return (asOf is null ? await db.QueryAsync<NodeRow>(NodesSql, parameters) : await db.QueryAsync<NodeRow>(NodesAsOfSql, parameters))
            .ToDictionary(n => n.Id);
    }

    private static object Parameters(IReadOnlyList<Guid> ids, Filter filter, int take) => new
    {
        asOf = filter.AsOf,
        take,
        tenant = Tenants.Default,
        ids = JsonSerializer.Serialize(ids.Select(i => i.ToString("D"))),
        types = filter.TypeIds,
        relationshipTypes = filter.RelationshipTypeIds,
        retired = filter.Retired,
    };

    private sealed record Filter(string? TypeIds, string? RelationshipTypeIds, bool Retired, string? AsOf);

    /// <summary>One walk's state: which way it goes, the CIs it has reached and the ones it expands at the next hop.</summary>
    private sealed record Walk(bool Forward, Guid Focus)
    {
        public HashSet<Guid> Visited { get; } = [Focus];

        public List<Guid> Frontier { get; set; } = [Focus];

        public Guid Near(HopRow row) => Forward ? row.FromCiId : row.ToCiId;

        public Guid Far(HopRow row) => Forward ? row.ToCiId : row.FromCiId;
    }

    private sealed record Edge(HopRow Row, bool Dependents);

    /// <summary>A group as the walk formed it: its hub, its direction, the relationship type and CI type, the CIs it took.</summary>
    private sealed record Group(Guid Hub, bool Forward, int RelationshipTypeId, int CiTypeId, int Hops, IReadOnlyList<Guid> Members);

    private sealed record HopRow(Guid Id, Guid FromCiId, Guid ToCiId, int RelationshipTypeId, string? RedundancyGroup, int FarTypeId, string RelationshipTypeName);

    private sealed record NodeRow(Guid Id, string Name, int CiTypeId, string LifecycleState, string TypeName);
}
