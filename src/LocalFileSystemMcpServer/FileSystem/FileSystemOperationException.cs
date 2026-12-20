namespace LocalFileSystemMcpServer.FileSystem;

public sealed class FileSystemOperationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
