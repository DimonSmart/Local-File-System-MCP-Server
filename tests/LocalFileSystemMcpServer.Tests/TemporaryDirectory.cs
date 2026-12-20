namespace LocalFileSystemMcpServer.Tests;

internal sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory()
    {
        ContainerPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LocalFileSystemMcpServer.Tests", Guid.NewGuid().ToString("N"));
        RootPath = System.IO.Path.Combine(ContainerPath, "root");
        Directory.CreateDirectory(RootPath);
    }

    private string ContainerPath { get; }

    public string RootPath { get; }

    public string CreateSiblingDirectory(string name)
    {
        var path = System.IO.Path.Combine(ContainerPath, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(ContainerPath))
        {
            Directory.Delete(ContainerPath, recursive: true);
        }
    }
}
