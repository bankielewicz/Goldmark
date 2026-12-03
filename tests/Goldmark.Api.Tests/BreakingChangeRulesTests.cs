using static Goldmark.Api.Tests.Infrastructure.BreakingChangeDocuments;

namespace Goldmark.Api.Tests;

/// <summary>
/// What counts as a breaking change between two OpenAPI documents (US-54, DEC-048 item 3): each rule, breaking and not,
/// for operations, parameters, bodies, responses, security and schemas, and how schemas are compared through
/// <c>$ref</c>.
/// </summary>
public sealed class BreakingChangeRulesTests
{
    private const string Text = "{'type':'string'}";
    private const string Number = "{'type':'integer'}";

    private static string Obj(string properties, string required = "") =>
        "{'type':'object','properties':" + properties + (required.Length == 0 ? "" : ",'required':[" + required + "]") + "}";

    private static string[] Split(string ids) => ids.Length == 0 ? [] : ids.Split(';');

    public static TheoryData<string, string, string> ResponseSchemaChanges => new()
    {
        // breaking
        { Obj("{'a':" + Text + ",'b':" + Text + "}"), Obj("{'a':" + Text + "}"), "response-property-removed $.b" },
        { Obj("{'a':" + Text + "}", "'a'"), Obj("{'a':" + Text + "}"), "response-property-made-optional $.a" },
        { Obj("{'a':" + Text + "}", "'a'"), Obj("{}"), "response-property-removed $.a" },
        { Text, "{'type':['null','string']}", "response-made-nullable $" },
        { Obj("{'a':" + Text + "}"), Obj("{'a':{'oneOf':[{'type':'null'},{'type':'string'}]}}"), "response-made-nullable $.a" },
        { Text, Number, "response-type-changed $" },
        { Number, "{'type':'number'}", "response-type-changed $" },
        { "{'type':'string','format':'uuid'}", "{'type':'string','format':'date'}", "response-format-changed $#format" },
        { "{'type':'string','format':'uuid'}", Text, "response-format-changed $#format" },
        { "{'type':'string','enum':['a']}", "{'type':'string','enum':['a','b']}", "response-enum-value-added $#enum='b'" },
        { "{'type':'string','enum':['a']}", Text, "response-enum-removed $#enum" },
        { "{'type':'integer','maximum':10}", "{'type':'integer','maximum':20}", "response-bound-loosened $#maximum" },
        { "{'type':'integer','maximum':10}", Number, "response-bound-loosened $#maximum" },
        { "{'type':'integer','minimum':5}", "{'type':'integer','minimum':1}", "response-bound-loosened $#minimum" },
        { "{'type':'string','maxLength':5}", "{'type':'string','maxLength':6}", "response-bound-loosened $#maxLength" },
        { "{'type':'array','minItems':2,'items':" + Text + "}", "{'type':'array','items':" + Text + "}", "response-bound-loosened $#minItems" },
        { "{'type':'array','items':" + Text + "}", "{'type':'array','items':" + Number + "}", "response-type-changed $[]" },
        { Obj("{'a':{'type':'array','items':" + Obj("{'b':" + Text + "}") + "}}"), Obj("{'a':{'type':'array','items':" + Obj("{}") + "}}"), "response-property-removed $.a[].b" },
        { "{'type':'object','additionalProperties':" + Text + "}", "{'type':'object','additionalProperties':" + Number + "}", "response-type-changed ${}" },
        { "{'type':'object','additionalProperties':" + Text + "}", "{'type':'object'}", "response-type-changed ${}" },
        { "{'anyOf':[" + Text + "," + Number + "]}", "{'anyOf':[" + Text + "," + Number + ",{'type':'boolean'}]}", "response-alternative-added $@2" },
        { "{'anyOf':[" + Text + "," + Number + "]}", "{'oneOf':[" + Text + "," + Number + "]}", "response-composition-changed $" },
        { Text, "{'oneOf':[" + Text + "," + Number + "]}", "response-alternative-added $@1" },
        { "{'type':'object','properties':{'a':" + Text + "}}", "{'type':'object','properties':{'a':" + Text + "},'required':['b']}", "" },

        // not breaking
        { Obj("{'a':" + Text + "}"), Obj("{'a':" + Text + ",'b':" + Text + "}"), "" },
        { Obj("{'a':" + Text + "}"), Obj("{'a':" + Text + ",'b':" + Text + "}", "'b'"), "" },
        { Obj("{'a':" + Text + "}"), Obj("{'a':" + Text + "}", "'a'"), "" },
        { "{'type':['null','string']}", Text, "" },
        { "{'type':'string','enum':['a','b']}", "{'type':'string','enum':['a']}", "" },
        { Text, "{'type':'string','enum':['a']}", "" },
        { Text, "{'type':'string','format':'uuid'}", "" },
        { Number, "{'type':'integer','format':'int32'}", "" },
        { "{'type':'number'}", Number, "" },
        { "{'type':'integer','maximum':10}", "{'type':'integer','maximum':5}", "" },
        { Number, "{'type':'integer','maximum':5,'minimum':1}", "" },
        { "{'type':'integer','default':1}", "{'type':'integer','default':2}", "" },
        { "{'type':'object','additionalProperties':" + Text + "}", "{'type':'object','additionalProperties':{'type':'string','enum':['a']}}", "" },
        { "{'anyOf':[" + Text + "," + Number + "]}", "{'anyOf':[" + Text + "]}", "" },
        { "{'anyOf':[" + Text + "," + Number + "]}", "{'anyOf':[" + Number + "," + Text + "]}", "" },
        { "{'type':'string','description':'one'}", "{'type':'string','description':'two','x-note':1,'example':'a','deprecated':true}", "" },
        { "{'type':'integer','maximum':10.5}", "{'type':'integer','maximum':10.50}", "" },
    };

