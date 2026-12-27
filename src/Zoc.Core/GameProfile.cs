using System.Text.Json.Serialization;

namespace Zoc.Core;

/// <summary>
/// Пользовательские настройки отдельной игры: отображаемое имя, обложка,
/// аргументы запуска и избранное. Ключ хранится в AppSettings.GameProfiles.
/// </summary>
public sealed class GameProfile
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("cover")] public string CoverPath { get; set; } = "";
    [JsonPropertyName("arguments")] public string Arguments { get; set; } = "";
    [JsonPropertyName("favorite")] public bool Favorite { get; set; }
}
