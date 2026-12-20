using System.Text.Json.Nodes;

namespace LeanWorker.Tests;

/// <summary>
/// The decision's read model: the server's calls through a real client against the fake server, the context line,
/// the models list, the handoff read and the registry scripted (the fake pattern of <see cref="SuccessionPlanTests"/>).
/// </summary>
internal sealed class SuccessionLadderServerApi(Opencode2Api client, string handoff) : ISuccessionApi
{
    public async Task<SessionPage> ListSessionsAsync(string? cursor, CancellationToken cancellationToken) => await client.ListSessionsAsync(cursor, cancellationToken);

    public async Task<SessionPage> ListArchivedSessionsAsync(string? cursor, CancellationToken cancellationToken) => await client.ListArchivedSessionsAsync(cursor, cancellationToken);

    public async Task<SessionInfo?> GetSessionAsync(string id, CancellationToken cancellationToken) => await client.GetSessionAsync(id, cancellationToken);

    public async Task<IReadOnlyList<JsonObject>> MessagesAsync(string id, CancellationToken cancellationToken) => await client.MessagesAsync(id, cancellationToken);

    public async Task<bool> IsActiveAsync(string id, CancellationToken cancellationToken) => await client.IsActiveAsync(id, cancellationToken);

    public Task<JsonNode?> ModelsAsync(string directory, CancellationToken cancellationToken) =>
        Task.FromResult(JsonNode.Parse("""{"data":[{"providerID":"anthropic","modelID":"m","limit":{"context":1000}}]}"""));

    public ContextLineResolution? LineFor(string model) => new("anthropic/m", 0.5, 1000, "test", "test");

    public SuccessionHandoffRead ReadHandoff(string path) =>
        new SuccessionHandoffRead(handoff, Problem: null, "Succession: continue — the next round\n") with { Path = path };

    public Task<string?> RegisteredRootAsync(string repo, string directory) => Task.FromResult<string?>(null);
}