    public static TheoryData<string, string, string> RequestSchemaChanges => new()
    {
        // breaking
        { Obj("{'a':" + Text + ",'b':" + Text + "}"), Obj("{'a':" + Text + "}"), "request-property-removed $.b" },
        { Obj("{'a':" + Text + "}"), Obj("{'a':" + Text + "}", "'a'"), "request-property-made-required $.a" },
        { Obj("{'a':" + Text + "}"), Obj("{'a':" + Text + ",'b':" + Text + "}", "'b'"), "request-property-made-required $.b" },
        { "{'type':['null','string']}", Text, "request-nullable-removed $" },
        { Text, Number, "request-type-changed $" },
        { "{'type':['string','integer']}", Text, "request-type-changed $" },
        { Text, "{'type':'string','format':'uuid'}", "request-format-changed $#format" },
        { "{'type':'string','format':'uuid'}", "{'type':'string','format':'date'}", "request-format-changed $#format" },
        { "{'type':'string','enum':['a','b']}", "{'type':'string','enum':['a']}", "request-enum-value-removed $#enum='b'" },
        { Text, "{'type':'string','enum':['a']}", "request-enum-added $#enum" },
        { Number, "{'type':'integer','maximum':10}", "request-bound-tightened $#maximum" },
        { "{'type':'integer','maximum':10}", "{'type':'integer','maximum':5}", "request-bound-tightened $#maximum" },
        { "{'type':'integer','minimum':1}", "{'type':'integer','minimum':5}", "request-bound-tightened $#minimum" },
        { Text, "{'type':'string','maxLength':5}", "request-bound-tightened $#maxLength" },
        { "{'type':'array','items':" + Text + "}", "{'type':'array','maxItems':3,'items':" + Text + "}", "request-bound-tightened $#maxItems" },
        { "{'type':'integer','default':1}", "{'type':'integer','default':2}", "request-default-changed $#default" },
        { Number, "{'type':'integer','default':2}", "request-default-changed $#default" },
        { "{'type':'integer','default':2}", Number, "request-default-changed $#default" },
        { "{'type':'array','items':" + Text + "}", "{'type':'array','items':" + Number + "}", "request-type-changed $[]" },
        { "{'type':'object','additionalProperties':" + Text + "}", "{'type':'object','additionalProperties':" + Number + "}", "request-type-changed ${}" },
        { "{'type':'object'}", "{'type':'object','additionalProperties':" + Text + "}", "request-type-changed ${}" },
        { "{'anyOf':[" + Text + "," + Number + "]}", "{'anyOf':[" + Text + "]}", "request-alternative-narrowed $@1" },
        { "{'anyOf':[" + Text + "," + Number + "]}", "{'oneOf':[" + Text + "," + Number + "]}", "request-composition-changed $" },
        { "{'oneOf':[" + Text + "," + Number + "]}", Text, "request-alternative-narrowed $@1" },

        // not breaking
        { Obj("{'a':" + Text + "}"), Obj("{'a':" + Text + ",'b':" + Text + "}"), "" },
        { Obj("{'a':" + Text + "}", "'a'"), Obj("{'a':" + Text + "}"), "" },
        { Text, "{'type':['null','string']}", "" },
        { "{'type':'string','enum':['a']}", "{'type':'string','enum':['a','b']}", "" },
        { "{'type':'string','enum':['a']}", Text, "" },
        { "{'type':'string','format':'uuid'}", Text, "" },
        { Number, "{'type':'number'}", "" },
        { "{'type':'integer','maximum':5}", "{'type':'integer','maximum':10}", "" },
        { "{'type':'integer','maximum':5}", Number, "" },
        { "{'type':'integer','minimum':5}", "{'type':'integer','minimum':1}", "" },
        { "{'type':'object','additionalProperties':{'type':'string','enum':['a']}}", "{'type':'object','additionalProperties':" + Text + "}", "" },
        { "{'type':'object','additionalProperties':" + Text + "}", "{'type':'object'}", "" },
        { "{'anyOf':[" + Text + "]}", "{'anyOf':[" + Text + "," + Number + "]}", "" },
        { "{'type':'integer','maximum':10}", "{'type':'integer','maximum':10,'description':'more','x-note':1}", "" },
    };

