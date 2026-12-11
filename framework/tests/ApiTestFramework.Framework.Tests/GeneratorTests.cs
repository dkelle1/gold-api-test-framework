using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApiTestFramework.Framework.Tests.TestSupport;
using ApiTestFramework.OpenApi.Generator;
using ApiTestFramework.OpenApi.Loader;
using ApiTestFramework.OpenApi.Models;
using FluentAssertions;
using NUnit.Framework;

namespace ApiTestFramework.Framework.Tests;

/// <summary>Where the generator fixture contracts are at test time (copied next to the assembly).</summary>
internal static class GeneratorFixtureFiles
{
    public static string Directory => Path.Combine(TestContext.CurrentContext.TestDirectory, "GeneratorFixture");

    public static string Messy => Path.Combine(Directory, "contracts", "messy-service.json");

    public static string Modern => Path.Combine(Directory, "contracts", "modern-service.yaml");
}

[TestFixture]
public class CSharpNamingTests
{
    [TestCase("customerId", "CustomerId")]
    [TestCase("customer_name", "Customer_name")]
    [TestCase("billing-address", "BillingAddress")]
    [TestCase("2fa_code", "_2fa_code")]
    [TestCase("e-mail", "EMail")]
    [TestCase("@type", "Type")]
    [TestCase("first name", "First_name")]
    [TestCase("a.b", "AB")]
    public void PropertyName_NSwag_MatchesWhatNSwagGenerates(string json, string expected)
        => CSharpNaming.PropertyName(json).Should().Be(expected);

    [TestCase("customer_name", "CustomerName")]
    [TestCase("billing-address", "BillingAddress")]
    [TestCase("e-mail", "EMail")]
    [TestCase("2fa_code", "_2faCode")]
    public void PropertyName_PascalCase_SplitsOnEverySeparator(string json, string expected)
        => CSharpNaming.PropertyName(json, PropertyNaming.PascalCase).Should().Be(expected);

    [TestCase("Order", "Order")]
    [TestCase("Api.Models.Address", "Address")]
    [TestCase("Paged[Order]", "PagedOrder")]
    [TestCase("order-item", "OrderItem")]
    public void TypeName_IsAValidIdentifier(string schema, string expected)
        => CSharpNaming.TypeName(schema).Should().Be(expected);

    [TestCase("GET", "/api/orders/{id}", "GetApiOrdersById")]
    [TestCase("POST", "/api/v1/order-items", "PostApiV1OrderItems")]
    [TestCase("DELETE", "/", "Delete")]
    public void OperationName_IsDerivedFromVerbAndRoute(string method, string path, string expected)
        => CSharpNaming.OperationName(method, path).Should().Be(expected);

    [Test]
    public void Unique_AppendsACounter()
    {
        var used = new HashSet<string>();
        CSharpNaming.Unique("A", used).Should().Be("A");
        CSharpNaming.Unique("A", used).Should().Be("A_2");
        CSharpNaming.Unique("A", used).Should().Be("A_3");
    }
}

[TestFixture]
public class OpenApiSpecNormalizerTests
{
    private static JsonNode Normalize(string text, bool mark = true)
        => JsonNode.Parse(OpenApiSpecNormalizer.Normalize(text, mark).Json)!;

    [Test]
    public void Version30Json_IsPassedThroughUnconverted()
    {
        var result = OpenApiSpecNormalizer.Normalize("""{ "openapi": "3.0.1", "info": { "title": "t", "version": "1" }, "paths": {} }""");

        result.Converted.Should().BeFalse();
        result.SourceVersion.Should().Be("3.0.1");
        result.Notes.Should().BeEmpty();
    }

    [Test]
    public void Version31_IsDownConvertedTo30()
    {
        var result = OpenApiSpecNormalizer.Normalize(File.ReadAllText(GeneratorFixtureFiles.Modern));
        var root = JsonNode.Parse(result.Json)!;
        var properties = root["components"]!["schemas"]!["CreateShipment"]!["properties"]!;

        result.Converted.Should().BeTrue();
        result.SourceVersion.Should().Be("3.1.0");
        root["openapi"]!.ToString().Should().Be("3.0.3");
        root["webhooks"].Should().BeNull();
        root["info"]!["summary"].Should().BeNull();
        result.Notes.Should().Contain(n => n.Contains("webhooks"));

        // type: [string, 'null']  ->  type + nullable
        properties["comment"]!["type"]!.ToString().Should().Be("string");
        properties["comment"]!["nullable"]!.GetValue<bool>().Should().BeTrue();

        // exclusiveMinimum: 0  ->  minimum + boolean flag
        properties["weight_kg"]!["minimum"]!.GetValue<decimal>().Should().Be(0);
        properties["weight_kg"]!["exclusiveMinimum"]!.GetValue<bool>().Should().BeTrue();

        // const  ->  single-value enum with the implied type
        properties["channel"]!["enum"]!.AsArray().Select(v => v!.ToString()).Should().Equal("api");
        properties["channel"]!["type"]!.ToString().Should().Be("string");
        properties["channel"]!["const"].Should().BeNull();

        // examples: [...]  ->  example
        properties["carrier"]!["example"]!.ToString().Should().Be("DHL");
        properties["carrier"]!["examples"].Should().BeNull();

        // anyOf: [ $ref, { type: 'null' } ]  ->  the reference, nullable
        properties["recipient"]!["anyOf"]!.AsArray().Should().HaveCount(1);
        properties["recipient"]!["nullable"]!.GetValue<bool>().Should().BeTrue();
    }

