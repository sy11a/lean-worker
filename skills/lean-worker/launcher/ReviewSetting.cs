namespace LeanWorker;

internal sealed record ReviewSetting(Dictionary<string, List<string>>? Classes, int? RoundsMajor, string? Minors, bool? CrossFamily);