    [Theory]
    [MemberData(nameof(ResponseSchemaChanges))]
    public void A_response_schema_change_is_breaking_only_when_a_client_could_meet_a_value_it_didnt_expect(string before, string after, string expected) =>
        Assert.Equal(At(ResponseAnchor, Split(Q(expected))), Ids(WithResponse(Q(before)), WithResponse(Q(after))));

    [Theory]
    [MemberData(nameof(RequestSchemaChanges))]
    public void A_request_schema_change_is_breaking_only_when_a_client_could_no_longer_send_what_it_sent(string before, string after, string expected) =>
        Assert.Equal(At(RequestAnchor, Split(Q(expected))), Ids(WithBody(Q(before)), WithBody(Q(after))));

    [Theory]
    [InlineData("{'type':'integer','maximum':10}", "{'type':'integer','maximum':5}", "request-bound-tightened $#maximum")]
    [InlineData("{'type':'integer','default':1}", "{'type':'integer','default':2}", "request-default-changed $#default")]
    [InlineData("{'type':'integer'}", "{'type':'string'}", "request-type-changed $")]
    [InlineData("{'type':'integer','maximum':5}", "{'type':'integer','maximum':10}", "")]
    public void A_parameters_schema_is_compared_as_a_request(string before, string after, string expected) =>
        Assert.Equal(At("GET /items query:limit", Split(Q(expected))), Ids(WithParameter(Q(before)), WithParameter(Q(after))));

    [Fact]
    public void A_schema_is_compared_through_its_references_by_what_it_holds_not_by_name()
    {
        var before = WithResponse("{'$ref':'#/components/schemas/Old'}", "{'Old':" + Q(Obj("{'a':" + Text + "}")) + "}");
        var renamed = WithResponse("{'$ref':'#/components/schemas/New'}", "{'New':" + Q(Obj("{'a':" + Text + "}")) + "}");
        var inline = WithResponse(Q(Obj("{'a':" + Text + "}")));
        var changed = WithResponse("{'$ref':'#/components/schemas/New'}", "{'New':" + Q(Obj("{'b':" + Text + "}")) + "}");

        Assert.Empty(Ids(before, renamed));
        Assert.Empty(Ids(before, inline));
        Assert.Empty(Ids(inline, before));
        Assert.Equal(["response-property-removed schema:New $.a"], Ids(before, changed));
        Assert.Equal([$"response-property-removed {ResponseAnchor} $.a"], Ids(WithResponse("{'$ref':'#/components/schemas/Old'}", "{'Old':" + Q(Obj("{'a':" + Text + "}")) + "}"), WithResponse(Q(Obj("{}")))));
    }

