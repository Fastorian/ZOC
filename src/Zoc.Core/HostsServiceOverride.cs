using System.Collections.Generic;

namespace Zoc.Core;

/// <summary>Пользовательская правка встроенного сервиса hosts.</summary>
public sealed class HostsServiceOverride
{
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    public List<string> Domains { get; set; } = new();
}
