using System.Collections.Generic;

namespace Zoc.Core;

/// <summary>Один адрес сервиса или игры. Automatic — встроенный или найденный автоматически.</summary>
public sealed class GameAddressRecord
{
    public string Value { get; set; } = "";
    public bool Automatic { get; set; }
    public string Source { get; set; } = "";
}

/// <summary>Запись таблицы автооптимизации: игра или сервис, его адреса и режим.</summary>
public sealed class GameServiceRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "game";
    public string Mode { get; set; } = "обход";
    public string Note { get; set; } = "";
    public string Path { get; set; } = "";
    public List<GameAddressRecord> Addresses { get; set; } = new();
    public List<string> ExcludeDomains { get; set; } = new();
}