    [Fact]
    public void A_schema_that_refers_to_itself_is_compared_once_and_a_change_inside_the_loop_is_found()
    {
        string Node(string value) => "{'Node':{'type':'object','properties':{'value':" + value + ",'next':{'$ref':'#/components/schemas/Node'},'all':{'type':'array','items':{'$ref':'#/components/schemas/Node'}}}}}";

        Assert.Empty(Ids(WithResponse("{'$ref':'#/components/schemas/Node'}", Q(Node(Text))), WithResponse("{'$ref':'#/components/schemas/Node'}", Q(Node(Text)))));
        Assert.Equal(
            ["response-type-changed schema:Node $.value"],
            Ids(WithResponse("{'$ref':'#/components/schemas/Node'}", Q(Node(Text))), WithResponse("{'$ref':'#/components/schemas/Node'}", Q(Node(Number)))));
        Assert.Equal(
            ["request-type-changed schema:Node $.value"],
            Ids(WithBody("{'$ref':'#/components/schemas/Node'}", Q(Node(Text))), WithBody("{'$ref':'#/components/schemas/Node'}", Q(Node(Number)))));
    }

    [Fact]
    public void A_reference_made_nullable_at_one_site_is_found_even_when_the_component_was_compared_at_another()
    {
        const string Person = "{'Person':{'type':'object','properties':{'name':{'type':'string'}}}}";
        const string Plain = "{'$ref':'#/components/schemas/Person'}";
        const string Nullable = "{'oneOf':[{'type':'null'},{'$ref':'#/components/schemas/Person'}]}";
        string Both(string created, string revoked) => Q(Obj("{'createdBy':" + created + ",'revokedBy':" + revoked + "}"));

        Assert.Equal(
            At(ResponseAnchor, "response-made-nullable $.revokedBy"),
            Ids(WithResponse(Both(Plain, Plain), Q(Person)), WithResponse(Both(Plain, Nullable), Q(Person))));
        Assert.Equal(
            At(RequestAnchor, "request-nullable-removed $.revokedBy"),
            Ids(WithBody(Both(Plain, Nullable), Q(Person)), WithBody(Both(Plain, Plain), Q(Person))));
        Assert.Empty(Ids(WithResponse(Both(Nullable, Nullable), Q(Person)), WithResponse(Both(Nullable, Nullable), Q(Person))));
    }

    [Fact]
    public void A_reference_inside_a_loop_made_nullable_is_found()
    {
        string Node(string next) => "{'Node':{'type':'object','properties':{'value':{'type':'string'},'next':" + next + "}}}";
        const string Plain = "{'$ref':'#/components/schemas/Node'}";
        const string Nullable = "{'oneOf':[{'type':'null'},{'$ref':'#/components/schemas/Node'}]}";

        Assert.Equal(
            ["response-made-nullable schema:Node $.next"],
            Ids(WithResponse(Plain, Q(Node(Plain))), WithResponse(Plain, Q(Node(Nullable)))));
    }

    [Fact]
    public void Two_mutually_referring_unions_are_compared_without_end()
    {
        const string Components = "{'A':{'oneOf':[{'type':'null'},{'$ref':'#/components/schemas/B'}]},'B':{'type':'object','properties':{'back':{'$ref':'#/components/schemas/A'},'x':{'type':'string'}}}}";
        var document = WithResponse("{'$ref':'#/components/schemas/A'}", Q(Components));

        Assert.Empty(Ids(document, document));
        Assert.Equal(
            ["response-property-removed schema:B $.x"],
            Ids(document, WithResponse("{'$ref':'#/components/schemas/A'}", Q(Components.Replace(",'x':{'type':'string'}", "", StringComparison.Ordinal)))));
    }

    [Fact]
    public void A_union_is_matched_by_what_each_alternative_holds_even_when_the_order_or_the_names_change()
    {
        string Union(string first, string second) => "{'oneOf':[{'$ref':'#/components/schemas/" + first + "'},{'$ref':'#/components/schemas/" + second + "'}]}";
        const string Schemas = "{'A':{'type':'object','properties':{'a':{'type':'string'}}},'B':{'type':'object','properties':{'b':{'type':'string'}}}}";
        const string Renamed = "{'X':{'type':'object','properties':{'b':{'type':'string'}}},'Y':{'type':'object','properties':{'a':{'type':'string'}}}}";

        Assert.Empty(Ids(WithResponse(Q(Union("A", "B")), Q(Schemas)), WithResponse(Q(Union("X", "Y")), Q(Renamed))));
        Assert.Equal(
            At(ResponseAnchor, "response-alternative-added $@1"),
            Ids(WithResponse(Q(Union("A", "B")), Q(Schemas)), WithResponse(Q(Union("X", "Y")), Q(Renamed.Replace("'a':", "'z':", StringComparison.Ordinal)))));
    }