    [Test]
    public void PropertyNamedLikeAKeyword_IsNotRewritten()
    {
        const string spec = """
            {
              "openapi": "3.1.0", "info": { "title": "t", "version": "1" }, "paths": {},
              "components": { "schemas": { "Filter": { "type": "object", "properties": {
                "const": { "type": "string" },
                "type": { "type": ["string", "null"] },
                "examples": { "type": "array", "items": { "type": "string" } }
              } } } }
            }
            """;

        var properties = Normalize(spec)["components"]!["schemas"]!["Filter"]!["properties"]!.AsObject();

        properties.Select(p => p.Key).Should().Equal("const", "type", "examples");
        properties["type"]!["type"]!.ToString().Should().Be("string");
        properties["examples"]!["type"]!.ToString().Should().Be("array");
    }

    [Test]
    public void ExampleValues_AreLeftUntouched()
    {
        const string spec = """
            {
              "openapi": "3.1.0", "info": { "title": "t", "version": "1" }, "paths": {},
              "components": { "schemas": { "A": { "type": "object", "example": { "type": ["x", "null"], "const": 1 } } } }
            }
            """;

        var example = Normalize(spec)["components"]!["schemas"]!["A"]!["example"]!;

        example["type"]!.AsArray().Should().HaveCount(2);
        example["const"]!.GetValue<int>().Should().Be(1);
    }

    [Test]
    public void OperationWithoutSecurity_IsMarkedAnonymous()
    {
        const string spec = """
            {
              "openapi": "3.0.1", "info": { "title": "t", "version": "1" }, "security": [ { "bearer": [] } ],
              "paths": { "/a": {
                "get":  { "security": [], "responses": { "200": { "description": "ok" } } },
                "put":  { "security": [ {}, { "bearer": [] } ], "responses": { "200": { "description": "ok" } } },
                "post": { "responses": { "200": { "description": "ok" } } }
              } }
            }
            """;

        var path = Normalize(spec)["paths"]!["/a"]!;

        path["get"]![OpenApiSpecNormalizer.AnonymousExtension]!.GetValue<bool>().Should().BeTrue();
        path["put"]![OpenApiSpecNormalizer.AnonymousExtension]!.GetValue<bool>().Should().BeTrue("an empty requirement makes security optional");
        path["post"]![OpenApiSpecNormalizer.AnonymousExtension].Should().BeNull();

        Normalize(spec, mark: false)["paths"]!["/a"]!["get"]![OpenApiSpecNormalizer.AnonymousExtension]
            .Should().BeNull("a contract written back to disk carries no generator markers");
    }

    [Test]
    public void Yaml_ScalarsKeepTheirMeaning()
    {
        const string yaml = """
            openapi: 3.0.1
            info: { title: Y, version: "1.0" }
            paths:
              /a:
                get:
                  deprecated: true
                  responses:
                    200: { description: ok }
            components:
              schemas:
                A:
                  type: object
                  properties:
                    code: { type: string, example: "007", maxLength: 3 }
                    zip: { type: string, example: 00123 }
            """;

        var root = Normalize(yaml);

        root["info"]!["version"]!.GetValueKind().Should().Be(System.Text.Json.JsonValueKind.String);
        root["paths"]!["/a"]!["get"]!["deprecated"]!.GetValue<bool>().Should().BeTrue();
        root["paths"]!["/a"]!["get"]!["responses"]!.AsObject().Select(r => r.Key).Should().Equal("200");
        root["components"]!["schemas"]!["A"]!["properties"]!["code"]!["maxLength"]!.GetValue<int>().Should().Be(3);
        root["components"]!["schemas"]!["A"]!["properties"]!["zip"]!["example"]!.ToString().Should().Be("00123");
    }

    [TestCase("")]
    [TestCase("{ \"title\": \"not a contract\" }")]
    [TestCase("{ broken")]
    public void NotAContract_FailsWithAClearMessage(string text)
    {
        var act = () => OpenApiSpecNormalizer.Normalize(text);
        act.Should().Throw<InvalidOperationException>();
    }
}

[TestFixture]
public class OpenApiSpecLoaderTests
{
    private static IReadOnlyList<EndpointDefinition> MessyEndpoints()
        => OpenApiSpecLoader.GetEndpoints(OpenApiSpecLoader.Load(GeneratorFixtureFiles.Messy).Document);

    [Test]
    public void ResponsesThatAreNotAStatusCode_DoNotCrashAndAreKeptApart()
    {
        var get = MessyEndpoints().Single(e => e is { Method: "GET", Path: "/api/v1/invoices/{invoiceId}" });

        get.Responses.Keys.Should().BeEquivalentTo(new[] { 200, 404 });
        get.OtherResponses.Should().BeEquivalentTo("4XX", "default");
        get.Responses[200].Should().Be("Invoice");
    }

