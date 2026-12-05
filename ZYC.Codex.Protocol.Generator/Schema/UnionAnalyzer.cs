using System.Text.Json;
using NJsonSchema;
using Newtonsoft.Json.Linq;
using ZYC.Codex.Protocol.Generator.Model;

namespace ZYC.Codex.Protocol.Generator.Schema;

internal class UnionAnalyzer
{
    private SchemaAnalyzer Analyzer { get; }

    public UnionAnalyzer(SchemaAnalyzer analyzer)
    {
        Analyzer = analyzer;
    }

    internal static string[]? StringValues(JsonSchema schema)
    {
        return (schema.Type & ~JsonObjectType.Null) is JsonObjectType.String or JsonObjectType.None &&
               schema.Enumeration.Count > 0 && schema.Enumeration.All(x => x is string)
            ? schema.Enumeration.Cast<string>().ToArray()
            : null;
    }

    internal TypeReference Resolve(JsonSchema schema, IReadOnlyList<JsonSchema> branches)
    {
        var actual = branches.Select(b => b.ActualSchema).ToList();
        foreach (var branch in branches.Concat(actual))
        {
            Analyzer.Resolver.Check(branch);
        }

        if (schema.AllOf.Count > 0)
        {
            throw Analyzer.Document.Unsupported(schema, "Combined allOf and union.");
        }

        if (schema.Type is not (JsonObjectType.None or JsonObjectType.Object) &&
            !actual.All(b => StringValues(b) != null && schema.Type == JsonObjectType.String))
        {
            throw Analyzer.Document.Unsupported(schema, "Union has an unsupported sibling type constraint.");
        }

        if (schema.OneOf.Count > 0 && schema.AnyOf.Count > 0)
        {
            return ResolveSelection(schema, actual);
        }

        if (actual.All(b => StringValues(b) != null) && schema.Properties.Count == 0)
        {
            var values = actual.SelectMany(b => StringValues(b)!).ToArray();
            if (values.Distinct(StringComparer.Ordinal).Count() != values.Length)
            {
                throw Analyzer.Document.Unsupported(schema, "Duplicate string union value.");
            }

            return values.Length == 1
                ? new TypeReference(TypeKind.Primitive, "string")
                : Analyzer.Declare(schema, name => Analyzer.Enum(name, values, schema.Description));
        }

        if (actual.All(IsObject))
        {
            var properties = actual.Select(Analyzer.Properties).ToList();
            var discriminator = properties[0].Keys
                .OrderBy(p => p == "method" ? 0 : p == "type" ? 1 : 2).ThenBy(p => p, StringComparer.Ordinal)
                .FirstOrDefault(p =>
                    properties.All(b =>
                        b.TryGetValue(p, out var property) && StringValues(property.ActualSchema) is [_]) &&
                    properties.Select(b => StringValues(b[p].ActualSchema)![0]).Distinct(StringComparer.Ordinal)
                        .Count() == actual.Count);
            if (discriminator != null)
            {
                var values = properties.Select(p => StringValues(p[discriminator].ActualSchema)![0]).ToList();
                if (values.Distinct(StringComparer.Ordinal).Count() != values.Count)
                {
                    throw Analyzer.Document.Unsupported(schema, $"Duplicate discriminator '{discriminator}'.");
                }

                var baseMembers = UnionBaseMemberRules.For(Analyzer.Document.Source(schema).Owner);
                return Analyzer.Declare(schema, name =>
                {
                    var branches = new List<ObjectTypeModel>();
                    var members = actual.Zip(values).OrderBy(x => x.Second, StringComparer.Ordinal).Select(pair =>
                    {
                        var branchName = Analyzer.Allocate(pair.First.Title ?? name + "_" + pair.Second);
                        var branch = Analyzer.Object(pair.First, branchName, name, schema, baseMembers);
                        Analyzer.Add(branch);
                        branches.Add(branch);
                        return new UnionMemberModel(branchName, pair.Second, JsonValueKind.Object,
                            [new PropertyMatch([discriminator], [pair.Second])]);
                    }).ToList();
                    return new UnionTypeModel(name, discriminator, members, schema.Description,
                        BaseProperties: BaseProperties(schema, name, baseMembers, branches));
                });
            }
        }

        // Rust's externally tagged enums use a string for a unit variant or a closed,
        // single-property object for a payload variant. These occur in ReviewDecision etc.
        var fallbacks = schema.AnyOf.Count > 0 && Analyzer.Document.Source(schema).Owner == "CodexErrorInfo"
            ? actual.Where(IsErrorInfoFallback).ToList()
            : [];
        var external = fallbacks.Count == 1 ? actual.Where(b => !ReferenceEquals(b, fallbacks[0])).ToList() : actual;
        if (schema.Properties.Count == 0 && external.Count > 0 && external.All(b => StringValues(b) != null ||
                                                            (IsObject(b) && b.Properties.Count == 1 &&
                                                             !b.AllowAdditionalProperties &&
                                                             b.RequiredProperties.SequenceEqual(b.Properties.Keys))))
        {
            return Analyzer.Declare(schema, name =>
            {
                var cases = external.SelectMany(b => StringValues(b) is { } values
                        ? values.Select(v => (Branch: b, Tag: v, Literal: true))
                        : [(Branch: b, Tag: b.Properties.Keys.Single(), Literal: false)])
                    .OrderBy(x => x.Tag, StringComparer.Ordinal).ToList();
                if (cases.Select(x => x.Tag).Distinct(StringComparer.Ordinal).Count() != cases.Count)
                {
                    throw Analyzer.Document.Unsupported(schema, "Duplicate external enum tag.");
                }

                var members = cases.Select(c =>
                {
                    var memberName =
                        Analyzer.Allocate(c.Literal ? name + "_" + c.Tag : c.Branch.Title ?? name + "_" + c.Tag);
                    if (!c.Literal)
                    {
                        Analyzer.Add(Analyzer.Object(c.Branch, memberName, name));
                    }

                    return new UnionMemberModel(memberName, c.Tag,
                        c.Literal ? JsonValueKind.String : JsonValueKind.Object,
                        c.Literal ? [] : [new PropertyMatch([c.Tag])], Literal: c.Literal ? c.Tag : null,
                        Description: c.Branch.Description);
                }).ToList();
                if (fallbacks.Count == 1)
                {
                    // Keep explicit cases first; the open anyOf branch covers unknown wire values.
                    members.Add(new UnionMemberModel(Analyzer.Allocate(name + "_UnknownString"), "UnknownString",
                        JsonValueKind.String, [], new TypeReference(TypeKind.Primitive, "string")) { IsFallback = true });
                    members.Add(new UnionMemberModel(Analyzer.Allocate(name + "_UnknownObject"), "UnknownObject",
                        JsonValueKind.Object, [], new TypeReference(TypeKind.Any)) { IsFallback = true });
                }

                return new UnionTypeModel(name, null, members, schema.Description);
            });
        }

        return new ProtocolUnionRules(Analyzer).Resolve(schema, actual);
    }