    [Fact]
    public void A_component_a_dozen_operations_share_is_one_finding_named_by_the_component()
    {
        string Shared(string property) => "{'Problem':{'type':'object','properties':{'code':" + Text + ",'" + property + "':" + Text + "}}}";
        string Many(string schemas)
        {
            var paths = string.Join(',', Enumerable.Range(0, 12).Select(i => $"'/items/{i}':{{'get':" + Operation(Ok("{'$ref':'#/components/schemas/Problem'}")) + "}"));
            return Document("{" + paths + "}", schemas);
        }

        var ids = Ids(Many(Q(Shared("detail"))), Many(Q(Shared("other"))));

        Assert.Equal(["response-property-removed schema:Problem $.detail"], ids);
    }

    [Fact]
    public void A_removed_operation_or_one_whose_method_or_path_changed_is_breaking()
    {
        var both = Document("{'/items':{'get':" + Operation(Ok(Q(Text))) + ",'delete':" + Operation("{'204':{'description':'gone'}}") + "},'/other':{'get':" + Operation(Ok(Q(Text))) + "}}");
        var withoutOther = Document("{'/items':{'get':" + Operation(Ok(Q(Text))) + ",'delete':" + Operation("{'204':{'description':'gone'}}") + "}}");
        var withoutDelete = Document("{'/items':{'get':" + Operation(Ok(Q(Text))) + "},'/other':{'get':" + Operation(Ok(Q(Text))) + "}}");
        var moved = Document("{'/items':{'get':" + Operation(Ok(Q(Text))) + ",'delete':" + Operation("{'204':{'description':'gone'}}") + "},'/others':{'get':" + Operation(Ok(Q(Text))) + "}}");
        var posted = Document("{'/items':{'get':" + Operation(Ok(Q(Text))) + ",'post':" + Operation("{'204':{'description':'gone'}}") + "},'/other':{'get':" + Operation(Ok(Q(Text))) + "}}");

        Assert.Equal(["operation-removed GET /other"], Ids(both, withoutOther));
        Assert.Equal(["operation-removed DELETE /items"], Ids(both, withoutDelete));
        Assert.Equal(["operation-removed GET /other"], Ids(both, moved));
        Assert.Equal(["operation-removed DELETE /items"], Ids(both, posted));
        Assert.Empty(Ids(withoutOther, both));
    }

    [Fact]
    public void A_changed_or_removed_operationId_is_breaking_and_a_new_one_is_not()
    {
        string With(string? id) => Document(Paths(Route, "get", Operation(Ok(Q(Text)), operationId: id)));

        Assert.Equal(["operation-id-changed GET /items"], Ids(With("listItems"), With("getItems")));
        Assert.Equal(["operation-id-changed GET /items"], Ids(With("listItems"), With(null)));
        Assert.Empty(Ids(With(null), With("listItems")));
        Assert.Empty(Ids(With("listItems"), With("listItems")));
    }

    [Fact]
    public void A_parameter_removed_made_required_or_added_as_required_is_breaking()
    {
        string With(string parameters) => Document(Paths(Route, "get", Operation(Ok(Q(Text)), parameters: Q(parameters))));
        const string Limit = "{'name':'limit','in':'query','schema':{'type':'integer'}}";
        const string RequiredLimit = "{'name':'limit','in':'query','required':true,'schema':{'type':'integer'}}";
        const string Search = "{'name':'q','in':'query','schema':{'type':'string'}}";
        const string RequiredSearch = "{'name':'q','in':'query','required':true,'schema':{'type':'string'}}";

        Assert.Equal(["parameter-removed GET /items query:limit"], Ids(With("[" + Limit + "]"), With("[]")));
        Assert.Equal(["parameter-made-required GET /items query:limit"], Ids(With("[" + Limit + "]"), With("[" + RequiredLimit + "]")));
        Assert.Equal(["parameter-added-required GET /items query:q"], Ids(With("[" + Limit + "]"), With("[" + Limit + "," + RequiredSearch + "]")));
        Assert.Empty(Ids(With("[" + Limit + "]"), With("[" + Limit + "," + Search + "]")));
        Assert.Empty(Ids(With("[" + RequiredLimit + "]"), With("[" + Limit + "]")));
        Assert.Empty(Ids(With("[" + Limit + "," + Search + "]"), With("[" + Search + "," + Limit + "]")));
    }

