namespace LocalFileSystemMcpServer.Processes;

public sealed class DockerExecutionOptions
{
    public const string SectionName = "DockerExecution";

    public bool Enabled { get; set; }
    public string CliPath { get; set; } = "docker";
    public string? Image { get; set; }
    public int? MemoryMb { get; set; }
    public bool ForwardUserSecrets { get; set; }
    public List<string> ForwardEnvironmentVariables { get; set; } = [];
}
