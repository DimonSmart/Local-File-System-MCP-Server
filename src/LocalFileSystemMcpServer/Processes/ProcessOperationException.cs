namespace LocalFileSystemMcpServer.Processes;

public sealed class ProcessOperationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