    [Fact]
    public void A_parameter_is_named_by_its_place_and_name_and_a_header_ignores_case()
    {
        string With(string parameters) => Document(Paths(Route, "get", Operation(Ok(Q(Text)), parameters: Q(parameters))));

        Assert.Empty(Ids(With("[{'name':'If-Match','in':'header','required':true,'schema':{'type':'string'}}]"), With("[{'name':'if-match','in':'header','required':true,'schema':{'type':'string'}}]")));
        Assert.Equal(
            ["parameter-removed GET /items header:If-Match"],
            Ids(With("[{'name':'If-Match','in':'header','schema':{'type':'string'}}]"), With("[{'name':'If-Match','in':'query','schema':{'type':'string'}}]")));
    }

    [Fact]
    public void A_request_body_made_required_removed_or_added_as_required_is_breaking()
    {
        string With(string? body) => Document(Paths(Route, "post", Operation(Ok(Q(Text)), requestBody: body is null ? null : Q(body))));
        var optional = Body(Text, required: false);
        var required = Body(Text);

        Assert.Equal(["request-body-added-required POST /items"], Ids(With(null), With(required)));
        Assert.Equal(["request-body-made-required POST /items"], Ids(With(optional), With(required)));
        Assert.Equal(["request-body-removed POST /items"], Ids(With(required), With(null)));
        Assert.Empty(Ids(With(null), With(optional)));
        Assert.Empty(Ids(With(required), With(optional)));
    }

    [Fact]
    public void A_request_media_type_removed_is_breaking_and_one_added_is_not()
    {
        string With(string content) => Document(Paths(Route, "patch", Operation(Ok(Q(Text)), requestBody: Q("{'required':true,'content':" + content + "}"))));
        const string Json = "'application/json':{'schema':{'type':'object'}}";
        const string Patch = "'application/merge-patch+json':{'schema':{'type':'object'}}";

        Assert.Equal(["request-media-type-removed PATCH /items request application/merge-patch+json"], Ids(With("{" + Json + "," + Patch + "}"), With("{" + Json + "}")));
        Assert.Empty(Ids(With("{" + Json + "}"), With("{" + Json + "," + Patch + "}")));
    }

    [Fact]
    public void A_response_status_media_type_or_header_removed_is_breaking_and_each_addition_is_not()
    {
        string With(string responses) => Document(Paths(Route, "get", Operation(Q(responses))));
        const string Full = "{'200':{'description':'ok','headers':{'ETag':{'required':true,'schema':{'type':'string'}}},'content':{'application/json':{'schema':{'type':'string'}},'text/csv':{'schema':{'type':'string'}}}},'404':{'description':'none'}}";

        Assert.Equal(["response-status-removed GET /items 404"], Ids(With(Full), With(Full.Replace(",'404':{'description':'none'}", "", StringComparison.Ordinal))));
        Assert.Equal(["response-media-type-removed GET /items 200 text/csv"], Ids(With(Full), With(Full.Replace(",'text/csv':{'schema':{'type':'string'}}", "", StringComparison.Ordinal))));
        Assert.Equal(["response-header-removed GET /items 200 header:ETag"], Ids(With(Full), With(Full.Replace("'headers':{'ETag':{'required':true,'schema':{'type':'string'}}},", "", StringComparison.Ordinal))));
        Assert.Equal(["response-header-made-optional GET /items 200 header:ETag"], Ids(With(Full), With(Full.Replace("'required':true,", "", StringComparison.Ordinal))));
        Assert.Equal(["response-type-changed GET /items 200 header:ETag $"], Ids(With(Full), With(Full.Replace("'ETag':{'required':true,'schema':{'type':'string'}}", "'ETag':{'required':true,'schema':{'type':'integer'}}", StringComparison.Ordinal))));
        Assert.Empty(Ids(With(Full.Replace(",'404':{'description':'none'}", "", StringComparison.Ordinal)), With(Full)));
        Assert.Empty(Ids(With(Full.Replace("'headers':{'ETag':{'required':true,'schema':{'type':'string'}}},", "", StringComparison.Ordinal)), With(Full)));
        Assert.Empty(Ids(With(Full.Replace("'required':true,", "", StringComparison.Ordinal)), With(Full)));
    }

    [Fact]
    public void A_response_header_is_matched_ignoring_case()
    {
        string With(string name) => Document(Paths(Route, "get", Operation(Q("{'200':{'description':'ok','headers':{'" + name + "':{'required':true,'schema':{'type':'string'}}}}}"))));

        Assert.Empty(Ids(With("ETag"), With("etag")));
    }

