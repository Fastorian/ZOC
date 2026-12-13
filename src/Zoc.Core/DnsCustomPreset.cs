namespace Zoc.Core;

/// <summary>Пользовательский DNS-профиль, сохранённый в настройках.</summary>
public sealed class DnsCustomPreset
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Primary { get; set; } = "";
    public string Secondary { get; set; } = "";
    public string DohTemplate { get; set; } = "";
    public string Description { get; set; } = "";
}
