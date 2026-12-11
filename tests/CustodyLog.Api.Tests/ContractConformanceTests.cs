using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace CustodyLog.Api.Tests;

/// <summary>
/// contracts/openapi.yaml against the document the running API generates (<c>/openapi/v1.json</c>):
/// the same paths, operations and response status codes in both directions; every property the contract
/// requires in a request or success response schema exists in the generated schema (followed through
/// <c>$ref</c>, <c>oneOf</c>/<c>anyOf</c>/<c>allOf</c> and arrays); the same set of problem type URNs.
/// Problem extension members (<c>resolution</c>, <c>activeHandoverId</c>, <c>expiresAt</c>, <c>errors</c>)
/// are not in the generated schemas; the behaviour tests check them on real responses.
/// </summary>
public sealed partial class ContractConformanceTests
{
    private static readonly string[] Methods = ["get", "put", "post", "delete", "patch"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GeneratedDocumentHasTheContractOperationsAndStatusCodes()
    {
        var (contract, generated) = await LoadAsync();

        var expected = Operations(contract);
        var actual = Operations(generated);

        Assert.Equal(
            expected.Keys.Order(StringComparer.Ordinal),
            actual.Keys.Order(StringComparer.Ordinal)
        );
        foreach (var (operation, statuses) in expected)
        {
            Assert.True(
                statuses.SetEquals(actual[operation]),
                $"{operation}: contract [{string.Join(' ', statuses.Order(StringComparer.Ordinal))}]"
                    + $" != API [{string.Join(' ', actual[operation].Order(StringComparer.Ordinal))}]"
            );
        }
    }

    [Fact]
    public async Task GeneratedSchemasHaveEveryRequiredContractProperty()
    {
        var (contract, generated) = await LoadAsync();
        var problems = new List<string>();

        foreach (var (path, method, operation) in EachOperation(contract))
        {
            var generatedOperation = generated["paths"]![path]![method]!;
            var where = $"{method.ToUpperInvariant()} {path}";
            if (operation["requestBody"] is { } body)
            {
                CompareSchemas(
                    contract,
                    Json(contract, body)["content"]!["application/json"]!["schema"]!,
                    generated,
                    generatedOperation["requestBody"]?["content"]?["application/json"]?["schema"],
                    $"{where} request",
                    problems,
                    0
                );
            }

            foreach (var (status, response) in operation["responses"]!.AsObject())
            {
                if (!status.StartsWith('2'))
                {
                    continue;
                }

                var schema = Json(contract, response!)["content"]?["application/json"]?["schema"];
                if (schema is null)
                {
                    continue;
                }

                CompareSchemas(
                    contract,
                    schema,
                    generated,
                    generatedOperation["responses"]
                        ?[status]
                        ?["content"]
                        ?["application/json"]
                        ?["schema"],
                    $"{where} {status}",
                    problems,
                    0
                );
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task ProblemTypesAreTheContractProblemTypes()
    {
        var yaml = await File.ReadAllTextAsync(ContractPath, Ct);
        var inContract = ProblemTypePattern()
            .Matches(yaml)
            .Select(m => m.Value)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            inContract.Order(StringComparer.Ordinal),
            ProblemTypes.All.Order(StringComparer.Ordinal)
        );
    }

    private static string ContractPath =>
        Path.Combine(AppContext.BaseDirectory, "contracts", "openapi.yaml");

    private static async Task<(JsonNode Contract, JsonNode Generated)> LoadAsync()
    {
        var yaml = await File.ReadAllTextAsync(ContractPath, Ct);
        var contract = ToJson(new DeserializerBuilder().Build().Deserialize<object>(yaml))!;

        await using var host = new ApiHost();
        using var client = host.CreateClient();
        var text = await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), Ct);
        return (contract, JsonNode.Parse(text)!);
    }

    private static Dictionary<string, HashSet<string>> Operations(JsonNode document) =>
        EachOperation(document)
            .ToDictionary(
                op => $"{op.Method.ToUpperInvariant()} {op.Path}",
                op =>
                    op.Operation["responses"]!
                        .AsObject()
                        .Select(r => r.Key)
                        .ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal
            );

    private static IEnumerable<(string Path, string Method, JsonNode Operation)> EachOperation(
        JsonNode document
    )
    {
        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            foreach (var method in Methods)
            {
                if (item![method] is { } operation)
                {
                    yield return (path, method, operation);
                }
            }
        }
    }

