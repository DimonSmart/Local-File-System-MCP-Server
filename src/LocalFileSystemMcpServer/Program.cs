using LocalFileSystemMcpServer.CommandLine;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Git;
using LocalFileSystemMcpServer.Mcp;
using LocalFileSystemMcpServer.Processes;
using LocalFileSystemMcpServer.Projects;
using LocalFileSystemMcpServer.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        ServerOptions options;
        ProjectCatalog projects;
        try
        {
            options = ServerOptions.Parse(args);
            projects = options.ConfigPath is { } configPath
                ? ProjectCatalog.Load(configPath)
                : ProjectCatalog.ForSingleRoot(ServerRoot.Resolve(options.RootPath!));
        }
        catch (ServerStartupException exception)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return 2;
        }

        if (options.Transport == ServerTransport.Http)
        {
            await using var app = BuildHttpApplication(projects, options.HttpPort, args);
            await app.RunAsync();
            return 0;
        }

        var hostBuilder = Host.CreateApplicationBuilder(args);
        hostBuilder.Logging.ClearProviders();
        hostBuilder.Logging.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace);
        RegisterOperationServices(hostBuilder.Services, hostBuilder.Configuration, projects);
        hostBuilder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<FileSystemTools>()
            .WithTools<FileSystemTreeTools>()
            .WithTools<SearchTools>()
            .WithTools<ProcessTools>()
            .WithTools<ProjectTools>()
            .WithTools<GitPushTools>();

        await hostBuilder.Build().RunAsync();
        return 0;
    }

    public static WebApplication BuildHttpApplication(ServerRoot root, int port = 3001, string[]? configurationArgs = null)
        => BuildHttpApplication(ProjectCatalog.ForSingleRoot(root), port, configurationArgs);

    public static WebApplication BuildHttpApplication(ProjectCatalog projects, int port = 3001, string[]? configurationArgs = null)
    {
        var builder = WebApplication.CreateBuilder(configurationArgs ?? []);
        builder.Logging.ClearProviders();
        var urls = builder.Configuration["urls"] ?? $"http://127.0.0.1:{port}";
        builder.WebHost.UseUrls(urls);

        RegisterOperationServices(builder.Services, builder.Configuration, projects);
        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<FileSystemTools>()
            .WithTools<FileSystemTreeTools>()
            .WithTools<SearchTools>()
            .WithTools<ProcessTools>()
            .WithTools<ProjectTools>()
            .WithTools<GitPushTools>();

        var app = builder.Build();
        app.MapMcp("/mcp");
        return app;
    }

    private static void RegisterOperationServices(IServiceCollection services, IConfiguration configuration, ProjectCatalog projects)
    {
        services.AddSingleton(projects);
        services.Configure<ProcessManagementOptions>(configuration.GetSection(ProcessManagementOptions.SectionName));
        services.Configure<DockerExecutionOptions>(configuration.GetSection(DockerExecutionOptions.SectionName));
        services.AddSingleton<IDockerCli, DockerCli>();
        services.AddSingleton<DockerContainerManager>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<DockerContainerManager>());
        services.AddSingleton<ProcessOperations>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ProcessOperations>());
        services.AddSingleton<IGitCommandRunner, GitCommandRunner>();
        services.AddSingleton<GitPushOperations>();
        services.AddSingleton<ProjectOperationResolver>();
    }
}
