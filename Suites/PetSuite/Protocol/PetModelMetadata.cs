using System.Text.Json;

namespace Elvi.PetSuite.Protocol;

public sealed record ExpressionItem(string? Name);

public sealed record MotionItem(string? Name, string? File);

public sealed record FileReferencesModel
{
    public List<ExpressionItem> Expressions { get; set; } = [];
    public Dictionary<string, List<MotionItem>> Motions { get; set; } = [];
}

public sealed record MotionRef(string Group, int Index);

public sealed record InteractionItem(string? Text, string? Exp, MotionRef? Mtn);

/// <summary>
/// Live2D 模型元数据解析器（兼容 model3.json Groups LipSync 与 Controllers.FaceTracking.MouthOpenY）。
/// </summary>
public sealed class PetModelMetadata
{
    public string ModelName { get; private set; } = string.Empty;
    public string ModelPath { get; private set; } = string.Empty;
    public List<string> Expressions { get; } = [];
    public Dictionary<string, (string Group, int Index)> Motions { get; } = [];
    public Dictionary<string, List<InteractionItem>> Interactions { get; } = [];
    public List<string> LipSyncParameterIds { get; } = [];

    public static PetModelMetadata Load(string modelDirectory)
    {
        PetModelMetadata metadata = new();
        if (string.IsNullOrWhiteSpace(modelDirectory))
            return metadata;

        string modelName = Path.GetFileName(modelDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        metadata.ModelName = modelName;

        string modelJsonPath = ResolveModelJsonPath(modelDirectory, modelName);
        if (!File.Exists(modelJsonPath))
            return metadata;

        metadata.ModelPath = modelJsonPath.Replace('\\', '/');

        try
        {
            JsonSerializerOptions options = new() { PropertyNameCaseInsensitive = true };
            using JsonDocument jsonDoc = JsonDocument.Parse(File.ReadAllText(modelJsonPath));
            JsonElement root = jsonDoc.RootElement;

            JsonElement refs = root.TryGetProperty("FileReferences", out JsonElement fileRefs) ? fileRefs : root;
            FileReferencesModel model = JsonSerializer.Deserialize<FileReferencesModel>(refs.GetRawText(), options) ?? new();

            foreach (ExpressionItem exp in model.Expressions)
            {
                if (!string.IsNullOrEmpty(exp.Name) && !metadata.Expressions.Contains(exp.Name))
                    metadata.Expressions.Add(exp.Name);
            }

            foreach ((string groupName, List<MotionItem> items) in model.Motions)
            {
                for (int index = 0; index < items.Count; index++)
                {
                    MotionItem item = items[index];
                    string name = string.IsNullOrEmpty(item.Name)
                        ? Path.GetFileNameWithoutExtension(item.File ?? "")
                        : item.Name;
                    if (!string.IsNullOrEmpty(name))
                        metadata.Motions[name] = (groupName, index);
                }
            }

            // 1. 标准 Groups[Target=Parameter, Name=LipSync]
            if (root.TryGetProperty("Groups", out JsonElement groupsJson) && groupsJson.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement group in groupsJson.EnumerateArray())
                {
                    if (!group.TryGetProperty("Target", out JsonElement targetProp) ||
                        !group.TryGetProperty("Name", out JsonElement nameProp) ||
                        !group.TryGetProperty("Ids", out JsonElement idsProp) ||
                        idsProp.ValueKind != JsonValueKind.Array)
                        continue;

                    if (!string.Equals(targetProp.GetString(), "Parameter", StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(nameProp.GetString(), "LipSync", StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (JsonElement id in idsProp.EnumerateArray())
                    {
                        string? parameterId = id.GetString();
                        if (!string.IsNullOrEmpty(parameterId) && !metadata.LipSyncParameterIds.Contains(parameterId))
                            metadata.LipSyncParameterIds.Add(parameterId);
                    }
                }
            }

            // 2. 兼容仅在 Controllers.FaceTracking.MouthOpenY 或 Controllers.LipSync 声明口型参数的模型（如部分 Cubism 模型）
            if (metadata.LipSyncParameterIds.Count == 0 &&
                root.TryGetProperty("Controllers", out JsonElement controllers) &&
                controllers.ValueKind == JsonValueKind.Object)
            {
                if (controllers.TryGetProperty("FaceTracking", out JsonElement ft) &&
                    ft.TryGetProperty("MouthOpenY", out JsonElement mouthArr) &&
                    mouthArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in mouthArr.EnumerateArray())
                    {
                        if (item.TryGetProperty("Id", out JsonElement idProp))
                        {
                            string? id = idProp.GetString();
                            if (!string.IsNullOrEmpty(id) && !metadata.LipSyncParameterIds.Contains(id))
                                metadata.LipSyncParameterIds.Add(id);
                        }
                    }
                }

                if (metadata.LipSyncParameterIds.Count == 0 && controllers.TryGetProperty("LipSync", out _))
                    metadata.LipSyncParameterIds.Add("ParamMouthOpenY");
            }

            // 3. 交互文本/动作/表情池
            if (root.TryGetProperty("Interaction", out JsonElement interactJson) && interactJson.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty poolProp in interactJson.EnumerateObject())
                {
                    metadata.Interactions[poolProp.Name] =
                        JsonSerializer.Deserialize<List<InteractionItem>>(poolProp.Value.GetRawText(), options) ?? [];
                }
            }
        }
        catch
        {
            // 模型 JSON 解析异常时保留空元数据
        }

        return metadata;
    }

    private static string ResolveModelJsonPath(string modelDirectory, string modelName)
    {
        string model3JsonPath = Path.Combine(modelDirectory, $"{modelName}.model3.json");
        if (File.Exists(model3JsonPath))
            return model3JsonPath;

        string modelJsonPath = Path.Combine(modelDirectory, $"{modelName}.model.json");
        if (File.Exists(modelJsonPath))
            return modelJsonPath;

        return Directory.EnumerateFiles(modelDirectory, "*.model3.json").FirstOrDefault()
            ?? Directory.EnumerateFiles(modelDirectory, "*.model.json").FirstOrDefault()
            ?? model3JsonPath;
    }
}