    [Test]
    public void PathLevelParameters_AreMerged_OperationLevelWins()
    {
        var endpoints = MessyEndpoints();
        var get = endpoints.Single(e => e is { Method: "GET", Path: "/api/v1/invoices/{invoiceId}" });
        var put = endpoints.Single(e => e is { Method: "PUT", Path: "/api/v1/invoices/{invoiceId}" });

        get.Parameters.Select(p => p.Name).Should().Equal("invoiceId", "X-Trace");
        get.Parameters.Single(p => p.Name == "X-Trace").Should().BeEquivalentTo(
            new ParameterDefinition("X-Trace", "header", "integer", true), "the operation redefines the path-level header");
        put.Parameters.Single(p => p.Name == "X-Trace").Type.Should().Be("string");
        put.Parameters.Should().Contain(p => p.Name == "invoiceId" && p.In == "path" && p.Required);
    }

    [Test]
    public void SecurityEmptyArray_MeansNoAuthentication()
    {
        var endpoints = MessyEndpoints();

        endpoints.Single(e => e.Path == "/health").RequiresAuth.Should().BeFalse();
        endpoints.Single(e => e is { Method: "POST", Path: "/api/v1/invoices" }).RequiresAuth
            .Should().BeTrue("the document-level security applies");
    }

    [Test]
    public void MissingOperationId_IsDerivedFromTheRoute()
    {
        var endpoints = MessyEndpoints();
        var get = endpoints.Single(e => e is { Method: "GET", Path: "/api/v1/invoices/{invoiceId}" });
        var put = endpoints.Single(e => e is { Method: "PUT", Path: "/api/v1/invoices/{invoiceId}" });

        get.OperationId.Should().Be("GetApiV1InvoicesByInvoiceId");
        get.OperationIdDerived.Should().BeTrue();
        put.OperationId.Should().Be("invoices.update-one");
        put.OperationIdDerived.Should().BeFalse();
    }

    [Test]
    public void RequestBody_PrefersJsonOverOtherMediaTypes()
    {
        var put = MessyEndpoints().Single(e => e is { Method: "PUT", Path: "/api/v1/invoices/{invoiceId}" });

        put.RequestBodySchema.Should().Be("UpdateInvoiceRequest");
        put.RequestContentTypes.Should().Equal("application/xml", "application/json");
    }

    [Test]
    public void OpenApi31Yaml_IsLoaded()
    {
        var result = OpenApiSpecLoader.Load(GeneratorFixtureFiles.Modern);
        var endpoints = OpenApiSpecLoader.GetEndpoints(result.Document);

        result.Converted.Should().BeTrue();
        result.SourceVersion.Should().Be("3.1.0");
        endpoints.Select(e => e.OperationId).Should().Equal("createShipment", "DeleteApiShipmentsByShipmentId");
        endpoints[1].RequiresAuth.Should().BeFalse();
    }

    [Test]
    public void ProblemsInAContract_AreWarningsByDefault_AndErrorsWhenStrict()
    {
        const string spec = """
            {
              "openapi": "3.0.1", "info": { "title": "t", "version": "1" },
              "paths": { "/a": { "get": { "unknownField": 1, "responses": { "200": { "description": "ok" } } } } }
            }
            """;

        var lenient = OpenApiSpecLoader.Parse(spec, "inline");
        lenient.Warnings.Should().Contain(w => w.Contains("unknownField"));
        OpenApiSpecLoader.GetEndpoints(lenient.Document).Should().HaveCount(1);

        var strict = () => OpenApiSpecLoader.Parse(spec, "inline", new OpenApiLoadOptions { Strict = true });
        strict.Should().Throw<InvalidOperationException>().WithMessage("*inline*unknownField*");
    }

    [Test]
    public void UnsupportedVersion_FailsWithAClearMessage()
    {
        var act = () => OpenApiSpecLoader.Parse(
            """{ "openapi": "4.0.0", "info": { "title": "t", "version": "1" }, "paths": {} }""", "future.json");

        act.Should().Throw<InvalidOperationException>().WithMessage("*future.json*");
    }
}

[TestFixture]
public class SchemaExtractorTests
{
    private static SchemaExtractionResult Messy(SchemaExtractionOptions? options = null)
        => SchemaExtractor.ExtractRequestSchemas(OpenApiSpecLoader.Load(GeneratorFixtureFiles.Messy).Document, options);

    private static SchemaPropertyDefinition Property(SchemaExtractionResult result, string schema, string jsonName)
        => result.Schemas.Single(s => s.SchemaName == schema).Properties.Single(p => p.JsonName == jsonName);

