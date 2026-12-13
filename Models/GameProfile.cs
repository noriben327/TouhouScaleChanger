namespace TouhouScaleChanger.Models;

using System.Text.Json.Serialization;

public sealed class GameProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string GameName { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public Guid SizePresetId { get; set; }
    public bool DpadMappingEnabled { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public uint? MaxFps { get; set; }
    public DriverSettingBackup? PreviousFrameLimit { get; set; }

    // Read v0.5.0 settings only to undo its override on save or deletion.
    [JsonPropertyName("ForceVSync"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyVSync { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DriverSettingBackup? PreviousVSync { get; set; }

    [JsonIgnore]
    public string DisplayDetail { get; set; } = string.Empty;

    public override string ToString() => GameName;
}

public sealed record DriverSettingBackup(string ProfileName, uint? UserValue, bool CreatedProfile);