    [Fact]
    public void A_security_requirement_that_asks_for_more_is_breaking_and_one_that_asks_for_less_is_not()
    {
        string With(string? security) => Document(Paths(Route, "get", Operation(Ok(Q(Text)), security: security is null ? null : Q(security))));

        Assert.Equal(
            ["security-tightened GET /items apiToken[cis:read]"],
            Ids(With("[{'apiToken':['cis:read']}]"), With("[{'apiToken':['cis:read','cis:write']}]")));
        Assert.Equal(
            ["security-tightened GET /items apiToken[cis:read]"],
            Ids(With("[{'session':[]},{'apiToken':['cis:read']}]"), With("[{'session':[]}]")));
        Assert.Equal(
            ["security-tightened GET /items session"],
            Ids(With("[{'session':[]}]"), With("[{'session':[],'antiforgery':[]}]")));
        Assert.Equal(["security-tightened GET /items (none)"], Ids(With(null), With("[{'session':[]}]")));
        Assert.Equal(["security-tightened GET /items (none)"], Ids(With("[]"), With("[{'session':[]}]")));
        Assert.Equal(["security-tightened GET /items (none)"], Ids(With("[{}]"), With("[{'session':[]}]")));

        Assert.Empty(Ids(With("[{'apiToken':['cis:read','cis:write']}]"), With("[{'apiToken':['cis:read']}]")));
        Assert.Empty(Ids(With("[{'session':[]}]"), With("[{'session':[]},{'apiToken':['cis:read']}]")));
        Assert.Empty(Ids(With("[{'session':[],'antiforgery':[]}]"), With("[{'session':[]}]")));
        Assert.Empty(Ids(With("[{'session':[]}]"), With(null)));
        Assert.Empty(Ids(With("[{'session':[]},{'apiToken':['a','b']}]"), With("[{'apiToken':['b','a']},{'session':[]}]")));
    }

    [Fact]
    public void A_security_scheme_removed_or_changed_is_breaking_and_a_new_one_or_a_new_description_is_not()
    {
        string With(string schemes) => Document("{}", schemes: Q(schemes));
        const string Session = "'session':{'type':'apiKey','name':'__Host-goldmark','in':'cookie'}";

        Assert.Equal(["security-scheme-removed session"], Ids(With("{" + Session + "}"), With("{}")));
        Assert.Equal(["security-scheme-changed session"], Ids(With("{" + Session + "}"), With("{'session':{'type':'apiKey','name':'other','in':'cookie'}}")));
        Assert.Equal(["security-scheme-changed session"], Ids(With("{" + Session + "}"), With("{'session':{'type':'apiKey','name':'__Host-goldmark','in':'header'}}")));
        Assert.Empty(Ids(With("{" + Session + "}"), With("{" + Session + ",'apiToken':{'type':'http','scheme':'bearer'}}")));
        Assert.Empty(Ids(With("{" + Session + "}"), With("{'session':{'type':'apiKey','name':'__Host-goldmark','in':'cookie','description':'new words'}}")));
    }

    [Fact]
    public void Additions_and_documentation_changes_are_not_breaking()
    {
        var before = Document(
            Paths(
                Route,
                "get",
                Operation(
                    Ok(Obj("{'a':" + Text + "}", "'a'")),
                    parameters: "[{'name':'limit','in':'query','description':'old','schema':{'type':'integer'}}]",
                    operationId: "listItems")));
        var richer = Operation(
            "{'200':{'description':'new','content':{'application/json':{'schema':" + Obj("{'a':" + Text + ",'b':" + Number + "}", "'a','b'") + ",'example':{'a':'x'}},'text/csv':{'schema':" + Text + "}}},'404':{'description':'none'}}",
            parameters: "[{'name':'limit','in':'query','description':'new','deprecated':true,'schema':{'type':'integer'}},{'name':'q','in':'query','schema':" + Text + "}]",
            operationId: "listItems",
            members: "'deprecated':true,'tags':['Items'],'summary':'List','x-owner':'me'");
        var after = Document("{'/items':{'summary':'items','get':" + richer + ",'post':" + Operation(Ok(Text)) + "},'/new':{'get':" + Operation(Ok(Text)) + "}}");

        Assert.Empty(Ids(Q(before), Q(after)));
    }
}