    [Test]
    public void RequestSchemas_AreFoundThroughEveryKindOfBody()
    {
        Messy().Schemas.Select(s => s.SchemaName).Should().BeEquivalentTo(
            "UpdateInvoiceRequest",       // $ref (second media type as well)
            "CreateInvoiceRequest",       // allOf composition
            "InvoiceLine",                // array of $ref as the body
            "Api.Models.PaymentRequest",  // name that is not a C# identifier
            "Category", "InvoiceKind", "Api.Models.Address");
    }

    [Test]
    public void InlineRequestBody_IsReportedInsteadOfSilentlyIgnored()
        => Messy().Warnings.Should().ContainSingle(w => w.Contains("POST /api/v1/notes") && w.Contains("inline"));

    [Test]
    public void AllOf_IsFlattened_BasePropertiesFirst()
    {
        var schema = Messy().Schemas.Single(s => s.SchemaName == "CreateInvoiceRequest");

        schema.Properties.Select(p => p.JsonName).Take(4).Should().Equal("tenant_id", "correlation-id", "id", "customerId");
        schema.Properties.Single(p => p.JsonName == "tenant_id").Should().Match<SchemaPropertyDefinition>(
            p => p.Required && p.DeclaredIn == "BaseRequest");
        schema.Properties.Single(p => p.JsonName == "amount").Should().Match<SchemaPropertyDefinition>(
            p => p.Required && p.DeclaredIn == null);
    }

    [Test]
    public void Constraints_AreCarriedOver()
    {
        var result = Messy();

        Property(result, "CreateInvoiceRequest", "currencyCode").Should().Match<SchemaPropertyDefinition>(
            p => p.MinLength == 3 && p.MaxLength == 3 && p.Pattern == "^[A-Z]{3}$");
        Property(result, "CreateInvoiceRequest", "priority").Should().Match<SchemaPropertyDefinition>(
            p => p.Minimum == 3 && p.Maximum == 7);
        Property(result, "CreateInvoiceRequest", "status").AllowedValues.Should().Equal("draft", "sent");
        Property(result, "CreateInvoiceRequest", "id").ReadOnly.Should().BeTrue();
    }

    [Test]
    public void References_AreDescribedByWhatTheDtoPropertyIs()
    {
        var result = Messy();

        Property(result, "CreateInvoiceRequest", "total").Should().Match<SchemaPropertyDefinition>(
            p => p.Kind == PropertyKind.Primitive && p.ClrType == "string" && p.RefSchema == null,
            "Money is an alias of a string, not a class");
        Property(result, "CreateInvoiceRequest", "metadata").Should().Match<SchemaPropertyDefinition>(
            p => p.IsDictionary && p.ClrType == "Dictionary<string, string>");
        Property(result, "CreateInvoiceRequest", "shipTo").Should().Match<SchemaPropertyDefinition>(
            p => p.Kind == PropertyKind.Object && p.ClrType == "Address" && p.RefSchema == "Api.Models.Address" && p.Nullable,
            "a single reference wrapped in allOf is that reference");
        Property(result, "CreateInvoiceRequest", "payment").Should().Match<SchemaPropertyDefinition>(
            p => p.Kind == PropertyKind.Primitive && p.ClrType == "object",
            "an inline oneOf has no single class");
        Property(result, "Api.Models.PaymentRequest", "payment").Should().Match<SchemaPropertyDefinition>(
            p => p.Kind == PropertyKind.Primitive && p.ClrType == "Payment" && p.RefSchema == null,
            "a named union is a type but nothing a builder can construct");
        Property(result, "UpdateInvoiceRequest", "kind").Should().Match<SchemaPropertyDefinition>(
            p => p.Kind == PropertyKind.Enum && p.ClrType == "InvoiceKind");
        Property(result, "CreateInvoiceRequest", "lines").Should().Match<SchemaPropertyDefinition>(
            p => p.Kind == PropertyKind.Array && p.ElementKind == PropertyKind.Object && p.ClrType == "InvoiceLine");
        Property(result, "CreateInvoiceRequest", "tags").Should().Match<SchemaPropertyDefinition>(
            p => p.Kind == PropertyKind.Array && p.ElementKind == PropertyKind.Primitive && p.ClrType == "string");
    }

    [Test]
    public void SchemaNames_BecomeValidTypeNames()
    {
        var schema = Messy().Schemas.Single(s => s.SchemaName == "Api.Models.Address");
        schema.Name.Should().Be("Address");
    }

    [Test]
    public void TypeMappings_OverrideTheDefaults_FormatBeforeType()
    {
        var mapped = Messy(new SchemaExtractionOptions
        {
            TypeMappings = new Dictionary<string, string>
            {
                ["string:uuid"] = "Guid",
                ["number:double"] = "double",
                ["integer"] = "short",
                ["number"] = "float"
            }
        });

        Property(mapped, "CreateInvoiceRequest", "customerId").ClrType.Should().Be("Guid");
        Property(mapped, "CreateInvoiceRequest", "amount").ClrType.Should().Be("double");
        Property(mapped, "UpdateInvoiceRequest", "amount").ClrType.Should().Be("float");
        Property(mapped, "CreateInvoiceRequest", "priority").ClrType.Should().Be("short");
        Property(mapped, "UpdateInvoiceRequest", "accountId").ClrType.Should().Be("long", "int64 keeps its built-in mapping");

        var defaults = Messy();
        Property(defaults, "CreateInvoiceRequest", "customerId").ClrType.Should().Be("string");
        Property(defaults, "CreateInvoiceRequest", "amount").ClrType.Should().Be("decimal");
    }

