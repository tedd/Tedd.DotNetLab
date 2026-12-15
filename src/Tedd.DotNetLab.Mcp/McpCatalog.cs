using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tedd.DotNetLab.Contracts;

namespace Tedd.DotNetLab.Mcp;

// CLI `call` retains the complete wire contract. Connected agents receive only
// the experiment/measurement surface, including during schema generation.
public static class McpCatalog
{
    public static IReadOnlySet<Type> CliOnly { get; }=new HashSet<Type>
    {
        typeof(PrepareExport),typeof(PrepareBundleImport),typeof(PrepareDeletion),typeof(PrepareRetention),typeof(PinEvidence),typeof(PrepareReferenceRelease),
        typeof(StartExport),typeof(StartBundleImport),typeof(StartImportedCaptureAnalysis),typeof(StartDeletion),typeof(StartArtifactRecovery),
        typeof(StartCatalogBackup),typeof(CheckpointCatalog),typeof(StartReferenceRelease),
        typeof(QueryExport),typeof(QueryBundleImport),typeof(QueryImportedMembers),typeof(QueryRetention),typeof(QueryArtifactRecovery),
        typeof(QueryCatalogBackup),typeof(QueryArtifactReferences)
    };
    public static JsonSerializerOptions Json { get; }=Create();
    private static JsonSerializerOptions Create()
    {
        var resolver=new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info=>
        {
            if(info.PolymorphismOptions is not {} polymorphism) return;
            for(int i=polymorphism.DerivedTypes.Count-1;i>=0;i--)
                if(CliOnly.Contains(polymorphism.DerivedTypes[i].DerivedType)) polymorphism.DerivedTypes.RemoveAt(i);
        });
        var options=new JsonSerializerOptions(Wire.Json) { TypeInfoResolver=resolver }; options.MakeReadOnly(); return options;
    }

    public static JsonElement CreatePortableToolInputSchema(Type requestType, string? description = null)
    {
        var requestNode = Json.GetJsonSchemaAsNode(requestType, new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (context, node) =>
            {
                if (ScalarSchema(context.TypeInfo.Type) is { } scalar) return scalar;
                if (node is JsonObject collection && context.TypeInfo.ElementType is { } element && ScalarSchema(element) is { } item)
                {
                    if (context.TypeInfo.Kind == JsonTypeInfoKind.Enumerable) collection["items"] = item;
                    if (context.TypeInfo.Kind == JsonTypeInfoKind.Dictionary) collection["additionalProperties"] = item;
                }
                if (node is JsonObject document && document["properties"] is JsonObject properties)
                {
                    foreach (var property in context.TypeInfo.Properties)
                    {
                        if (!properties.ContainsKey(property.Name)) continue;
                        if (properties[property.Name] is JsonObject exported && !exported.ContainsKey("type") && !exported.ContainsKey("enum")
                            && ScalarSchema(property.PropertyType) is { } repaired)
                        {
                            if (exported.TryGetPropertyValue("default", out var defaultValue) && defaultValue is not null)
                                repaired["default"] = defaultValue.DeepClone();
                            properties[property.Name] = repaired;
                        }
                    }
                }
                return node;
            }
        });

        var root = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["request"] = requestNode
            },
            ["required"] = new JsonArray("request")
        };
        if (!string.IsNullOrWhiteSpace(description))
            root["description"] = description;

        var dereferenced = InlineReferences(root, root, new HashSet<string>(StringComparer.Ordinal));
        if (dereferenced is JsonObject rootObj)
        {
            rootObj.Remove("$defs");
            rootObj.Remove("definitions");
            NormalizePortableObject(rootObj);
            return JsonSerializer.SerializeToElement(rootObj);
        }
        return JsonSerializer.SerializeToElement(root);
    }

    private static JsonObject? ScalarSchema(Type type)
    {
        Type concrete = Nullable.GetUnderlyingType(type) ?? type;
        if (concrete == typeof(long) || concrete == typeof(ulong))
            return new JsonObject
            {
                ["type"] = "string",
                ["maxLength"] = 20,
                ["description"] = "Canonical decimal 64-bit integer string."
            };
        if (!concrete.IsEnum) return null;
        var values = new JsonArray();
        foreach (string name in Enum.GetNames(concrete))
            values.Add(JsonSerializer.SerializeToNode(Enum.Parse(concrete, name), concrete, Wire.Json));
        return new JsonObject { ["type"] = "string", ["enum"] = values };
    }

    private static JsonNode InlineReferences(JsonNode node, JsonObject root, HashSet<string> activeRefs)
    {
        if (node is JsonObject obj)
        {
            if (obj.TryGetPropertyValue("$ref", out var refNode) && refNode is JsonValue refVal &&
                refVal.TryGetValue<string>(out var pointer) && pointer.StartsWith("#/", StringComparison.Ordinal))
            {
                if (!activeRefs.Add(pointer))
                    return new JsonObject { ["type"] = "object" };
                try
                {
                    var target = ResolvePointer(root, pointer);
                    if (target is JsonObject targetObj)
                    {
                        var clone = (JsonObject)targetObj.DeepClone();
                        foreach (var kv in obj)
                        {
                            if (kv.Key != "$ref" && !clone.ContainsKey(kv.Key) && kv.Value is not null)
                                clone[kv.Key] = kv.Value.DeepClone();
                        }
                        return InlineReferences(clone, root, activeRefs);
                    }
                    return new JsonObject { ["type"] = "object" };
                }
                finally
                {
                    activeRefs.Remove(pointer);
                }
            }

            var result = new JsonObject();
            foreach (var kv in obj)
            {
                if (kv.Value is null)
                    result[kv.Key] = null;
                else
                    result[kv.Key] = InlineReferences(kv.Value, root, activeRefs);
            }
            return result;
        }
        if (node is JsonArray arr)
        {
            var result = new JsonArray();
            foreach (var item in arr)
                result.Add(item is null ? null : InlineReferences(item, root, activeRefs));
            return result;
        }
        return node.DeepClone();
    }

    private static JsonNode? ResolvePointer(JsonNode root, string pointer)
    {
        JsonNode? current = root;
        foreach (string rawSegment in pointer[2..].Split('/'))
        {
            string segment = rawSegment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(segment, out current))
                    return null;
            }
            else if (current is JsonArray arr && int.TryParse(segment, out int idx) && idx >= 0 && idx < arr.Count)
            {
                current = arr[idx];
            }
            else
            {
                return null;
            }
        }
        return current;
    }

    private static void NormalizePortableObject(JsonObject obj)
    {
        obj.Remove("$schema");
        obj.Remove("$id");
        obj.Remove("$comment");

        if (obj.TryGetPropertyValue("const", out var constNode))
        {
            var cloned = constNode?.DeepClone();
            obj.Remove("const");
            if (cloned is not null)
            {
                obj["type"] = cloned.GetValueKind() switch
                {
                    JsonValueKind.Number => "number",
                    JsonValueKind.True or JsonValueKind.False => "boolean",
                    _ => "string"
                };
                obj["enum"] = new JsonArray(cloned);
            }
        }

        if (obj.TryGetPropertyValue("type", out var typeNode) && typeNode is JsonArray typeArr)
        {
            var nonNull = typeArr
                .Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                .Where(s => s is not null && s != "null")
                .ToList();
            if (nonNull.Count == 1)
            {
                obj["type"] = nonNull[0];
            }
            else if (nonNull.Count > 1)
            {
                obj.Remove("type");
                var union = new JsonArray();
                foreach (var t in nonNull)
                    union.Add(new JsonObject { ["type"] = t });
                obj["anyOf"] = union;
            }
            else
            {
                obj["type"] = "string";
            }
        }

        if (obj.TryGetPropertyValue("default", out var defaultNode) && defaultNode is null)
            obj.Remove("default");

        if (obj.TryGetPropertyValue("enum", out var enumNode) && enumNode is JsonArray enumArr)
        {
            for (int i = enumArr.Count - 1; i >= 0; i--)
                if (enumArr[i] is null) enumArr.RemoveAt(i);
            if (!obj.ContainsKey("type"))
                obj["type"] = "string";
        }

        if (obj.TryGetPropertyValue("properties", out var propsNode) && propsNode is JsonObject propsObj)
        {
            foreach (string key in propsObj.Select(p => p.Key).ToArray())
            {
                if (propsObj[key] is JsonObject propSchema)
                    NormalizePortableObject(propSchema);
                else if (propsObj[key] is JsonValue)
                    propsObj[key] = new JsonObject { ["type"] = "object" };
            }
        }

        if (obj.TryGetPropertyValue("items", out var itemsNode))
        {
            if (itemsNode is JsonObject itemsObj)
                NormalizePortableObject(itemsObj);
            else if (itemsNode is JsonValue)
                obj["items"] = new JsonObject { ["type"] = "object" };
        }

        if (obj.TryGetPropertyValue("additionalProperties", out var addPropsNode))
        {
            if (addPropsNode is JsonObject addPropsObj)
                NormalizePortableObject(addPropsObj);
            else
                obj.Remove("additionalProperties");
        }

        foreach (string combinator in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (obj.TryGetPropertyValue(combinator, out var combNode) && combNode is JsonArray combArr)
            {
                for (int i = 0; i < combArr.Count; i++)
                {
                    if (combArr[i] is JsonObject branchObj)
                        NormalizePortableObject(branchObj);
                    else if (combArr[i] is JsonValue)
                        combArr[i] = new JsonObject { ["type"] = "object" };
                }
            }
        }

        if (obj.TryGetPropertyValue("required", out var reqNode) && reqNode is JsonArray reqArr && reqArr.Count == 0)
            obj.Remove("required");

        if (!obj.ContainsKey("type") && (obj.ContainsKey("properties") || obj.ContainsKey("anyOf") || obj.ContainsKey("oneOf") || obj.ContainsKey("additionalProperties")))
            obj["type"] = "object";
    }

    public static string DescribeSchemaMismatch(Type requestType, string rawJson, bool mcpSurface, JsonException? exception = null)
    {
        string discriminatorName = requestType.GetCustomAttribute<JsonPolymorphicAttribute>()?.TypeDiscriminatorPropertyName ?? "action";
        string? suppliedAction = null;
        HashSet<string>? suppliedKeys = null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                suppliedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    suppliedKeys.Add(prop.Name);
                    if (prop.Name == discriminatorName && prop.Value.ValueKind == JsonValueKind.String)
                        suppliedAction = prop.Value.GetString();
                }
            }
        }
        catch (JsonException)
        {
            return "Request does not match the action schema (invalid JSON syntax).";
        }

        var derived = requestType.GetCustomAttributes<JsonDerivedTypeAttribute>()
            .Where(d => !mcpSurface || !CliOnly.Contains(d.DerivedType))
            .ToArray();

        if (derived.Length == 0)
            return DescribeConcreteRecord(requestType, null, null, suppliedKeys, exception);

        if (string.IsNullOrEmpty(suppliedAction))
        {
            string actions = string.Join(", ", derived.Select(d => d.TypeDiscriminator?.ToString()).Where(s => s is not null));
            return $"Request does not match the action schema: missing '{discriminatorName}'. Valid values: [{actions}].";
        }

        var match = derived.FirstOrDefault(d => string.Equals(d.TypeDiscriminator?.ToString(), suppliedAction, StringComparison.Ordinal));
        if (match is null)
        {
            string actions = string.Join(", ", derived.Select(d => d.TypeDiscriminator?.ToString()).Where(s => s is not null));
            return $"Request does not match the action schema: unknown {discriminatorName} '{suppliedAction}'. Valid values: [{actions}].";
        }

        return DescribeConcreteRecord(match.DerivedType, discriminatorName, suppliedAction, suppliedKeys, exception);
    }

    private static string DescribeConcreteRecord(Type concreteType, string? discriminatorName, string? discriminatorValue, HashSet<string>? suppliedKeys, JsonException? exception = null)
    {
        var ctor = concreteType.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        if (ctor is null)
            return "Request does not match the action schema.";

        var allowed = new List<string>();
        var required = new List<string>();
        if (discriminatorName is not null)
        {
            allowed.Add(discriminatorName);
            required.Add(discriminatorName);
        }
        foreach (var param in ctor.GetParameters())
        {
            string snake = JsonNamingPolicy.SnakeCaseLower.ConvertName(param.Name ?? "");
            allowed.Add(snake);
            if (!param.HasDefaultValue)
                required.Add(snake);
        }
        foreach (var prop in concreteType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanWrite) continue;
            string snake = JsonNamingPolicy.SnakeCaseLower.ConvertName(prop.Name);
            if (!allowed.Contains(snake, StringComparer.Ordinal))
                allowed.Add(snake);
        }

        var details = new List<string>();
        if (suppliedKeys is not null)
        {
            var unknown = suppliedKeys.Where(k => !allowed.Contains(k, StringComparer.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            if (unknown.Length > 0)
                details.Add("unknown fields: [" + string.Join(", ", unknown) + "]");
            var missing = required.Where(r => !suppliedKeys.Contains(r)).ToArray();
            if (missing.Length > 0)
                details.Add("missing required: [" + string.Join(", ", missing) + "]");
        }
        if (details.Count == 0 && exception is not null)
        {
            string? path = string.IsNullOrWhiteSpace(exception.Path) ? null : exception.Path;
            details.Add(path is not null ? $"invalid value at {path}: {exception.Message}" : exception.Message);
        }

        string label = discriminatorValue is not null ? $" for {discriminatorName} '{discriminatorValue}'" : "";
        string reason = details.Count > 0 ? " (" + string.Join("; ", details) + ")" : "";
        return $"Request does not match the action schema{label}{reason}. Required: [{string.Join(", ", required)}]; allowed: [{string.Join(", ", allowed)}].";
    }
}
