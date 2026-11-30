using System.Security.Cryptography;
using System.Text;
using Goldmark.OpenApi.Breaking;
using static Goldmark.Api.Tests.Infrastructure.BreakingChangeDocuments;

namespace Goldmark.Api.Tests;

/// <summary>
/// The whole run of the breaking-change check (<c>tools/openapi/check-breaking.sh</c>) through its entry point: exit codes,
/// the accepted list bound to the base document, a missing base document, the constructs it refuses, stable IDs.
/// </summary>
public sealed class BreakingChangeCheckTests
{
    private const string Text = "{'type':'string'}";

    private static readonly string Before = WithResponse("{'type':'object','properties':{'a':" + Text + ",'b':" + Text + "}}");
    private static readonly string After = WithResponse("{'type':'object','properties':{'a':" + Text + "}}");
    private static readonly string RemovedId = $"response-property-removed {ResponseAnchor} $.b";

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Entry(string id, string baseHash, string reason = "Reviewed: nobody read it", string date = "2026-11-30") =>
        Q("{'id':" + System.Text.Json.JsonSerializer.Serialize(id) + ",'base':'" + baseHash + "','plan':'the slice 9 plan, section API','reason':'" + reason
            + "','date':'" + date + "'}");

    /// <summary>Runs the check on documents written to a scratch folder; <paramref name="before"/> null means the base revision has none.</summary>
    private static (int Code, string Output, string Error) Check(string? before, string after, string accepted = "[]")
    {
        var folder = Directory.CreateTempSubdirectory("goldmark-breaking-");
        try
        {
            var current = Path.Combine(folder.FullName, "v1.json");
            var list = Path.Combine(folder.FullName, "accepted.json");
            File.WriteAllText(current, after);
            File.WriteAllText(list, accepted);
            var baseline = "-";
            if (before is not null)
            {
                baseline = Path.Combine(folder.FullName, "base.json");
                File.WriteAllText(baseline, before);
            }

            using var output = new StringWriter();
            using var error = new StringWriter();
            var code = BreakingChangeCheck.Run([baseline, current, list], output, error);
            return (code, output.ToString(), error.ToString());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_document_with_no_breaking_change_passes()
    {
        var (code, output, error) = Check(Before, Before);

        Assert.Equal(0, code);
        Assert.Contains("OK (0 breaking change(s)", output, StringComparison.Ordinal);
        Assert.Equal("", error);
    }

    [Fact]
    public void An_unaccepted_breaking_change_fails_and_is_printed_on_its_own_line_with_its_ID_and_a_paste_ready_entry()
    {
        var (code, output, error) = Check(Before, After);

        Assert.Equal(1, code);
        var line = Assert.Single(output.Split('\n'), l => l.StartsWith("BREAKING\t", StringComparison.Ordinal));
        Assert.Equal(["BREAKING", RemovedId], line.Split('\t')[..2]);
        Assert.Contains($"\"id\": \"{RemovedId}\", \"base\": \"{Sha256(Before)}\", \"plan\": \"\", \"reason\": \"\", \"date\": \"\"", output, StringComparison.Ordinal);
        Assert.Contains("must be specified in the approved plan of the work before it is built", output, StringComparison.Ordinal);
        Assert.Contains("1 breaking change(s) not accepted", error, StringComparison.Ordinal);
    }

    [Fact]
    public void An_entry_that_names_the_change_by_its_ID_and_the_base_document_accepts_it()
    {
        var (code, output, error) = Check(Before, After, "[" + Entry(RemovedId, Sha256(Before)) + "]");

        Assert.Equal(0, code);
        Assert.Contains($"accepted {RemovedId} (plan: the slice 9 plan, section API; Reviewed: nobody read it, 2026-11-30)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("BREAKING", output, StringComparison.Ordinal);
        Assert.Equal("", error);
    }

    [Fact]
    public void An_entry_reviewed_against_another_base_document_is_listed_as_stale_and_accepts_nothing()
    {
        var older = Sha256(WithResponse(Text));
        var (code, output, _) = Check(Before, After, "[" + Entry(RemovedId, older) + "]");

        Assert.Equal(1, code);
        Assert.Contains($"stale entry (reviewed against another base document, {older}): {RemovedId}", output, StringComparison.Ordinal);
        Assert.Contains($"BREAKING\t{RemovedId}\t", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_entry_for_a_change_that_is_no_longer_there_is_listed_as_stale_and_does_not_fail()
    {
        var (code, output, _) = Check(Before, Before, "[" + Entry(RemovedId, Sha256(Before)) + "]");

        Assert.Equal(0, code);
        Assert.Contains($"stale entry (no such change now): {RemovedId}", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_entry_accepts_exactly_the_change_it_names()
    {
        var before = WithResponse("{'type':'object','properties':{'a':" + Text + ",'b':" + Text + ",'c':" + Text + "}}");
        var after = WithResponse("{'type':'object','properties':{'a':" + Text + "}}");
        var (code, output, _) = Check(before, after, "[" + Entry(RemovedId, Sha256(before)) + "]");

        Assert.Equal(1, code);
        Assert.Contains($"accepted {RemovedId}", output, StringComparison.Ordinal);
        Assert.Contains($"BREAKING\tresponse-property-removed {ResponseAnchor} $.c\t", output, StringComparison.Ordinal);
        Assert.DoesNotContain($"BREAKING\t{RemovedId}", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_base_revision_with_no_document_says_so_and_passes_once_the_document_is_understood()
    {
        var (code, output, error) = Check(null, After);

        Assert.Equal(0, code);
        Assert.Contains("no document at the base revision; nothing to compare", output, StringComparison.Ordinal);
        Assert.Equal("", error);
    }

    [Fact]
    public void A_document_the_checker_does_not_understand_is_refused_even_with_no_base_document()
    {
        var (code, output, error) = Check(null, WithResponse("{'allOf':[" + Text + "]}"));

        Assert.Equal(2, code);
        Assert.Equal("", output);
        Assert.Contains("'allOf' at /paths/~1items/get/responses/200/content/application~1json/schema/allOf", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_construct_the_checker_does_not_understand_in_the_base_document_is_refused_too()
    {
        var (code, _, error) = Check(WithResponse("{'type':'string','pattern':'^a'}"), After);

        Assert.Equal(2, code);
        Assert.Contains("the base document: 'pattern' at /paths/~1items/get/responses/200/content/application~1json/schema/pattern", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}", "the accepted list must be a JSON array of entries")]
    [InlineData("\"x\"", "the accepted list must be a JSON array of entries")]
    [InlineData("[7]", "accepted entry 0 must be an object")]
    [InlineData("[{'id':'x','base':'ZERO','plan':'p','reason':'r','date':'2026-11-30','by':'me'}]", "accepted entry 0 has the member 'by', which isn't part of the format (id, base, plan, reason, date)")]
    [InlineData("[{'base':'ZERO','plan':'p','reason':'r','date':'2026-11-30'}]", "accepted entry 0 needs 'id' as a non-empty string")]
    [InlineData("[{'id':'x','base':'ZERO','reason':'r','date':'2026-11-30'}]", "accepted entry 0 needs 'plan' as a non-empty string")]
    [InlineData("[{'id':'x','base':'ZERO','plan':' ','reason':'r','date':'2026-11-30'}]", "accepted entry 0 needs 'plan' as a non-empty string")]
    [InlineData("[{'id':'x','base':'ZERO','plan':7,'reason':'r','date':'2026-11-30'}]", "accepted entry 0 needs 'plan' as a non-empty string")]
    [InlineData("[{'id':'x','base':'ZERO','plan':'p','date':'2026-11-30'}]", "accepted entry 0 needs 'reason' as a non-empty string")]
    [InlineData("[{'id':'x','base':'ZERO','plan':'p','reason':' ','date':'2026-11-30'}]", "accepted entry 0 needs 'reason' as a non-empty string")]
    [InlineData("[{'id':'x','base':'abc','plan':'p','reason':'r','date':'2026-11-30'}]", "accepted entry 0: 'base' must be the SHA-256 of the base document, 64 lower-case hex digits")]
    [InlineData("[{'id':'x','base':'ZERO','plan':'p','reason':'r','date':'30.11.2026'}]", "accepted entry 0: 'date' must be a date as yyyy-MM-dd")]
    [InlineData("[", "the accepted list is not valid JSON")]
    public void An_accepted_list_that_is_not_in_the_format_is_refused_for_what_is_wrong_with_it(string accepted, string because)
    {
        var (code, _, error) = Check(Before, Before, Q(accepted).Replace("ZERO", new string('0', 64), StringComparison.Ordinal));

        Assert.Equal(2, code);
        Assert.Contains("check-breaking: " + because, error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_entry_twice_for_one_base_document_is_refused()
    {
        var entry = Entry(RemovedId, Sha256(Before));
        var (code, _, error) = Check(Before, After, $"[{entry},{entry}]");

        Assert.Equal(2, code);
        Assert.Contains("twice", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Wrong_arguments_and_unreadable_inputs_are_a_usage_error()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(2, BreakingChangeCheck.Run([], output, error));
        Assert.Equal(2, BreakingChangeCheck.Run(["a", "b"], output, error));
        Assert.Equal(2, BreakingChangeCheck.Run(["-", "/no/such/document.json", "/no/such/list.json"], output, error));
        Assert.Contains("usage", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("can't be read", error.ToString(), StringComparison.Ordinal);

        Assert.Equal(2, Check(Before, "{").Code);
        Assert.Equal(2, Check("not json", Before).Code);
        Assert.Equal(2, Check(Before, "[]").Code);
    }

    public static TheoryData<string, string, string> Refused
    {
        get
        {
            const string Slot = "/paths/~1items/get/responses/200/content/application~1json/schema";
            string Schema(string schema, string schemas = "{}") => WithResponse(Q(schema), Q(schemas));
            return new TheoryData<string, string, string>
            {
                { Schema("{'allOf':[{'type':'string'}]}"), "allOf", Slot + "/allOf" },
                { Schema("{'not':{'type':'string'}}"), "not", Slot + "/not" },
                { Schema("{'const':'a'}"), "const", Slot + "/const" },
                { Schema("{'type':'string','pattern':'^a'}"), "pattern", Slot + "/pattern" },
                { Schema("{'type':'integer','exclusiveMinimum':1}"), "exclusiveMinimum", Slot + "/exclusiveMinimum" },
                { Schema("{'type':'string','nullable':true}"), "nullable", Slot + "/nullable" },
                { Schema("{'oneOf':[{'type':'string'}],'discriminator':{'propertyName':'k'}}"), "discriminator", Slot + "/discriminator" },
                { Schema("{'oneOf':[{'type':'string'},{'type':'integer'}],'type':'object'}"), "type", Slot + "/type" },
                { Schema("{'oneOf':[{'type':'string'}],'anyOf':[{'type':'string'}]}"), "oneOf", Slot },
                { Schema("{'oneOf':[]}"), "oneOf", Slot + "/oneOf" },
                { Schema("{'type':'object','additionalProperties':false}"), "additionalProperties", Slot + "/additionalProperties" },
                { Schema("{'type':'object','additionalProperties':true}"), "additionalProperties", Slot + "/additionalProperties" },
                { Schema("{'type':'blob'}"), "type", Slot + "/type" },
                { Schema("{'type':'integer','maximum':1e40}"), "maximum", Slot + "/maximum" },
                { Schema("true"), "schema", Slot },
                { Schema("{'$ref':'other.json#/A'}"), "$ref", Slot + "/$ref" },
                { Schema("{'$ref':'#/components/schemas/Missing'}"), "$ref", Slot + "/$ref" },
                { Schema("{'$ref':'#/components/schemas/A','type':'string'}", "{'A':{'type':'string'}}"), "type", Slot + "/type" },
                { Schema("{'type':'string'}", "{'A':{'type':'object','patternProperties':{}}}"), "patternProperties", "/components/schemas/A/patternProperties" },
                { Q("{'openapi':'3.0.3','info':{},'paths':{}}"), "openapi", "/openapi" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{},'servers':[{'url':'/'}]}"), "servers", "/servers" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{},'security':[{'session':[]}]}"), "security", "/security" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{},'webhooks':{}}"), "webhooks", "/webhooks" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{},'components':{'parameters':{}}}"), "parameters", "/components/parameters" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'parameters':[],'get':{'responses':{}}}}}"), "parameters", "/paths/~1items/parameters" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'$ref':'other.json'}}}"), "$ref", "/paths/~1items/$ref" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'items':{}}}"), "items", "/paths/items" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'get':{'responses':{'default':{'description':'d'}}}}}}"), "default", "/paths/~1items/get/responses/default" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'get':{'responses':{'2XX':{'description':'d'}}}}}}"), "2XX", "/paths/~1items/get/responses/2XX" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'get':{'callbacks':{},'responses':{}}}}}"), "callbacks", "/paths/~1items/get/callbacks" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'get':{'parameters':[{'name':'q','in':'query','style':'form'}],'responses':{}}}}}"), "style", "/paths/~1items/get/parameters/0/style" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'get':{'parameters':[{'$ref':'#/components/parameters/q'}],'responses':{}}}}}"), "$ref", "/paths/~1items/get/parameters/0/$ref" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'get':{'responses':{'200':{'description':'d','links':{}}}}}}}"), "links", "/paths/~1items/get/responses/200/links" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{'/items':{'post':{'requestBody':{'content':{'application/json':{'encoding':{}}}},'responses':{}}}}}"), "encoding", "/paths/~1items/post/requestBody/content/application~1json/encoding" },
                { Q("{'openapi':'3.1.1','info':{},'paths':{},'components':{'securitySchemes':{'o':{'type':'oauth2','flows':{}}}}}"), "flows", "/components/securitySchemes/o/flows" },
            };
        }
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_construct_without_a_rule_is_refused_naming_the_keyword_and_its_JSON_pointer(string document, string keyword, string location)
    {
        var refusal = Assert.Throws<UnsupportedConstructException>(() => DocumentReader.Read(document, "the document"));

        Assert.Equal(keyword, refusal.Keyword);
        Assert.Equal(location, refusal.Pointer);
        Assert.Equal(2, Check(null, document).Code);
    }

    [Fact]
    public void The_IDs_do_not_depend_on_the_order_of_members_and_come_out_sorted()
    {
        var before = Document(
            "{'/b':{'get':" + Operation(Ok(Text)) + "},'/a':{'get':" + Operation(Ok(Text)) + ",'delete':" + Operation("{'204':{'description':'x'}}") + "}}");
        var after = Document("{'/b':{'get':" + Operation(Ok("{'type':'integer'}")) + "}}");
        var reordered = Document("{'/b':{'get':" + Operation(Ok("{'type':'integer'}")) + "}}");

        var ids = Ids(before, after);

        Assert.Equal(["operation-removed DELETE /a", "operation-removed GET /a", "response-type-changed GET /b 200 application/json $"], ids);
        Assert.Equal(ids, Ids(before, reordered));
        Assert.True(ids.SequenceEqual(ids.Order(StringComparer.Ordinal)));
        Assert.Equal(ids, Ids(Q("{'components':{'securitySchemes':{},'schemas':{}},'paths':" + "{'/a':{'delete':" + Operation("{'204':{'description':'x'}}") + ",'get':" + Operation(Ok(Text)) + "},'/b':{'get':" + Operation(Ok(Text)) + "}},'info':{},'openapi':'3.1.1'}"), after));
    }

    [Fact]
    public void The_committed_document_is_understood_and_has_no_change_against_itself()
    {
        var path = ApiDocumentTests.DocumentPath;
        var text = File.ReadAllText(path);

        var document = DocumentReader.Read(text, "spec/openapi/v1.json");

        Assert.NotEmpty(document.Operations);
        Assert.Empty(BreakingChangeFinder.Find(document, document));
        var (code, output, _) = Check(text, text);
        Assert.Equal(0, code);
        Assert.Contains($"base document sha256 {Sha256(text)}", output, StringComparison.Ordinal);
    }
}
