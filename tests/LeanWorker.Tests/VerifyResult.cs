using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// One run of the verify reader: its exit code, stdout lines, the report it wrote and where.
/// </summary>
internal sealed record VerifyResult(int Code, string[] Lines, JsonObject? Report, string? ReportPath);
