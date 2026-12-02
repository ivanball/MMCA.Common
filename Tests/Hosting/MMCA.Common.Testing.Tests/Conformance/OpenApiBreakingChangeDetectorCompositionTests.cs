using System.Text.Json.Nodes;
using AwesomeAssertions;
using MMCA.Common.Testing.Conformance;
using Xunit;

namespace MMCA.Common.Testing.Tests.Conformance;

/// <summary>
/// Covers the schema shapes an OpenAPI 3.1 generator emits beyond plain <c>$ref</c>, <c>properties</c>
/// and <c>items</c>: the <c>oneOf</c> / <c>anyOf</c> wrapper a nullable reference property becomes, a
/// dictionary's <c>additionalProperties</c>, a multi-arm <c>allOf</c> request body and an <c>"enum"</c>.
/// Before <see cref="OpenApiBreakingChangeDetector"/> read them, a break behind any of them passed.
/// </summary>
public sealed class OpenApiBreakingChangeDetectorCompositionTests
{
    private const string VariantsGet = "/paths/~1Variants/get";

    private const string UploadSchema = "/paths/~1Uploads/post/requestBody/content/multipart~1form-data/schema";

    /// <summary>
    /// A read of <c>ProductVariantDTO</c>, whose nullable <c>discount</c> is the ONLY reference to
    /// <c>VariantDiscountDTO</c>, whose <c>attributes</c> dictionary holds <c>AttributeDTO</c> values and
    /// whose <c>status</c> is an enum, filtered by an enum query parameter; and a multipart upload whose
    /// body is a two-arm <c>allOf</c>.
    /// </summary>
    private const string Baseline =
        "{"
        + """  "openapi": "3.1.1","""
        + """  "info": { "title": "Fixture | v1", "version": "1.0.0" },"""
        + """  "paths": {"""
        + """    "/Variants": {"""
        + """      "get": {"""
        + """        "parameters": [ { "name": "sort", "in": "query", "schema": { "type": "string", "enum": [ "name", "price" ] } } ],"""
        + """        "responses": {"""
        + """          "200": {"""
        + """            "description": "OK","""
        + """            "content": { "application/json": { "schema": { "$ref": "#/components/schemas/ProductVariantDTO" } } }"""
        + "          }"
        + "        }"
        + "      }"
        + "    },"
        + """    "/Uploads": {"""
        + """      "post": {"""
        + """        "requestBody": {"""
        + """          "content": {"""
        + """            "multipart/form-data": {"""
        + """              "schema": {"""
        + """                "type": "object","""
        + """                "allOf": ["""
        + """                  { "type": "object", "properties": { "file": { "type": "string", "format": "binary" } } },"""
        + """                  { "type": "object", "properties": { "caption": { "type": [ "null", "string" ] } } }"""
        + "                ]"
        + "              }"
        + "            }"
        + "          }"
        + "        },"
        + """        "responses": { "204": { "description": "No Content" } }"""
        + "      }"
        + "    }"
        + "  },"
        + """  "components": {"""
        + """    "schemas": {"""
        + """      "ProductVariantDTO": {"""
        + """        "type": "object","""
        + """        "properties": {"""
        + """          "id": { "type": "integer" },"""
        + """          "discount": { "oneOf": [ { "type": "null" }, { "$ref": "#/components/schemas/VariantDiscountDTO" } ] },"""
        + """          "attributes": { "type": "object", "additionalProperties": { "$ref": "#/components/schemas/AttributeDTO" } },"""
        + """          "status": { "$ref": "#/components/schemas/VariantStatus" }"""
        + "        }"
        + "      },"
        + """      "VariantDiscountDTO": {"""
        + """        "type": "object","""
        + """        "properties": { "percent": { "type": "number" }, "label": { "type": "string" } }"""
        + "      },"
        + """      "AttributeDTO": {"""
        + """        "type": "object","""
        + """        "properties": { "name": { "type": "string" }, "value": { "type": "string" } }"""
        + "      },"
        + """      "VariantStatus": { "type": "string", "enum": [ "Active", "Retired" ] }"""
        + "    }"
        + "  }"
        + "}";

    [Fact]
    public void IdenticalDocuments_HaveNoBreakingChanges() =>
        OpenApiBreakingChangeDetector.Detect(Baseline, Baseline).Should().BeEmpty();

