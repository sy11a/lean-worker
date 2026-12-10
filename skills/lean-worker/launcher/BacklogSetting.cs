namespace LeanWorker;

internal sealed record BacklogSetting(string Provider, string? Repository, string? Root, Dictionary<string, string>? Labels);