    [Test]
    public void PropertyNaming_IsConfigurable()
    {
        Property(Messy(), "CreateInvoiceRequest", "customer_name").Name.Should().Be("Customer_name");
        Property(Messy(new SchemaExtractionOptions { PropertyNaming = PropertyNaming.PascalCase }),
            "CreateInvoiceRequest", "customer_name").Name.Should().Be("CustomerName");
    }

    [Test]
    public void ExclusiveIntegerBounds_BecomeInclusive()
    {
        var result = SchemaExtractor.ExtractRequestSchemas(OpenApiSpecLoader.Load(GeneratorFixtureFiles.Modern).Document);
        var parcels = Property(result, "CreateShipment", "parcels");

        parcels.Minimum.Should().Be(1);
        parcels.Maximum.Should().Be(4);
    }
}

[TestFixture]
public class BuilderScaffolderTests
{
    private static IReadOnlyDictionary<string, string> MessyBuilders(BuilderOptions? options = null)
        => BuilderScaffolder.GenerateBuilders(
            SchemaExtractor.ExtractRequestSchemas(OpenApiSpecLoader.Load(GeneratorFixtureFiles.Messy).Document).Schemas,
            "Dto.Ns", "Builder.Ns", "messy-service.json", options ?? new BuilderOptions());

    [Test]
    public void Output_IsDeterministic()
        => MessyBuilders().Should().BeEquivalentTo(MessyBuilders());

    [Test]
    public void OneBuilderPerObjectSchema_NoneForEnumsOrUnions()
        => MessyBuilders().Keys.Should().BeEquivalentTo(
            "UpdateInvoiceRequestBuilder.g.cs", "CreateInvoiceRequestBuilder.g.cs", "InvoiceLineBuilder.g.cs",
            "PaymentRequestBuilder.g.cs", "CategoryBuilder.g.cs", "AddressBuilder.g.cs");

    [Test]
    public void RecursiveReference_GetsNoDefault()
    {
        var category = MessyBuilders()["CategoryBuilder.g.cs"];

        category.Should().Contain("// Parent: recursive reference back to Category");
        category.Should().NotContain("_instance.Parent = new CategoryBuilder().Build();");
        MessyBuilders()["UpdateInvoiceRequestBuilder.g.cs"].Should()
            .Contain("_instance.Category = new CategoryBuilder().Build();", "only the edge that closes the loop is cut");
    }

    [Test]
    public void IndirectRecursion_IsCutToo()
    {
        var a = new SchemaDefinition("A", false, [], [Object("B", "B")]);
        var b = new SchemaDefinition("B", false, [], [Object("C", "C")]);
        var c = new SchemaDefinition("C", false, [], [Object("A", "A"), Object("Leaf", "Leaf")]);
        var leaf = new SchemaDefinition("Leaf", false, [], []);

        var builders = BuilderScaffolder.GenerateBuilders([a, b, c, leaf], "D", "B", "inline");

        builders["ABuilder.g.cs"].Should().Contain("// B: recursive reference back to A");
        builders["CBuilder.g.cs"].Should().Contain("// A: recursive reference back to C")
            .And.Contain("_instance.Leaf = new LeafBuilder().Build();");

        static SchemaPropertyDefinition Object(string name, string type)
            => new(name, name.ToLowerInvariant(), PropertyKind.Object, type, type, PropertyKind.Primitive, false, true, null);
    }

    [Test]
    public void Defaults_RespectTheContract()
    {
        var builder = MessyBuilders()["CreateInvoiceRequestBuilder.g.cs"];

        builder.Should().Contain("// CustomerId: no safe default", "an id of another entity cannot be invented")
            .And.Contain("// Id: read-only in the contract")
            .And.Contain("_instance.Amount = Math.Round(Faker.Random.Decimal(0.5m, 50), 2);")
            .And.Contain("_instance.DueDate = DateTime.UtcNow.ToString(\"yyyy-MM-dd\");")
            .And.Contain("_instance.Customer_name = Fit(Faker.Name.FullName(), 0, 12);")
            .And.Contain("_instance.BillingAddress = Fit(Faker.Lorem.Word(), 20, 40);")
            .And.Contain("_instance.Status = Faker.PickRandom(new[] { \"draft\", \"sent\" });")
            .And.Contain("_instance.Priority = Faker.Random.Int(3, 7);")
            .And.Contain("_instance.Copies = Faker.Random.Int(250, 349);")
            .And.Contain("_instance.Website = Faker.Internet.Url();")
            .And.Contain("the contract requires the pattern ^[A-Z]{3}$")
            .And.Contain("private static string Fit(string value, int minLength, int maxLength)");

        MessyBuilders()["CategoryBuilder.g.cs"].Should().NotContain("Fit(", "the helper is only emitted where it is used");
    }

