using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace Goldmark.Api.Hosting;

/// <summary>A response header that is part of an endpoint's contract (US-50): the status it comes with, and whether it always does.</summary>
internal sealed record ApiResponseHeader(int Status, string Name, string Description, ApiHeaderValue Value = ApiHeaderValue.Text, bool Required = true);

/// <summary>What a header's value is, for its schema in the document.</summary>
internal enum ApiHeaderValue
{
    Text,
    Integer,
}

/// <summary>The Problem Details statuses an endpoint answers with itself, beyond those its access policy, method and body bring.</summary>
internal sealed record ApiProblemStatuses(IReadOnlyList<int> Statuses);

/// <summary>
/// The endpoint changes its resource only under <c>If-Match</c> with the ETag it last sent (DEC-044): 428 without the
/// header, 412 when it no longer matches.
/// </summary>
internal sealed record ApiIfMatch(string Description);

/// <summary>A query parameter the handler reads from the query string itself, which ApiExplorer can't see.</summary>
internal sealed record ApiQueryParameter(string Name, string Description, Func<OpenApiSchema> Schema, bool Required = false);

/// <summary>A sentence about the endpoint for the document, beyond its display name and access.</summary>
internal sealed record ApiDescription(string Text);

/// <summary>A request body the handler reads itself, so no parameter shows it: its media type and the component describing it.</summary>
internal sealed record ApiRequestBody(string ContentType, string Component);

/// <summary>Another body the endpoint answers <see cref="Status"/> with, depending on the request: the document offers either.</summary>
internal sealed record ApiAlternativeBody(int Status, Type Type);

/// <summary>A string property's format in the document, where its .NET type can't show it.</summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class ApiFormatAttribute(string format) : Attribute
{
    public string Format { get; } = format;
}

/// <summary>A property whose JSON the generator can't type (a <c>JsonElement</c> or <c>JsonNode</c>): it describes its own schema.</summary>
[AttributeUsage(AttributeTargets.Property)]
internal abstract class ApiSchemaAttribute : Attribute
{
    /// <summary>Makes <paramref name="schema"/>, the property's, say what the property holds; components are in <paramref name="document"/>.</summary>
    public abstract void Describe(OpenApiSchema schema, OpenApiDocument document);
}

/// <summary>
/// The parts of an endpoint's contract that the OpenAPI document (US-50, DEC-048) can't learn from the handler's signature:
/// declared beside each endpoint, turned into the document by <see cref="ApiDocument"/>'s transformers.
/// </summary>
internal static class ApiContract
{
    /// <summary>The Problem Details statuses the handler itself can answer (404, 409, 422…).</summary>
    public static TBuilder Problems<TBuilder>(this TBuilder builder, params int[] statuses)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new ApiProblemStatuses(statuses));

    /// <summary>Headers that responses carry, each with its status.</summary>
    public static TBuilder Headers<TBuilder>(this TBuilder builder, params ApiResponseHeader[] headers)
        where TBuilder : IEndpointConventionBuilder
    {
        foreach (var header in headers)
        {
            builder.WithMetadata(header);
        }

        return builder;
    }

    /// <summary>The change needs <c>If-Match</c> (428 without, 412 when stale).</summary>
    public static TBuilder IfMatch<TBuilder>(this TBuilder builder, string description)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new ApiIfMatch(description));

    /// <summary>Query parameters the handler reads itself.</summary>
    public static TBuilder Query<TBuilder>(this TBuilder builder, params ApiQueryParameter[] parameters)
        where TBuilder : IEndpointConventionBuilder
    {
        foreach (var parameter in parameters)
        {
            builder.WithMetadata(parameter);
        }

        return builder;
    }

    /// <summary>A sentence for the operation's description in the document.</summary>
    public static TBuilder Explain<TBuilder>(this TBuilder builder, string text)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new ApiDescription(text));

    /// <summary>The body the handler reads itself, described by the document's component <paramref name="component"/>.</summary>
    public static TBuilder Body<TBuilder>(this TBuilder builder, string contentType, string component)
        where TBuilder : IEndpointConventionBuilder => builder.WithMetadata(new ApiRequestBody(contentType, component));

    /// <summary>The endpoint may also answer <paramref name="status"/> with a <typeparamref name="TBody"/>.</summary>
    public static RouteHandlerBuilder Or<TBody>(this RouteHandlerBuilder builder, int status = StatusCodes.Status200OK) =>
        builder.WithMetadata(new ApiAlternativeBody(status, typeof(TBody)));
}

/// <summary>Response headers that recur across endpoints.</summary>
internal static class ApiHeaders
{
    public static ApiResponseHeader ETag(int status, string what) =>
        new(status, "ETag", $"The {what}'s version, to send back in If-Match with a change.");

    public static ApiResponseHeader Location(int status, string what) => new(status, "Location", $"The new {what}'s address in this API.");

    public static ApiResponseHeader Entries(string what) =>
        new(StatusCodes.Status200OK, "X-Goldmark-Entries", $"How many {what} the file holds.", ApiHeaderValue.Integer);

    public static ApiResponseHeader Attachment(string what) =>
        new(StatusCodes.Status200OK, "Content-Disposition", $"attachment, with the {what} file's name.");
}

/// <summary>Schemas for the query parameters declared with <see cref="ApiContract.Query{TBuilder}"/>.</summary>
internal static class ApiSchemas
{
    public static Func<OpenApiSchema> Text(int? maxLength = null) => () => new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = maxLength };

    public static Func<OpenApiSchema> Uuid() => () => new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" };

    public static Func<OpenApiSchema> Moment() => () => new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" };

    public static Func<OpenApiSchema> Boolean(bool fallback) => () => new OpenApiSchema
    {
        Type = JsonSchemaType.Boolean,
        Default = JsonValue.Create(fallback),
    };

    public static Func<OpenApiSchema> Integer(int minimum, int maximum, int? fallback = null) => () => new OpenApiSchema
    {
        Type = JsonSchemaType.Integer,
        Format = "int32",
        Minimum = minimum.ToString(CultureInfo.InvariantCulture),
        Maximum = maximum.ToString(CultureInfo.InvariantCulture),
        Default = fallback is { } value ? JsonValue.Create(value) : null,
    };

    public static Func<OpenApiSchema> Int64(long minimum) => () => new OpenApiSchema
    {
        Type = JsonSchemaType.Integer,
        Format = "int64",
        Minimum = minimum.ToString(CultureInfo.InvariantCulture),
    };

    public static Func<OpenApiSchema> OneOf(IEnumerable<string> values, string? fallback = null) => () => new OpenApiSchema
    {
        Type = JsonSchemaType.String,
        Enum = [.. values.Select(v => (JsonNode)JsonValue.Create(v))],
        Default = fallback is null ? null : JsonValue.Create(fallback),
    };

    /// <summary>A parameter that may be repeated (<c>?type=A&amp;type=B</c>).</summary>
    public static Func<OpenApiSchema> Each(Func<OpenApiSchema> item) => () => new OpenApiSchema { Type = JsonSchemaType.Array, Items = item() };
}
