namespace GameOptimizer.Core.Models;

/// <summary>Bir oyun motoru / yayıncı için telemetri bayrak kuralları (rules/telemetry_rules.json'dan düzenlenebilir).</summary>
public sealed class TelemetryRuleSet
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<ConfigFlagRule> Rules { get; set; } = [];
}

public sealed class ConfigFlagRule
{
    /// <summary>Aranan dosya adı (ör. Engine.ini). Yapılandırma klasörü altında özyinelemeli aranır.</summary>
    public string FileName { get; set; } = "";
    public ConfigFileFormat Format { get; set; } = ConfigFileFormat.Ini;
    /// <summary>Ini için bölüm adı (köşeli parantezsiz). KeyValue/Json için boş.</summary>
    public string? Section { get; set; }
    /// <summary>Anahtar; Json için noktalı yol.</summary>
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    /// <summary>KeyValue biçiminde ayırıcı: "=" veya " ".</summary>
    public string Separator { get; set; } = "=";
    public bool Enabled { get; set; } = true;
    public string Description { get; set; } = "";
}

public sealed record ConfigChange(
    string FilePath,
    ConfigFileFormat Format,
    string Separator,
    string? Section,
    string Key,
    string? OldValue,
    string NewValue,
    string Description)
{
    public override string ToString() =>
        $"{Path.GetFileName(FilePath)} {(Section is null ? "" : $"[{Section}] ")}{Key}: '{OldValue ?? "(yok)"}' → '{NewValue}'";
}

public sealed record ConfigPatchPlan(IReadOnlyList<ConfigChange> Changes, IReadOnlyList<string> Warnings)
{
    public bool IsEmpty => Changes.Count == 0;
}
