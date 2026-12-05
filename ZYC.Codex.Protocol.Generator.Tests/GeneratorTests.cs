using Newtonsoft.Json.Linq;
using ZYC.Codex.Protocol.Generator.Generation;
using ZYC.Codex.Protocol.Generator.Model;
using ZYC.Codex.Protocol.Generator.Naming;
using ZYC.Codex.Protocol.Generator.Schema;
using ZYC.CoreToolkit;

namespace ZYC.Codex.Protocol.Generator.Tests;

public class GeneratorTests
{
    private static string SolutionPath => IOTools.GetSlnxFolderPath()
        ?? throw new InvalidOperationException("Cannot locate the solution directory for generator tests.");

    private static string GeneratorProjectPath => Path.Combine(SolutionPath, "ZYC.Codex.Protocol.Generator");
    private static string TestProjectPath => Path.Combine(SolutionPath, "ZYC.Codex.Protocol.Generator.Tests");
    private static string ProtocolProjectPath => Path.Combine(SolutionPath, "ZYC.Codex.Protocol");

    private static string ProtocolSchemasJsonPath =>
        Path.Combine(GeneratorProjectPath, "json-schema", "codex_app_server_protocol.schemas.json");

    private static string ProtocolV2SchemasJsonPath =>
        Path.Combine(GeneratorProjectPath, "json-schema", "codex_app_server_protocol.v2.schemas.json");

    private static string BasicFixtureJsonPath => Path.Combine(TestProjectPath, "Fixtures", "basic.json");
    private static string GeneratedFixturesPath => Path.Combine(TestProjectPath, "GeneratedFixtures");

    private static async Task<IReadOnlyList<TypeModel>> Analyze(string json)
    {
        return new SchemaAnalyzer(await SchemaLoader.ParseAsync(json)).Analyze();
    }

    [Fact]
    public async Task FullBundleIsDeterministicAndCheckedInFilesAreCurrent()
    {
        var first = new CSharpGenerator().Generate(new SchemaAnalyzer(await SchemaLoader.LoadAsync(ProtocolSchemasJsonPath)).Analyze());
        var second = new CSharpGenerator().Generate(new SchemaAnalyzer(await SchemaLoader.LoadAsync(ProtocolSchemasJsonPath)).Analyze());
        Assert.Equal(first.Keys, second.Keys);
        var output = ProtocolProjectPath;
        Assert.Equal(first.Count, Directory.GetFiles(output, "*.g.cs").Length);
        foreach (var (file, content) in first)
        {
            Assert.Equal(content, second[file]);
            Assert.Equal(content, await File.ReadAllTextAsync(Path.Combine(output, file)));
        }

        Assert.Contains("public abstract class ClientRequest", first["ClientRequest.g.cs"]);
        Assert.Contains("[JsonIgnore]\n    public abstract RequestId Id { get; set; }", first["ClientRequest.g.cs"]);
        Assert.Contains("[JsonIgnore]\n    public abstract string Method { get; }", first["ClientRequest.g.cs"]);
        Assert.Contains("public override RequestId Id { get; set; }", first["InitializeRequest.g.cs"]);
        Assert.Contains("public override string Method => \"initialize\";", first["InitializeRequest.g.cs"]);
        Assert.DoesNotContain("public abstract RequestId Id", first["ServerRequest.g.cs"]);
        Assert.Contains("public string Token { get; set; }", first["AttestationGenerateResponse.g.cs"]);
        Assert.DoesNotContain("V2RequestId.g.cs", first.Keys);
    }