    /// <summary>
    /// Every property <paramref name="contractSchema"/> requires exists in <paramref name="generatedSchema"/>;
    /// recurses into those properties.
    /// </summary>
    private static void CompareSchemas(
        JsonNode contract,
        JsonNode contractSchema,
        JsonNode generated,
        JsonNode? generatedSchema,
        string where,
        List<string> problems,
        int depth
    )
    {
        if (depth > 8)
        {
            return;
        }

        if (generatedSchema is null)
        {
            problems.Add($"{where}: no schema in the generated document");
            return;
        }

        var contractObject = ObjectSchema(contract, contractSchema);
        var generatedObject = ObjectSchema(generated, generatedSchema);
        if (contractObject is null)
        {
            var contractItems = Json(contract, contractSchema)["items"];
            if (contractItems is not null)
            {
                CompareSchemas(
                    contract,
                    contractItems,
                    generated,
                    ItemsSchema(generated, generatedSchema),
                    $"{where}[]",
                    problems,
                    depth + 1
                );
            }

            return;
        }

        if (generatedObject is null)
        {
            problems.Add($"{where}: the generated schema is not an object");
            return;
        }

        foreach (var (name, property) in RequiredProperties(contract, contractSchema))
        {
            var generatedProperty = generatedObject["properties"]?[name];
            if (generatedProperty is null)
            {
                problems.Add($"{where}: required property '{name}' is missing");
                continue;
            }

            CompareSchemas(
                contract,
                property,
                generated,
                generatedProperty,
                $"{where}.{name}",
                problems,
                depth + 1
            );
        }
    }

    /// <summary>Required properties of an object schema, merged over <c>allOf</c>.</summary>
    private static IEnumerable<(string Name, JsonNode Schema)> RequiredProperties(
        JsonNode document,
        JsonNode schema
    )
    {
        var resolved = Json(document, schema);
        var parts = resolved["allOf"] is JsonArray all
            ? [.. all.Select(p => Json(document, p!))]
            : new[] { resolved };
        foreach (var part in parts)
        {
            foreach (var name in part["required"]?.AsArray() ?? [])
            {
                var key = name!.GetValue<string>();
                yield return (key, part["properties"]![key]!);
            }
        }
    }

    /// <summary>The object schema behind <c>$ref</c>, nullable <c>oneOf</c>/<c>anyOf</c> or <c>allOf</c>; null when not an object.</summary>
    private static JsonNode? ObjectSchema(JsonNode document, JsonNode schema)
    {
        var resolved = Json(document, schema);
        if (resolved["properties"] is not null || resolved["allOf"] is not null)
        {
            return resolved;
        }

        foreach (var key in new[] { "oneOf", "anyOf" })
        {
            if (resolved[key] is JsonArray branches)
            {
                return branches
                    .Select(b => ObjectSchema(document, b!))
                    .FirstOrDefault(b => b is not null);
            }
        }

        return null;
    }

    private static JsonNode? ItemsSchema(JsonNode document, JsonNode schema)
    {
        var resolved = Json(document, schema);
        if (resolved["items"] is { } items)
        {
            return items;
        }

        foreach (var key in new[] { "oneOf", "anyOf" })
        {
            if (resolved[key] is JsonArray branches)
            {
                return branches
                    .Select(b => ItemsSchema(document, b!))
                    .FirstOrDefault(b => b is not null);
            }
        }

        return null;
    }

    /// <summary>Follows <c>$ref</c> (local references only).</summary>
    private static JsonNode Json(JsonNode document, JsonNode node)
    {
        for (var hops = 0; node["$ref"] is { } reference && hops < 16; hops++)
        {
            var target = document;
            foreach (var segment in reference.GetValue<string>().TrimStart('#', '/').Split('/'))
            {
                target = target[
                    segment
                        .Replace("~1", "/", StringComparison.Ordinal)
                        .Replace("~0", "~", StringComparison.Ordinal)
                ]!;
            }

            node = target;
        }

        return node;
    }

    private static JsonNode? ToJson(object? value) =>
        value switch
        {
            null => null,
            Dictionary<object, object?> map => new JsonObject(
                map.Select(pair =>
                    KeyValuePair.Create(
                        Convert.ToString(
                            pair.Key,
                            System.Globalization.CultureInfo.InvariantCulture
                        )!,
                        ToJson(pair.Value)
                    )
                )
            ),
            List<object?> list => new JsonArray([.. list.Select(ToJson)]),
            _ => JsonValue.Create(
                Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
            ),
        };

    [GeneratedRegex(@"urn:custody-log:problem:[a-z-]+")]
    private static partial Regex ProblemTypePattern();
}
