namespace LeanWorker.Tests;

/// <summary>
/// A temp directory holding a shipped context-line.json and a config directory for the user's, so a test needs no
/// process environment.
/// </summary>
internal sealed class ContextLineFiles : IDisposable
{
    public ContextLineFiles()
    {
        Root = Directory.CreateTempSubdirectory("lw-ctxline").FullName;
        Config = new ConfigDir(Path.Combine(Root, "config"));
        _ = Directory.CreateDirectory(Config.Root);
        Shipped = Path.Combine(Root, "shipped", ContextLine.FileName);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(Shipped)!);
        File.WriteAllText(Shipped, /*lang=json,strict*/ """{"schema":1,"default":0.40,"models":{}}""");
    }

    public string Root { get; }

    public ConfigDir Config { get; }

    public string Shipped { get; }

    public string UserFile => Config.File(ContextLine.FileName);

    public ContextLineFiles WriteShipped(string json)
    {
        File.WriteAllText(Shipped, json);
        return this;
    }

    public ContextLineFiles WriteUser(string json)
    {
        File.WriteAllText(UserFile, json);
        return this;
    }

    public ContextLine Load() => ContextLine.Load(Config, Shipped);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory must not fail the test that already finished.
        }
    }
}