    [Test]
    public void Collections_AreNullSafe()
    {
        var builder = MessyBuilders()["CreateInvoiceRequestBuilder.g.cs"];

        builder.Should().Contain("(_instance.Lines ??= new List<InvoiceLine>()).Add(value);")
            .And.Contain("_instance.Lines?.Clear();")
            .And.Contain("public CreateInvoiceRequestBuilder WithMetadata(Dictionary<string, string> value)");
    }

    [Test]
    public void ProductRules_WinOverBuiltInHeuristics_FirstMatchWins()
    {
        var options = new BuilderOptions
        {
            DefaultRules =
            [
                new DefaultValueRule { Type = "string", Name = "sku", Expression = "\"SKU-1\"" },
                new DefaultValueRule { Type = "string", NameContains = "sku", Expression = "\"never\"" },
                new DefaultValueRule { Type = "int", NameContains = "quantity", SchemaContains = "Line", Expression = "7" },
                new DefaultValueRule { Type = "string", NameEndsWith = "name", Schema = "Category", Expression = null }
            ]
        };

        var builders = MessyBuilders(options);

        builders["InvoiceLineBuilder.g.cs"].Should().Contain("_instance.Sku = \"SKU-1\";").And.Contain("_instance.Quantity = 7;");
        builders["CategoryBuilder.g.cs"].Should().Contain("// Name: no safe default — provide via WithName(...)");
        MessyBuilders()["InvoiceLineBuilder.g.cs"].Should().Contain("_instance.Quantity = Faker.Random.Int(1, 5);");
    }

    [Test]
    public void Framework_HasNoProductSpecificDefaults()
    {
        var product = new SchemaDefinition("CreateProductRequest", false, [],
        [
            Text("Name", "name"), Text("Description", "description"), Text("Category", "category"), Text("Role", "role"),
            new SchemaPropertyDefinition("Stock", "stock", PropertyKind.Primitive, "int", null, PropertyKind.Primitive, false, true, null)
        ]);

        var builder = BuilderScaffolder.GenerateBuilders([product], "D", "B", "inline")["CreateProductRequestBuilder.g.cs"];

        builder.Should().NotContain("Faker.Commerce").And.NotContain("\"User\"");
        builder.Should().Contain("_instance.Stock = Faker.Random.Int(1, 100);");

        static SchemaPropertyDefinition Text(string name, string json)
            => new(name, json, PropertyKind.Primitive, "string", null, PropertyKind.Primitive, false, true, null);
    }

    [Test]
    public void Header_NamesTheContractSchemaAndTheRegenerateCommand()
    {
        var builder = MessyBuilders(new BuilderOptions { RegenerateHint = "make gen" })["AddressBuilder.g.cs"];

        builder.Should().StartWith("// <auto-generated>")
            .And.Contain("//     Source: messy-service.json (schema: Api.Models.Address)")
            .And.Contain("//     Regenerate: make gen")
            .And.Contain("public partial class AddressBuilder");
    }
}

[TestFixture]
public class TestCaseScaffolderTests
{
    private static string MessyScaffold()
    {
        var endpoints = OpenApiSpecLoader.GetEndpoints(OpenApiSpecLoader.Load(GeneratorFixtureFiles.Messy).Document);
        return TestCaseScaffolder.GenerateCSharpTestClass(
            TestCaseScaffolder.GenerateTestCases(endpoints, "MessyService"), "Tests.Ns");
    }

    [Test]
    public void Output_IsDeterministic_NoTimestamp()
    {
        var scaffold = MessyScaffold();

        scaffold.Should().Be(MessyScaffold());
        scaffold.Should().NotContain("// Generated:");
    }

    [Test]
    public void TestNames_AreValidAndUniqueIdentifiers()
    {
        var names = Regex.Matches(MessyScaffold(), @"public async Task (\S+)\(\)").Select(m => m.Groups[1].Value).ToList();

        names.Should().NotBeEmpty().And.OnlyHaveUniqueItems();
        names.Should().OnlyContain(n => Regex.IsMatch(n, "^[A-Za-z_][A-Za-z0-9_]*$"));
        names.Should().Contain("InvoicesUpdateOne_ReturnsNoContent", "'invoices.update-one' is not an identifier")
            .And.Contain("CreateInvoices_ReturnsAccepted")
            .And.Contain("CreateInvoices_ReturnsAccepted_2", "two operations share an operationId");
    }

    [Test]
    public void NonStatusResponses_ProduceNoTestCase()
        => MessyScaffold().Should().NotContain("ReturnsStatus0").And.NotContain("HTTP 0");

    [Test]
    public void AnonymousOperation_GetsNoUnauthorizedTest()
    {
        var scaffold = MessyScaffold();

        scaffold.Should().Contain("GetHealth_ReturnsOk").And.NotContain("GetHealth_WithoutToken");
        scaffold.Should().Contain("PostApiV1Invoices_WithoutToken_ReturnsUnauthorized");
    }

