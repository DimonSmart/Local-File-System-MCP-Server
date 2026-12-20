using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Processes;
using LocalFileSystemMcpServer.Search;
using Microsoft.Extensions.DependencyInjection;

namespace LocalFileSystemMcpServer.Projects;

public sealed record ProjectOperationSet(
    ConfiguredProject Project,
    FileSystemOperations FileSystem,
    FileSystemTreeOperations Tree,
    GlobSearchOperations GlobSearch,
    TextSearchOperations TextSearch,
    ProcessOperations Processes);

public sealed class ProjectOperationResolver(
    ProjectCatalog catalog,
    IServiceProvider services,
    ProcessOperations processes)
{
    public ProjectOperationSet Resolve(string? projectId)
    {
        var project = catalog.Resolve(projectId);
        var pathResolver = ActivatorUtilities.CreateInstance<RootedPathResolver>(services, project.Root);
        var protectedGitConfig = catalog.IsGitConfigProtected(project.Root)
            ? new ProtectedGitConfigGuard(project.Root.Path)
            : null;
        return new ProjectOperationSet(
            project,
            new FileSystemOperations(pathResolver, protectedGitConfig),
            ActivatorUtilities.CreateInstance<FileSystemTreeOperations>(services, project.Root, pathResolver),
            ActivatorUtilities.CreateInstance<GlobSearchOperations>(services, project.Root, pathResolver),
            ActivatorUtilities.CreateInstance<TextSearchOperations>(services, project.Root, pathResolver),
            processes);
    }
}