    [Fact]
    public async Task ClientRequestBaseDeclaresAbstractIdAndMethodOverriddenByBranchesAsync()
    {
        // The second branch owns a public "MethodValue", so the private wire member must take another name.
        var models = await Analyze(ClientRequestFixture(
            """{"id":{"$ref":"#/definitions/RequestId"},"method":{"type":"string","enum":["alias"]},"methodValue":{"type":"string"}}""",
            """["id","method"]"""));
        var union = Assert.IsType<UnionTypeModel>(models.Single(m => m.Name == "ClientRequest"));
        Assert.Equal(new[] { "id", "method" }, union.BaseProperties!.Select(p => p.JsonName));

        var files = new CSharpGenerator().Generate(models);
        var baseCode = files["ClientRequest.g.cs"];
        Assert.Contains("[JsonIgnore]\n    public abstract RequestId Id { get; set; }", baseCode);
        Assert.Contains("[JsonIgnore]\n    public abstract string Method { get; }", baseCode);

        var ping = files["PingRequest.g.cs"];
        Assert.Contains("public override RequestId Id { get; set; } = default!;", ping);
        Assert.Contains("[JsonIgnore]\n    public override string Method => \"ping\";", ping);
        Assert.Contains(
            "[JsonPropertyName(\"method\")]\n    [JsonInclude]\n    [JsonRequired]\n    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]\n    private string MethodValue\n",
            ping);
        Assert.Contains("throw new JsonException(\"Expected PingRequest.method to be ping.\");", ping);

        var alias = files["AliasRequest.g.cs"];
        Assert.Contains("public Optional<string> MethodValue { get; set; }", alias);
        Assert.Contains("private string MethodValue2", alias);
    }