    [Test]
    public void Fixture_IsTiedToItsService()
        => MessyScaffold().Should().Contain("[RequiresServices(\"MessyService\")]")
            .And.Contain("public class MessyServiceGeneratedTests : BaseTest");
}

[TestFixture]
public class GeneratorRunnerTests
{
    private const string Catalog = """
        {
          // comments are allowed in the catalog
          "ContractsDir": "contracts",
          "Services": {
            "MessyService":  { "Key": "messy", "BaseUrl": "http://localhost:1", "Contract": "messy-service.json" },
            "ModernService": { "Key": "modern", "BaseUrl": "http://localhost:2", "Contract": "modern-service.yaml" },
            "LegacyService": { "Key": "legacy", "BaseUrl": "http://localhost:3" }
          }
        }
        """;

    private const string Config = """
        {
          "catalog": "services.catalog.json",
          "services": [ { "name": "modernservice", "propertyNaming": "PascalCase", "typeMappings": { "string:uuid": "Guid" } } ],
          "builders": { "outputDir": "out/Builders/{service}", "namespace": "B.{service}", "dtoNamespace": "D.{service}" },
          "scaffolds": { "outputDir": "out/Scaffolds", "namespace": "T.{service}" }
        }
        """;

    private static TempDirectory Workspace(string config = Config, string catalog = Catalog)
    {
        var workspace = new TempDirectory();
        workspace.Write("generator.json", config);
        workspace.Write("services.catalog.json", catalog);
        workspace.Write("contracts/messy-service.json", File.ReadAllText(GeneratorFixtureFiles.Messy));
        workspace.Write("contracts/modern-service.yaml", File.ReadAllText(GeneratorFixtureFiles.Modern));
        return workspace;
    }

