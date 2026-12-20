using LocalFileSystemMcpServer.CommandLine;
using LocalFileSystemMcpServer.FileSystem;
using LocalFileSystemMcpServer.Mcp;
using LocalFileSystemMcpServer.Processes;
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
        ServerRoot root;
        try
        {
            options = ServerOptions.Parse(args);
            root = ServerRoot.Resolve(options.RootPath);
        }
        catch (ServerStartupException exception)
        {
            Console.Error.WriteLine($"Error: {exception.Message}");
            return 2;
        }

        if (options.Transport == ServerTransport.Http)
        {
            await using var app = BuildHttpApplication(root, options.HttpPort, args);
            await app.RunAsync();
            return 0;
        }

        var hostBuilder = Host.CreateApplicationBuilder(args);
        hostBuilder.Logging.ClearProviders();
        hostBuilder.Logging.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace);
        RegisterOperationServices(hostBuilder.Services, hostBuilder.Configuration, root);
        hostBuilder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<FileSystemTools>()
            .WithTools<FileSystemTreeTools>()
            .WithTools<SearchTools>()
            .WithTools<ProcessTools>();

        await hostBuilder.Build().RunAsync();
        return 0;
    }

    public static WebApplication BuildHttpApplication(ServerRoot root, int port = 3001, string[]? configurationArgs = null)
    {
        var builder = WebApplication.CreateBuilder(configurationArgs ?? []);
        builder.Logging.ClearProviders();
        var urls = builder.Configuration["urls"] ?? $"http://127.0.0.1:{port}";
        builder.WebHost.UseUrls(urls);

        RegisterOperationServices(builder.Services, builder.Configuration, root);
        builder.Services.AddMcpServer()
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<FileSystemTools>()
            .WithTools<FileSystemTreeTools>()
            .WithTools<SearchTools>()
            .WithTools<ProcessTools>();

        var app = builder.Build();
        app.MapMcp("/mcp");
        return app;
    }

    private static void RegisterOperationServices(IServiceCollection services, IConfiguration configuration, ServerRoot root)
    {
        services.AddSingleton(root);
        services.Configure<ProcessManagementOptions>(configuration.GetSection(ProcessManagementOptions.SectionName));
        services.AddSingleton<RootedPathResolver>();
        services.AddSingleton<FileSystemOperations>();
        services.AddSingleton<FileSystemTreeOperations>();
        services.AddSingleton<GlobSearchOperations>();
        services.AddSingleton<TextSearchOperations>();
        services.AddSingleton<ProcessOperations>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ProcessOperations>());
    }
}