    [Fact]
    public void ARemovedPropertyBehindANullableOneOfWrapper_IsReported() =>
        AssertSingle(
            document => Schema(document, "VariantDiscountDTO")["properties"]!.AsObject().Remove("label"),
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedResponseProperty, "/components/schemas/VariantDiscountDTO/properties/label"));

    [Fact]
    public void ARetypedPropertyBehindANullableAnyOfWrapper_IsReported() =>
        AssertSingle(
            document =>
            {
                Schema(document, "ProductVariantDTO")["properties"]!["discount"] =
                    Parse("""{ "anyOf": [ { "$ref": "#/components/schemas/VariantDiscountDTO" }, { "type": "null" } ] }""");
                Schema(document, "VariantDiscountDTO")["properties"]!["percent"]!["type"] = "string";
            },
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.ChangedPropertyType, "/components/schemas/VariantDiscountDTO/properties/percent"));

    [Fact]
    public void DroppingTheNullableWrapper_IsNotABreakingChange() =>
        AssertNone(
            document => Schema(document, "ProductVariantDTO")["properties"]!["discount"] =
                Parse("""{ "$ref": "#/components/schemas/VariantDiscountDTO" }"""),
            "nullability is not a type change here, so a wrapper on one side only compares the schema it wraps");

    [Fact]
    public void ARemovedPropertyOfADictionaryValue_IsReported() =>
        AssertSingle(
            document => Schema(document, "AttributeDTO")["properties"]!.AsObject().Remove("value"),
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedResponseProperty, "/components/schemas/AttributeDTO/properties/value"));

    [Fact]
    public void ARetypedDictionaryValue_IsReported() =>
        AssertSingle(
            document => Schema(document, "ProductVariantDTO")["properties"]!["attributes"]!["additionalProperties"] =
                Parse("""{ "type": "integer" }"""),
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.ChangedPropertyType, "/components/schemas/AttributeDTO"));

    [Fact]
    public void ARemovedResponseEnumValue_IsReported() =>
        AssertSingle(
            document => Schema(document, "VariantStatus")["enum"]!.AsArray().RemoveAt(1),
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedEnumValue, "/components/schemas/VariantStatus")
            {
                Detail = "enum value \"Retired\"",
            });

    [Fact]
    public void ARemovedParameterEnumValue_IsReported() =>
        AssertSingle(
            document => document["paths"]!["/Variants"]!["get"]!["parameters"]![0]!["schema"]!["enum"]!.AsArray().RemoveAt(0),
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedEnumValue, VariantsGet + "/parameters/0/schema")
            {
                Detail = "enum value \"name\"",
            });

    [Fact]
    public void AnAddedEnumValue_OrADroppedEnum_IsNotABreakingChange()
    {
        AssertNone(
            document => Schema(document, "VariantStatus")["enum"]!.AsArray().Add("Draft"),
            "a new value removes nothing a client could send or read before");
        AssertNone(
            document => Schema(document, "VariantStatus").AsObject().Remove("enum"),
            "a schema with no enum accepts every value of its type");
    }

    [Fact]
    public void ANewlyRequiredPropertyInAnAllOfArm_IsReported() =>
        AssertSingle(
            document => Upload(document)["allOf"]![1]!["required"] = Parse("""[ "caption" ]"""),
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.RequestPropertyNewlyRequired, UploadSchema + "/allOf/1/properties/caption"));

    [Fact]
    public void ARetypedPropertyInAnAllOfArm_IsReported() =>
        AssertSingle(
            document => Upload(document)["allOf"]![0]!["properties"]!["file"]!["type"] = "integer",
            new OpenApiBreakingChange(OpenApiBreakingChangeKind.ChangedPropertyType, UploadSchema + "/allOf/0/properties/file"));

    [Fact]
    public void RemovedEnumValue_RendersTheValueInItsDetail() =>
        new OpenApiBreakingChange(OpenApiBreakingChangeKind.RemovedEnumValue, "/components/schemas/VariantStatus") { Detail = "enum value \"Retired\"" }
            .ToString().Should().Be("RemovedEnumValue /components/schemas/VariantStatus (enum value \"Retired\")");

    private static void AssertSingle(Action<JsonNode> mutation, OpenApiBreakingChange expected) =>
        OpenApiBreakingChangeDetector.Detect(Baseline, Mutate(mutation)).Should().ContainSingle().Which.Should().Be(expected);

    private static void AssertNone(Action<JsonNode> mutation, string because) =>
        OpenApiBreakingChangeDetector.Detect(Baseline, Mutate(mutation)).Should().BeEmpty(because);

    private static JsonNode Schema(JsonNode document, string name) => document["components"]!["schemas"]![name]!;

    private static JsonNode Upload(JsonNode document) =>
        document["paths"]!["/Uploads"]!["post"]!["requestBody"]!["content"]!["multipart/form-data"]!["schema"]!;

    private static string Mutate(Action<JsonNode> mutation)
    {
        var document = JsonNode.Parse(Baseline)!;
        mutation(document);
        return document.ToJsonString();
    }

    private static JsonNode Parse(string json) => JsonNode.Parse(json)!;
}