    private static (GeneratorRunResult Result, string Output, string Error) Run(
        TempDirectory workspace, bool check = false, bool? strict = null, params string[] services)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var result = GeneratorRunner.Run(new GeneratorRunOptions
        {
            ConfigPath = Path.Combine(workspace.Path, "generator.json"),
            Services = services,
            Check = check,
            Strict = strict,
            Output = output,
            Error = error
        });
        return (result, output.ToString(), error.ToString());
    }

    [Test]
    public void Catalog_DrivesTheServices_EntriesOverrideByName()
    {
        using var workspace = Workspace();

        var (result, output, _) = Run(workspace);

        result.ExitCode.Should().Be(0);
        result.Builders.Should().Be(8);
        output.Should().Contain("[LegacyService] no 'Contract' in the catalog");
        File.Exists(Path.Combine(workspace.Path, "out/Builders/MessyService/CreateInvoiceRequestBuilder.g.cs")).Should().BeTrue();
        File.Exists(Path.Combine(workspace.Path, "out/Scaffolds/ModernServiceGeneratedTests.cs.txt")).Should().BeTrue();

        // the "modernservice" entry applies to the catalog's ModernService (names are case-insensitive)
        File.ReadAllText(Path.Combine(workspace.Path, "out/Builders/ModernService/CreateShipmentBuilder.g.cs"))
            .Should().Contain("WithShipmentReference(Guid value)").And.Contain("namespace B.ModernService;");
        result.Warnings.Should().Contain(w => w.StartsWith("[MessyService]") && w.Contains("inline"));
    }

    [Test]
    public void SecondRun_ChangesNothing()
    {
        using var workspace = Workspace();
        Run(workspace);

        var (result, _, _) = Run(workspace);

        result.Changed.Should().BeEmpty();
        result.Orphaned.Should().BeEmpty();
    }

    [Test]
    public void Check_WritesNothing_AndFailsOnStaleFiles()
    {
        using var workspace = Workspace();

        var (fresh, _, freshError) = Run(workspace, check: true);
        fresh.ExitCode.Should().Be(1);
        freshError.Should().Contain("(missing)");
        Directory.Exists(Path.Combine(workspace.Path, "out")).Should().BeFalse("--check never writes");

        Run(workspace).Result.ExitCode.Should().Be(0);
        var (upToDate, output, _) = Run(workspace, check: true);
        upToDate.ExitCode.Should().Be(0);
        output.Should().Contain("Up to date");

        var edited = Path.Combine(workspace.Path, "out/Builders/MessyService/CategoryBuilder.g.cs");
        File.AppendAllText(edited, "// edited by hand");
        workspace.Write("out/Builders/MessyService/GoneBuilder.g.cs", "// schema was deleted from the contract");

        var (stale, _, staleError) = Run(workspace, check: true);
        stale.ExitCode.Should().Be(1);
        stale.Changed.Should().Equal("out/Builders/MessyService/CategoryBuilder.g.cs");
        stale.Orphaned.Should().Equal("out/Builders/MessyService/GoneBuilder.g.cs");
        staleError.Should().Contain("(differs)").And.Contain("(no longer generated)");
        File.ReadAllText(edited).Should().EndWith("// edited by hand");
    }

    [Test]
    public void Check_IgnoresLineEndingDifferences()
    {
        using var workspace = Workspace();
        Run(workspace);
        var file = Path.Combine(workspace.Path, "out/Builders/MessyService/CategoryBuilder.g.cs");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\r\n", "\n").Replace("\n", "\r\n"));

        Run(workspace, check: true).Result.ExitCode.Should().Be(0);
    }

    [Test]
    public void Regeneration_RemovesOrphanedFiles()
    {
        using var workspace = Workspace();
        Run(workspace);
        var orphan = workspace.Write("out/Builders/MessyService/GoneBuilder.g.cs", "// stale");
        var custom = workspace.Write("out/Builders/MessyService/Custom.cs", "// hand-written, not generated");

        Run(workspace).Result.Orphaned.Should().Equal("out/Builders/MessyService/GoneBuilder.g.cs");

        File.Exists(orphan).Should().BeFalse();
        File.Exists(custom).Should().BeTrue("only generated files are removed");
    }

    [Test]
    public void ServiceFilter_TouchesOnlyThatService()
    {
        using var workspace = Workspace();

        var (result, output, _) = Run(workspace, services: "MESSYSERVICE");

        result.ExitCode.Should().Be(0);
        output.Should().Contain("[MessyService]").And.NotContain("[ModernService]");
        Directory.Exists(Path.Combine(workspace.Path, "out/Builders/ModernService")).Should().BeFalse();
    }

    [Test]
    public void UnknownServiceFilter_IsAUsageError()
    {
        using var workspace = Workspace();

        var (result, _, error) = Run(workspace, services: "Nope");

        result.ExitCode.Should().Be(2);
        error.Should().Contain("Unknown service(s): Nope").And.Contain("MessyService");
    }

    [Test]
    public void MissingContract_FailsTheRun_ButOtherServicesAreGenerated()
    {
        using var workspace = Workspace();
        File.Delete(Path.Combine(workspace.Path, "contracts/modern-service.yaml"));
        workspace.Write("out/Builders/ModernService/CreateShipmentBuilder.g.cs", "// from an earlier run");

        var (result, _, error) = Run(workspace);

        result.ExitCode.Should().Be(1, "a missing contract is an error, not a skipped service");
        error.Should().Contain("[ModernService] contract file not found");
        File.Exists(Path.Combine(workspace.Path, "out/Builders/MessyService/CategoryBuilder.g.cs")).Should().BeTrue();
        File.Exists(Path.Combine(workspace.Path, "out/Builders/ModernService/CreateShipmentBuilder.g.cs"))
            .Should().BeTrue("files of a service that failed are left alone");
    }

    [Test]
    public void BrokenContract_IsReportedPerService()
    {
        using var workspace = Workspace();
        workspace.Write("contracts/messy-service.json", "{ not json");

        var (result, _, error) = Run(workspace);

        result.ExitCode.Should().Be(1);
        error.Should().Contain("[MessyService]").And.Contain("messy-service.json");
        result.Builders.Should().Be(2, "ModernService is still generated");
    }

    [Test]
    public void Strict_TurnsReaderProblemsIntoErrors()
    {
        using var workspace = Workspace();
        var contract = File.ReadAllText(GeneratorFixtureFiles.Messy).Replace("\"deprecated\": false,", string.Empty)
            .Replace("\"info\": {", "\"info\": { \"unknownField\": 1,");
        workspace.Write("contracts/messy-service.json", contract);

        Run(workspace).Result.ExitCode.Should().Be(0);
        var (strict, _, error) = Run(workspace, strict: true);

        strict.ExitCode.Should().Be(1);
        error.Should().Contain("unknownField");
    }

    [Test]
    public void LegacyConfig_WithSwaggerDirAndServices_StillWorks()
    {
        const string legacy = """
            {
              "swaggerDir": "contracts",
              "services": [ { "name": "MessyService", "swagger": "messy-service.json" } ],
              "builders": { "outputDir": "out/{service}", "namespace": "B.{service}", "dtoNamespace": "D.{service}" }
            }
            """;
        using var workspace = Workspace(legacy);

        var (result, _, _) = Run(workspace);

        result.ExitCode.Should().Be(0);
        result.Builders.Should().Be(6);
        result.TestCases.Should().Be(0);
    }

    [TestCase("{ \"builders\": { \"outputDir\": \"o\", \"namespace\": \"n\", \"dtoNamespace\": \"d\" } }", "'services' must list at least one service")]
    [TestCase("{ \"catalog\": \"services.catalog.json\" }", "nothing to generate")]
    [TestCase("{ \"catalog\": \"missing.json\", \"scaffolds\": { \"outputDir\": \"o\", \"namespace\": \"n\" } }", "Service catalog not found")]
    [TestCase("{ \"catalog\": \"services.catalog.json\", \"propertyNaming\": \"snake\", \"scaffolds\": { \"outputDir\": \"o\", \"namespace\": \"n\" } }", "'propertyNaming' must be")]
    [TestCase("{ broken", "Invalid generator config")]
    public void InvalidConfig_IsAUsageError(string config, string expectedMessage)
    {
        using var workspace = Workspace(config);

        var (result, _, error) = Run(workspace);

        result.ExitCode.Should().Be(2);
        error.Should().Contain(expectedMessage);
    }
}