    // A oneOf beside an anyOf whose branches each only require one property, for example DynamicToolCallResponse,
    // selects the anyOf branch by that property: exactly one selector property is present on the wire, and each
    // anyOf branch requires exactly one of them. Each branch derives from the union and is named by its selector.
    private TypeReference ResolveSelection(JsonSchema schema, IReadOnlyList<JsonSchema> shapes)
    {
        var selectors = schema.OneOf.Select(s => (Key: SelectorKey(s), Schema: s)).ToList();
        var cases = new List<(string Key, JsonSchema Selector, JsonSchema Shape)>();
        if (schema.Properties.Count == 0 && shapes.Count == selectors.Count && shapes.All(IsObject) &&
            selectors.All(s => s.Key != null) &&
            selectors.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count() == selectors.Count)
        {
            foreach (var shape in shapes)
            {
                var matches = selectors.Where(s => shape.RequiredProperties.Contains(s.Key!)).ToList();
                if (matches.Count == 1)
                {
                    cases.Add((matches[0].Key!, matches[0].Schema, shape));
                }
            }
        }

        if (cases.Count != shapes.Count ||
            cases.Select(c => c.Key).Distinct(StringComparer.Ordinal).Count() != cases.Count)
        {
            throw Analyzer.Document.Unsupported(schema,
                "Simultaneous oneOf and anyOf, unless each oneOf branch only requires one property that selects " +
                "exactly one anyOf branch.");
        }

        var keys = cases.Select(c => c.Key).Order(StringComparer.Ordinal).ToList();
        return Analyzer.Declare(schema, name => new UnionTypeModel(name, null, cases
            .OrderBy(c => c.Key, StringComparer.Ordinal).Select(c =>
            {
                var memberName = Analyzer.Allocate(c.Selector.Title ?? name + "_" + c.Key);
                Analyzer.Add(Analyzer.Object(c.Shape, memberName, name));
                PropertyMatch[] tests =
                [
                    new PropertyMatch([c.Key]),
                    ..keys.Where(k => k != c.Key).Select(k => new PropertyMatch([k], Exists: false))
                ];
                return new UnionMemberModel(memberName, c.Key, JsonValueKind.Object, tests,
                    Description: c.Shape.Description);
            }).ToList(), schema.Description));
    }

    // A selector branch only names one required property; any other constraint would change the selected shape.
    private string? SelectorKey(JsonSchema selector)
    {
        return Analyzer.Document.Source(selector).Json is JObject raw &&
               raw.Properties().All(p => p.Name is "required" or "title" or "description") &&
               raw["required"] is JArray { Count: 1 } required && required[0].Type == JTokenType.String
            ? required[0].Value<string>()
            : null;
    }

    // One abstract declaration must fit every override, so each branch has to declare the member identically.
    private List<PropertyModel> BaseProperties(JsonSchema schema, string name,
        IReadOnlyCollection<string> baseMembers, IReadOnlyList<ObjectTypeModel> branches)
    {
        var result = new List<PropertyModel>();
        foreach (var jsonName in baseMembers)
        {
            var declarations = branches.Select(b => b.Properties.Single(p => p.JsonName == jsonName)).ToList();
            var first = declarations[0];
            if (declarations.Any(p => p.CSharpName != first.CSharpName || p.Type != first.Type ||
                                      (p.Constant == null) != (first.Constant == null)))
            {
                throw Analyzer.Document.Unsupported(schema,
                    $"Base member {jsonName} is not declared identically by every branch of {name}.");
            }

            // The base only needs the shape; a non-null Constant marks a get-only discriminator.
            result.Add(first with { Description = null, IsOverride = false, ConstantMemberName = null });
        }

        return result;
    }

    private bool IsErrorInfoFallback(JsonSchema schema)
    {
        return schema.Type == (JsonObjectType.String | JsonObjectType.Object) &&
               Analyzer.Document.Source(schema).Json is JObject raw &&
               raw.Properties().All(p => p.Name is "type" or "title" or "description");
    }

    private static bool IsObject(JsonSchema schema)
    {
        return schema.Type == JsonObjectType.Object ||
               (schema.Type == JsonObjectType.None && schema.Properties.Count + schema.AllOf.Count > 0);
    }
}
