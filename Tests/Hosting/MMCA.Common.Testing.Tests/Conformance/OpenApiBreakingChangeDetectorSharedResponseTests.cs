using System.Text.Json.Nodes;
using AwesomeAssertions;
using MMCA.Common.Testing.Conformance;
using Xunit;

namespace MMCA.Common.Testing.Tests.Conformance;

/// <summary>
/// Covers an operation whose response entry is a <c>$ref</c> to a shared one
/// (<c>#/components/responses/X</c>): a client reads the same body whichever way the document spells
/// it, so a break behind the reference is reported, on the operation like a parameter or a request body
/// is, and moving a response into or out of <c>components</c> is not a change.
/// </summary>
public sealed class OpenApiBreakingChangeDetectorSharedResponseTests
{
    private const string OrdersSchema = "/paths/~1Orders/get/responses/200/content/application~1json/schema";

    private const string ArchiveSchema = "/paths/~1Archive/get/responses/200/content/application~1json/schema";

    /// <summary>
    /// Two reads that share one <c>200</c> with an inline body, and one of them a shared <c>404</c>
    /// whose body is a component schema.
    /// </summary>
    private const string Baseline =
        "{"
        + """  "openapi": "3.1.1","""
        + """  "info": { "title": "Fixture | v1", "version": "1.0.0" },"""
        + """  "paths": {"""
        + """    "/Orders": {"""
        + """      "get": {"""
        + """        "responses": {"""
        + """          "200": { "$ref": "#/components/responses/OrderFound" },"""
        + """          "404": { "$ref": "#/components/responses/NotFound" }"""
        + "        }"
        + "      }"
        + "    },"
        + """    "/Archive": {"""
        + """      "get": { "responses": { "200": { "$ref": "#/components/responses/OrderFound" } } }"""
        + "    }"
        + "  },"
        + """  "components": {"""
        + """    "responses": {"""
        + """      "OrderFound": {"""
        + """        "description": "OK","""
        + """        "content": {"""
        + """          "application/json": {"""
        + """            "schema": {"""
        + """              "type": "object","""
        + """              "properties": { "id": { "type": "integer" }, "note": { "type": "string" } }"""
        + "            }"
        + "          }"
        + "        }"
        + "      },"
        + """      "NotFound": {"""
        + """        "description": "Not Found","""
        + """        "content": { "application/problem+json": { "schema": { "$ref": "#/components/schemas/ProblemDetails" } } }"""
        + "      }"
        + "    },"
        + """    "schemas": {"""
        + """      "ProblemDetails": { "type": "object", "properties": { "title": { "type": "string" }, "status": { "type": "integer" } } }"""
        + "    }"
        + "  }"
        + "}";

    [Fact]
    public void IdenticalDocuments_HaveNoBreakingChanges() =>
        OpenApiBreakingChangeDetector.Detect(Baseline, Baseline).Should().BeEmpty();

    [Fact]
    public void ARemovedPropertyOfASharedResponse_IsReportedForEveryOperationThatUsesIt() =>
        Detect(document => InlineSchema(document)["properties"]!.AsObject().Remove("note")).Should().Equal(
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedResponseProperty, ArchiveSchema + "/properties/note"),
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedResponseProperty, OrdersSchema + "/properties/note"));

    [Fact]
    public void ARetypedPropertyOfASharedResponse_IsReportedForEveryOperationThatUsesIt() =>
        Detect(document => InlineSchema(document)["properties"]!["id"]!["type"] = "string").Should().Equal(
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.ChangedPropertyType, ArchiveSchema + "/properties/id"),
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.ChangedPropertyType, OrdersSchema + "/properties/id"));

    [Fact]
    public void ABreakInTheComponentSchemaBehindASharedResponse_IsReportedOnThatSchema() =>
        Detect(document => document["components"]!["schemas"]!["ProblemDetails"]!["properties"]!.AsObject().Remove("title"))
            .Should().Equal(
                new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedResponseProperty, "/components/schemas/ProblemDetails/properties/title"));

    [Fact]
    public void AResponseMovedIntoComponents_AndBrokenByIt_IsReported()
    {
        // The baseline spells the response inline; the live document shares it and drops a property.
        var inline = Mutate(InlineTheOrdersResponse);

        OpenApiBreakingChangeDetector.Detect(inline, Mutate(document => InlineSchema(document)["properties"]!.AsObject().Remove("note")))
            .Should().Contain(
                new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedResponseProperty, OrdersSchema + "/properties/note"));
    }

    [Fact]
    public void AResponseMovedOutOfComponents_AndBrokenByIt_IsReported() =>
        Detect(document =>
            {
                InlineTheOrdersResponse(document);
                OrdersResponses(document)["200"]!["content"]!["application/json"]!["schema"]!["properties"]!.AsObject().Remove("note");
            })
            .Should().Equal(
                new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedResponseProperty, OrdersSchema + "/properties/note"));

    [Fact]
    public void AResponseMovedIntoOrOutOfComponents_Unchanged_IsNotABreakingChange()
    {
        var inline = Mutate(InlineTheOrdersResponse);

        OpenApiBreakingChangeDetector.Detect(Baseline, inline).Should().BeEmpty("the client reads the same body");
        OpenApiBreakingChangeDetector.Detect(inline, Baseline).Should().BeEmpty("the client reads the same body");
    }

    [Fact]
    public void ARemovedStatusCodeThatWasShared_IsReported() =>
        Detect(document => OrdersResponses(document).Remove("404")).Should().Equal(
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedResponseStatusCode, "/paths/~1Orders/get/responses/404"));

    private static IReadOnlyList<OpenApiBreakingChange> Detect(Action<JsonNode> mutation) =>
        OpenApiBreakingChangeDetector.Detect(Baseline, Mutate(mutation));

    private static void InlineTheOrdersResponse(JsonNode document) =>
        OrdersResponses(document)["200"] = document["components"]!["responses"]!["OrderFound"]!.DeepClone();

    private static JsonObject OrdersResponses(JsonNode document) =>
        document["paths"]!["/Orders"]!["get"]!["responses"]!.AsObject();

    private static JsonNode InlineSchema(JsonNode document) =>
        document["components"]!["responses"]!["OrderFound"]!["content"]!["application/json"]!["schema"]!;

    private static string Mutate(Action<JsonNode> mutation)
    {
        var document = JsonNode.Parse(Baseline)!;
        mutation(document);
        return document.ToJsonString();
    }
}
