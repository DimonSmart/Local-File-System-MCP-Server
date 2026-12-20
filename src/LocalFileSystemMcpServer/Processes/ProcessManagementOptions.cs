namespace LocalFileSystemMcpServer.Processes;

public sealed class ProcessManagementOptions
{
    public const string SectionName = "Processes";

    public int MaxConcurrentProcesses { get; set; } = 8;
    public int MaxDurationSeconds { get; set; } = 3600;
    public int MaxRetainedOutputBytes { get; set; } = 1_048_576;
    public int CompletedMetadataCount { get; set; } = 100;
    public int MaxResponseBytes { get; set; } = 65_536;
    public int MaxListResults { get; set; } = 100;
}