    [Theory]
    [InlineData("""{"method":{"type":"string","enum":["alias"]}}""", """["method"]""", "must be a required property")]
    [InlineData("""{"id":{"$ref":"#/definitions/RequestId"},"method":{"type":"string","enum":["alias"]}}""", """["method"]""", "must be a required property")]
    [InlineData("""{"id":{"type":"string"},"method":{"type":"string","enum":["alias"]}}""", """["id","method"]""", "is not declared identically")]
    public async Task ClientRequestBaseMembersMustBeSharedByEveryBranchAsync(string properties, string required, string reason)
    {
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() =>
            Analyze(ClientRequestFixture(properties, required)));
        Assert.Contains(reason, exception.Message);
    }

    private static string ClientRequestFixture(string secondBranchProperties, string secondBranchRequired)
    {
        return
            "{\"definitions\":{" +
            "\"RequestId\":{\"anyOf\":[{\"type\":\"string\"},{\"type\":\"integer\",\"format\":\"int64\"}]}," +
            "\"ClientRequest\":{\"oneOf\":[" +
            "{\"title\":\"PingRequest\",\"type\":\"object\",\"properties\":{\"id\":{\"$ref\":\"#/definitions/RequestId\"},\"method\":{\"type\":\"string\",\"enum\":[\"ping\"]}},\"required\":[\"id\",\"method\"]}," +
            "{\"title\":\"AliasRequest\",\"type\":\"object\",\"properties\":" + secondBranchProperties + ",\"required\":" + secondBranchRequired + "}" +
            "]}}}";
    }

    [Fact]
    public async Task StandaloneV2BundleAlsoGenerates()
    {
        var schema = await SchemaLoader.LoadAsync(ProtocolV2SchemasJsonPath);
        var files = new CSharpGenerator().Generate(new SchemaAnalyzer(schema).Analyze());
        Assert.Contains("ThreadStartParams.g.cs", files.Keys);
        Assert.Contains("InitializeParams.g.cs", files.Keys);
    }

    [Fact]
    public async Task BasicFixtureGeneratedFilesAreCurrent()
    {
        var schema = await SchemaLoader.LoadAsync(BasicFixtureJsonPath);
        var files = new CSharpGenerator().Generate(new SchemaAnalyzer(schema).Analyze());
        foreach (var (file, content) in files)
        {
            Assert.Equal(content,
                await File.ReadAllTextAsync(Path.Combine(GeneratedFixturesPath, file)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThreadItemsListCursorSupportsStringAndAnchorAsync(bool groupedDefinitions)
    {
        // Match the string | tagged-anchor shape exported by Codex 0.164.0.
        var json = JObject.Parse(await File.ReadAllTextAsync(
            Path.Combine(TestProjectPath, "Fixtures", "thread-items-list.json")));
        if (groupedDefinitions)
        {
            json["definitions"] = new JObject { ["v2"] = json["definitions"]!.DeepClone() };
            json = JObject.Parse(json.ToString().Replace("#/definitions/", "#/definitions/v2/"));
        }

        var models = await Analyze(json.ToString());
        var cursor = Assert.IsType<UnionTypeModel>(models.Single(m => m.Name == "ThreadItemsListCursor"));
        Assert.Null(cursor.DiscriminatorProperty);
        Assert.Collection(cursor.Members,
            anchor =>
            {
                Assert.Equal(System.Text.Json.JsonValueKind.Object, anchor.Kind);
                Assert.Equal(new TypeReference(TypeKind.Named, "ThreadItemsListAnchor"), anchor.Payload);
            },
            text =>
            {
                Assert.Equal(System.Text.Json.JsonValueKind.String, text.Kind);
                Assert.Equal(new TypeReference(TypeKind.Primitive, "string"), text.Payload);
            });

        var anchorModel = Assert.IsType<UnionTypeModel>(models.Single(m => m.Name == "ThreadItemsListAnchor"));
        Assert.Equal("type", anchorModel.DiscriminatorProperty);
        Assert.Equal("item", Assert.Single(anchorModel.Members).DiscriminatorValue);
        var parameters = Assert.IsType<ObjectTypeModel>(models.Single(m => m.Name == "ThreadItemsListParams"));
        var property = Assert.Single(parameters.Properties, p => p.JsonName == "cursor");
        Assert.False(property.Required);
        Assert.Equal(new TypeReference(TypeKind.Named, "ThreadItemsListCursor").AsNullable(), property.Type);

        var files = new CSharpGenerator().Generate(models);
        Assert.Contains("implicit operator ThreadItemsListCursor(string value)", files["ThreadItemsListCursor.g.cs"]);
        Assert.Contains("public ThreadItemsListAnchor Value", files["ThreadItemsListCursorAnchor.g.cs"]);
        var converter = files["ThreadItemsListCursorJsonConverter.g.cs"];
        Assert.Contains("root.ValueKind == JsonValueKind.String", converter);
        Assert.Contains("root.ValueKind == JsonValueKind.Object", converter);
        Assert.Contains("root.Deserialize<ThreadItemsListAnchor>(options)", converter);
        Assert.Contains("JsonSerializer.Serialize(writer, concrete.Value, options);", converter);

        var definitions = groupedDefinitions ? json["definitions"]!["v2"]! : json["definitions"]!;
        var alternatives = (JArray)definitions["ThreadItemsListCursor"]!["anyOf"]!;
        definitions["ThreadItemsListCursor"]!["anyOf"] = new JArray(alternatives.Reverse());
        var reordered = new CSharpGenerator().Generate(await Analyze(json.ToString()));
        Assert.Equal(files.ToArray(), reordered.ToArray());
    }

    [Theory]
    [InlineData("{\"type\":\"integer\"}")]
    [InlineData("{\"type\":\"object\"}")]
    [InlineData("{\"type\":\"boolean\"}")]
    public async Task ThreadItemsListCursorRejectsUnsupportedAlternativesAsync(string alternative)
    {
        var json = JObject.Parse(await File.ReadAllTextAsync(
            Path.Combine(TestProjectPath, "Fixtures", "thread-items-list.json")));
        json["definitions"]!["ThreadItemsListCursor"]!["anyOf"]![1] = JToken.Parse(alternative);
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => Analyze(json.ToString()));
        Assert.Contains("#/definitions/ThreadItemsListCursor", exception.Message);
    }

    [Theory]
    [InlineData("{\"anyOf\":[{\"type\":\"string\"},{\"type\":\"integer\"}]}")]
    [InlineData("{\"oneOf\":[{\"type\":\"boolean\"},{\"type\":\"integer\"}]}")]
    [InlineData("{\"type\":\"string\",\"format\":\"new-format\"}")]
    [InlineData("{\"type\":\"object\",\"patternProperties\":{\"x\":{\"type\":\"integer\"}}}")]
    [InlineData("{\"type\":\"array\",\"items\":[{\"type\":\"string\"},{\"type\":\"boolean\"}]}")]
    [InlineData("{\"type\":\"array\"}")]
    [InlineData("{\"type\":[\"integer\",\"boolean\"]}")]
    [InlineData("{\"type\":\"integer\",\"enum\":[1,2]}")]
    [InlineData("{\"type\":\"string\",\"enum\":[\"a\",\"a\"]}")]
    [InlineData("{\"if\":{\"type\":\"string\"},\"then\":{\"minLength\":3}}")]
    [InlineData("{\"futureKeyword\":true}")]
    [InlineData("{\"type\":\"string\",\"allOf\":[{\"type\":\"string\"}]}")]
    [InlineData("false")]
    [InlineData("{\"$ref\":\"#/definitions/MissingType\"}")]
    public async Task UnsupportedPropertiesReportTypePropertyPathAndOriginalJson(string property)
    {
        var json = "{\"definitions\":{\"Broken\":{\"type\":\"object\",\"properties\":{\"value\":" + property + "}}}}";
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => Analyze(json));
        Assert.Contains("Broken.value", exception.Message);
        Assert.Contains("#/definitions/Broken/properties/value", exception.Message);
        Assert.Contains("Schema:", exception.Message);
        Assert.Contains(JToken.Parse(property).ToString(), exception.Message);
    }

    [Fact]
    public async Task DictionariesWithTypedPropertiesFailAndAnyIsExplicit()
    {
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            Analyze(
                """{"type":"object","properties":{"known":{"type":"string"}},"additionalProperties":{"type":"integer"}}"""));
        var model = Assert.IsType<ObjectTypeModel>(Assert.Single(await Analyze(
            """{"title":"AnyHolder","type":"object","properties":{"first":true,"second":{},"map":{"type":"object","additionalProperties":true}}}""")));
        Assert.Equal(TypeKind.Any, model.Properties.Single(p => p.JsonName == "first").Type.Kind);
        Assert.Equal(TypeKind.Any, model.Properties.Single(p => p.JsonName == "second").Type.Kind);
        Assert.Equal(TypeKind.Dictionary, model.Properties.Single(p => p.JsonName == "map").Type.Kind);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            Analyze("""{"definitions":{"Allowed":{"type":"string"}},"not":{}}"""));
    }

    [Fact]
    public async Task AllOfFlattensInheritedPropertiesAndRejectsDuplicatesAndCycles()
    {
        var models = await Analyze(
            """{"definitions":{"Base":{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]},"Child":{"allOf":[{"$ref":"#/definitions/Base"},{"type":"object","properties":{"b":{"type":"integer"}},"required":["b"]}]}}}""");
        var child = Assert.IsType<ObjectTypeModel>(models.Single(m => m.Name == "Child"));
        Assert.Equal(["a", "b"], child.Properties.Select(p => p.JsonName));
        Assert.All(child.Properties, p => Assert.True(p.Required));
        Assert.Null(child.BaseType);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            Analyze(
                """{"title":"Duplicate","allOf":[{"type":"object","properties":{"a":{"type":"string"}}},{"type":"object","properties":{"a":{"type":"integer"}}}]}"""));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            Analyze("""{"definitions":{"Loop":{"type":"object","allOf":[{"$ref":"#/definitions/Loop"}]}}}"""));
    }

    [Fact]
    public async Task NullableUnionsDoNotCreateUnionModels()
    {
        var models = await Analyze(
            """{"definitions":{"Foo":{"type":"object"},"Holder":{"type":"object","properties":{"first":{"anyOf":[{"$ref":"#/definitions/Foo"},{"type":"null"}]},"second":{"oneOf":[{"type":"null"},{"$ref":"#/definitions/Foo"}]}},"required":["first"]}}}""");
        var holder = Assert.IsType<ObjectTypeModel>(models.Single(m => m.Name == "Holder"));
        Assert.DoesNotContain(models, m => m is UnionTypeModel);
        Assert.All(holder.Properties, p =>
        {
            Assert.Equal(TypeKind.Nullable, p.Type.Kind);
            Assert.Equal("Foo", p.Type.Element!.Name);
        });
        Assert.True(holder.Properties.Single(p => p.JsonName == "first").Required);
        Assert.False(holder.Properties.Single(p => p.JsonName == "second").Required);
    }

    [Fact]
    public async Task OptionalPropertiesPreserveSchemaNullabilityAsync()
    {
        var models = await Analyze(
            """{"title":"Presence","type":"object","properties":{"requiredText":{"type":"string"},"requiredNullableText":{"type":["string","null"]},"optionalText":{"type":"string"},"optionalNullableText":{"type":["string","null"]},"optionalCount":{"type":"integer"},"optionalNullableCount":{"type":["integer","null"]},"optionalLiteral":{"type":"string","enum":["only"]}},"required":["requiredText","requiredNullableText"]}""");
        var model = Assert.IsType<ObjectTypeModel>(Assert.Single(models));
        Assert.Equal(TypeKind.Primitive, model.Properties.Single(p => p.JsonName == "optionalText").Type.Kind);
        Assert.Equal(TypeKind.Nullable, model.Properties.Single(p => p.JsonName == "optionalNullableText").Type.Kind);
        Assert.Null(model.Properties.Single(p => p.JsonName == "optionalLiteral").Constant);

        var code = new CSharpGenerator().Generate(models)["Presence.g.cs"];
        Assert.Contains("public string RequiredText { get; set; } = default!;", code);
        Assert.Contains("public string? RequiredNullableText { get; set; } = default!;", code);
        Assert.Contains("public Optional<string> OptionalText { get; set; }", code);
        Assert.Contains("public Optional<string?> OptionalNullableText { get; set; }", code);
        Assert.Contains("public Optional<long> OptionalCount { get; set; }", code);
        Assert.Contains("public Optional<long?> OptionalNullableCount { get; set; }", code);
        Assert.Contains("public Optional<string> OptionalLiteral { get; set; }", code);
        Assert.Contains("JsonIgnoreCondition.WhenWritingDefault", code);
        Assert.DoesNotContain("JsonIgnoreCondition.WhenWritingNull", code);
    }

    [Fact]
    public async Task OptionalSupportTypeNamesAreReservedAsync()
    {
        var models = await Analyze(
            """{"definitions":{"Optional":{"type":"object"},"OptionalJsonConverterFactory":{"type":"object"},"Holder":{"type":"object","properties":{"value":{"$ref":"#/definitions/Optional"}}}}}""");
        var files = new CSharpGenerator().Generate(models);
        Assert.DoesNotContain("Optional.g.cs", files.Keys);
        Assert.DoesNotContain("OptionalJsonConverterFactory.g.cs", files.Keys);
        Assert.Contains("public Optional<Optional2> Value { get; set; }", files["Holder.g.cs"]);
    }

    [Fact]
    public async Task ConstantPropertiesGenerateRequiredValidationAndReserveAttributeNamesAsync()
    {
        var models = await Analyze(
            """{"definitions":{"JsonInclude":{"type":"object"},"JsonRequired":{"type":"object"},"Fixed":{"type":"object","properties":{"kind":{"type":"string","enum":["fixed"]}},"required":["kind"]}}}""");
        var files = new CSharpGenerator().Generate(models);
        Assert.DoesNotContain("JsonInclude.g.cs", files.Keys);
        Assert.DoesNotContain("JsonRequired.g.cs", files.Keys);
        var code = files["Fixed.g.cs"];
        Assert.Contains("using System.Text.Json;", code);
        Assert.Contains("[JsonInclude]\n    [JsonRequired]\n    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]", code);
        Assert.Contains("get => \"fixed\";", code);
        Assert.Contains("private set", code);
        Assert.Contains("if (value != \"fixed\")", code);
        Assert.Contains("throw new JsonException(", code);
    }

    [Theory]
    [InlineData("Thread/startRequest", "ThreadStartRequest")]
    [InlineData("Thread/name/setRequest", "ThreadNameSetRequest")]
    [InlineData("McpServer/oauth/loginRequest", "McpServerOauthLoginRequest")]
    [InlineData("plugin/share/updateTargets", "PluginShareUpdateTargets")]
    [InlineData("123.foo-bar_baz qux", "_123FooBarBazQux")]
    [InlineData("namespace", "Namespace")]
    public void NamesAreLegalAndStable(string input, string expected)
    {
        Assert.Equal(expected, CSharpNaming.TypeName(input));
    }

    [Fact]
    public async Task DefinitionAndConverterNamesCannotCollideIncludingCaseOnlyDifferences()
    {
        var models = await Analyze(
            """{"definitions":{"Foo":{"type":"object","properties":{"foo":{"type":"string"},"a_b":{"type":"string"},"a-b":{"type":"string"},"Clone":{"type":"string"}}},"foo":{"type":"object"},"FooJsonConverter":{"enum":["a","b"],"type":"string"},"123/bad":{"type":"object"}}}""");
        var files = new CSharpGenerator().Generate(models);
        Assert.Equal(files.Count, files.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var foo = Assert.IsType<ObjectTypeModel>(models.Single(m => m.Name == "Foo"));
        Assert.Equal(foo.Properties.Count,
            foo.Properties.Select(p => p.CSharpName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(foo.Properties, p => p.CSharpName is "Foo" or "Clone");
    }

    [Fact]
    public async Task TaggedBranchAndDefinitionOrderingIsStable()
    {
        var json = JObject.Parse(
            """{"definitions":{"Message":{"oneOf":[{"title":"a/b","type":"object","properties":{"method":{"type":"string","enum":["b"]}},"required":["method"]},{"title":"a-b","type":"object","properties":{"method":{"type":"string","enum":["a"]}},"required":["method"]}]}}}""");
        var first = new CSharpGenerator().Generate(await Analyze(json.ToString()));
        var branches = (JArray)json["definitions"]!["Message"]!["oneOf"]!;
        json["definitions"]!["Message"]!["oneOf"] = new JArray(branches.Reverse());
        var second = new CSharpGenerator().Generate(await Analyze(json.ToString()));
        Assert.Equal(first.ToArray(), second.ToArray());
        var model = Assert.IsType<UnionTypeModel>((await Analyze(json.ToString())).Single(m => m.Name == "Message"));
        Assert.Equal(["a", "b"], model.Members.Select(m => m.DiscriminatorValue));
        Assert.Equal("method", model.DiscriminatorProperty);
        json["definitions"]!["Message"]!["oneOf"]![0]!["properties"]!["method"]!["enum"] = new JArray("b");
        await Assert.ThrowsAsync<NotSupportedException>(() => Analyze(json.ToString()));
    }

    [Theory]
    [InlineData("integer", "int32", "int")]
    [InlineData("integer", "int64", "long")]
    [InlineData("integer", "uint8", "byte")]
    [InlineData("integer", "uint16", "ushort")]
    [InlineData("integer", "uint32", "uint")]
    [InlineData("integer", "uint64", "ulong")]
    [InlineData("integer", "uint", "ulong")]
    [InlineData("number", "float", "float")]
    [InlineData("number", "double", "double")]
    [InlineData("string", "uuid", "Guid")]
    [InlineData("string", "date-time", "DateTimeOffset")]
    public async Task FormatsPreservePrimitiveWidthAndMeaning(string type, string format, string expected)
    {
        var models =
            await Analyze(
                """{"title":"Formatted","type":"object","properties":{"value":{"type":"TYPE","format":"FORMAT"}},"required":["value"]}"""
                    .Replace("TYPE", type).Replace("FORMAT", format));
        Assert.Equal(expected, Assert.IsType<ObjectTypeModel>(Assert.Single(models)).Properties.Single().Type.Name);
    }

    [Theory]
    [InlineData("""{"enum":[1],"format":"uint8","minimum":0.0,"type":"integer"}""")]
    [InlineData("""{"$ref":"#/definitions/Version"}""")]
    public async Task RequiredSingleValueIntegerEnumGeneratesFixedNumberAsync(string property)
    {
        var models = await Analyze(
            """{"definitions":{"Version":{"enum":[1],"format":"uint8","minimum":0.0,"type":"integer"},"Versioned":{"type":"object","properties":{"version":PROPERTY},"required":["version"]}}}"""
                .Replace("PROPERTY", property));
        var version = models.OfType<ObjectTypeModel>().Single(m => m.Name == "Versioned").Properties.Single();
        Assert.Equal(TypeKind.Primitive, version.Type.Kind);
        Assert.Equal("byte", version.Type.Name);
        Assert.Equal("1", version.Constant);

        var code = new CSharpGenerator().Generate(models)["Versioned.g.cs"];
        Assert.Contains("public byte Version", code);
        Assert.Contains("get => 1;", code);
        Assert.Contains("if (value != 1)", code);
        Assert.Contains("""throw new JsonException("Expected Versioned.version to be 1.");""", code);
    }

    [Fact]
    public async Task OptionalSingleValueIntegerEnumDegradesToIntegerPrimitiveAsync()
    {
        var models = await Analyze(
            """{"definitions":{"Versioned":{"type":"object","properties":{"version":{"enum":[1],"format":"uint8","type":"integer"}}}}}""");
        var version = models.OfType<ObjectTypeModel>().Single(m => m.Name == "Versioned").Properties.Single();
        Assert.Equal("byte", version.Type.Name);
        Assert.Null(version.Constant);
        Assert.Contains("public Optional<byte> Version { get; set; }",
            new CSharpGenerator().Generate(models)["Versioned.g.cs"]);
    }

    [Theory]
    [InlineData("""{"enum":[1,2],"type":"integer"}""")]
    [InlineData("""{"enum":["1"],"type":"integer"}""")]
    [InlineData("""{"enum":[1.5],"type":"integer"}""")]
    [InlineData("""{"enum":[1],"type":["integer","null"]}""")]
    [InlineData("""{"enum":[1]}""")]
    [InlineData("""{"enum":[1.5],"type":"number"}""")]
    public async Task OtherNonStringEnumsRemainUnsupportedAsync(string property)
    {
        var schema = """{"definitions":{"Versioned":{"type":"object","properties":{"version":PROPERTY},"required":["version"]}}}"""
            .Replace("PROPERTY", property);
        await Assert.ThrowsAsync<NotSupportedException>(() => Analyze(schema));
    }

    [Theory]
    [InlineData("""{"const":false,"type":"boolean"}""", "bool", "false")]
    [InlineData("""{"const":2,"format":"uint8","type":"integer"}""", "byte", "2")]
    public async Task RequiredConstGeneratesFixedPrimitiveAsync(string property, string type, string constant)
    {
        var models = await Analyze(
            """{"definitions":{"Fixed":{"type":"object","properties":{"value":PROPERTY,"other":PROPERTY},"required":["value"]}}}"""
                .Replace("PROPERTY", property));
        var model = models.OfType<ObjectTypeModel>().Single(m => m.Name == "Fixed");
        var value = model.Properties.Single(p => p.JsonName == "value");
        Assert.Equal(new TypeReference(TypeKind.Primitive, type), value.Type);
        Assert.Equal(constant, value.Constant);
        Assert.Null(model.Properties.Single(p => p.JsonName == "other").Constant);

        var code = new CSharpGenerator().Generate(models)["Fixed.g.cs"];
        Assert.Contains($"public {type} Value\n", code);
        Assert.Contains($"get => {constant};", code);
        Assert.Contains($"if (value != {constant})", code);
        Assert.Contains($"public Optional<{type}> Other {{ get; set; }}", code);
    }

    [Theory]
    [InlineData("""{"const":"a","type":"string"}""")]
    [InlineData("""{"const":1,"type":"boolean"}""")]
    [InlineData("""{"const":1.5,"type":"integer"}""")]
    [InlineData("""{"const":false,"type":["boolean","null"]}""")]
    [InlineData("""{"const":false}""")]
    [InlineData("""{"const":1,"enum":[1],"type":"integer"}""")]
    public async Task OtherConstValuesRemainUnsupportedAsync(string property)
    {
        var schema = """{"definitions":{"Fixed":{"type":"object","properties":{"value":PROPERTY},"required":["value"]}}}"""
            .Replace("PROPERTY", property);
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => Analyze(schema));
        Assert.Contains("#/definitions/Fixed/properties/value", exception.Message);
    }

    // Match the DynamicToolCallResponse shape exported by Codex 0.174.0: anyOf lists the reply shapes, and oneOf
    // only requires the property that selects one of them.
    private static string DynamicToolCallResponseFixture =>
        """{"definitions":{"DynamicToolCallContentItems":{"type":"object","properties":{"contentItems":{"type":"array","items":{"type":"string"}},"success":{"type":"boolean"}},"required":["contentItems","success"]},"DynamicToolCallResponse":{"anyOf":[{"$ref":"#/definitions/DynamicToolCallContentItems"},{"type":"object","properties":{"structuredContent":true,"success":{"type":"boolean"}},"required":["structuredContent","success"]},{"type":"object","properties":{"errorMessage":{"type":"string"},"success":{"const":false,"type":"boolean"}},"required":["errorMessage","success"]}],"oneOf":[{"required":["contentItems"],"title":"ContentItemsDynamicToolCallResponse"},{"required":["structuredContent"],"title":"StructuredContentDynamicToolCallResponse"},{"required":["errorMessage"],"title":"ErrorMessageDynamicToolCallResponse"}],"description":"A dynamic tool reply.","title":"DynamicToolCallResult"}}}""";

    [Fact]
    public async Task OneOfSelectorsPickAnyOfBranchesByRequiredPropertyAsync()
    {
        var models = await Analyze(DynamicToolCallResponseFixture);
        var union = Assert.IsType<UnionTypeModel>(models.Single(m => m.Name == "DynamicToolCallResponse"));
        Assert.Null(union.DiscriminatorProperty);
        Assert.Equal(
            ["ContentItemsDynamicToolCallResponse", "ErrorMessageDynamicToolCallResponse", "StructuredContentDynamicToolCallResponse"],
            union.Members.Select(m => m.TypeName));
        Assert.All(union.Members, m => Assert.Null(m.Payload));
        Assert.Equal(["errorMessage", "!contentItems", "!structuredContent"],
            union.Members.Single(m => m.DiscriminatorValue == "errorMessage").Tests
                .Select(t => (t.Exists ? "" : "!") + string.Join(".", t.Path)));

        var error = Assert.IsType<ObjectTypeModel>(models.Single(m => m.Name == "ErrorMessageDynamicToolCallResponse"));
        Assert.Equal("DynamicToolCallResponse", error.BaseType);
        var success = error.Properties.Single(p => p.JsonName == "success");
        Assert.Equal(new TypeReference(TypeKind.Primitive, "bool"), success.Type);
        Assert.Equal("false", success.Constant);
        var structured = Assert.IsType<ObjectTypeModel>(
            models.Single(m => m.Name == "StructuredContentDynamicToolCallResponse"));
        Assert.Equal(TypeKind.Any, structured.Properties.Single(p => p.JsonName == "structuredContent").Type.Kind);

        var files = new CSharpGenerator().Generate(models);
        Assert.Contains("public abstract class DynamicToolCallResponse", files["DynamicToolCallResponse.g.cs"]);
        Assert.Contains("public class ContentItemsDynamicToolCallResponse : DynamicToolCallResponse",
            files["ContentItemsDynamicToolCallResponse.g.cs"]);
        Assert.DoesNotContain("ContentItemsDynamicToolCallResponseJsonConverter.g.cs", files.Keys);
        var errorCode = files["ErrorMessageDynamicToolCallResponse.g.cs"];
        Assert.Contains("get => false;", errorCode);
        Assert.Contains(
            """throw new JsonException("Expected ErrorMessageDynamicToolCallResponse.success to be false.");""",
            errorCode);
        var converter = files["DynamicToolCallResponseJsonConverter.g.cs"];
        Assert.Contains("root.Deserialize<ErrorMessageDynamicToolCallResponse>(options)", converter);
        Assert.Contains("!root.TryGetProperty(\"errorMessage\"", converter);
        Assert.Contains("case StructuredContentDynamicToolCallResponse concrete:", converter);

        // Branch order changes neither names nor matching.
        var json = JObject.Parse(DynamicToolCallResponseFixture);
        var response = json["definitions"]!["DynamicToolCallResponse"]!;
        foreach (var key in new[] { "anyOf", "oneOf" })
        {
            response[key] = new JArray(((JArray)response[key]!).Reverse());
        }

        var reordered = new CSharpGenerator().Generate(await Analyze(json.ToString()));
        Assert.Equal(files.ToArray(), reordered.ToArray());
    }

    [Theory]
    [InlineData(0, """{"required":["contentItems"],"type":"object"}""")]
    [InlineData(0, """{"required":["contentItems","success"]}""")]
    [InlineData(1, """{"required":["success"]}""")]
    [InlineData(2, null)]
    public async Task OneOfBesideAnyOfMustOnlySelectAnyOfBranchesAsync(int index, string? selector)
    {
        var json = JObject.Parse(DynamicToolCallResponseFixture);
        var selectors = (JArray)json["definitions"]!["DynamicToolCallResponse"]!["oneOf"]!;
        if (selector == null)
        {
            selectors.RemoveAt(index);
        }
        else
        {
            selectors[index] = JToken.Parse(selector);
        }

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => Analyze(json.ToString()));
        Assert.Contains("Simultaneous oneOf and anyOf", exception.Message);
        Assert.Contains("#/definitions/DynamicToolCallResponse", exception.Message);
    }

    [Fact]
    public async Task GenerationOnlyCleansTopLevelGeneratedFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "codex-generator-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "nested"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Old.g.cs"), "stale");
            await File.WriteAllTextAsync(Path.Combine(directory, "Manual.cs"), "keep");
            await File.WriteAllTextAsync(Path.Combine(directory, "nested", "Keep.g.cs"), "keep");
            new CSharpGenerator().Write(await Analyze("""{"title":"Fresh","type":"object"}"""), directory);
            Assert.False(File.Exists(Path.Combine(directory, "Old.g.cs")));
            Assert.True(File.Exists(Path.Combine(directory, "Fresh.g.cs")));
            Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(directory, "Manual.cs")));
            Assert.True(File.Exists(Path.Combine(directory, "nested", "Keep.g.cs")));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
