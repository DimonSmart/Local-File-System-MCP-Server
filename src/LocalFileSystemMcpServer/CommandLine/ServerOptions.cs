namespace LocalFileSystemMcpServer.CommandLine;

public enum ServerTransport
{
    Stdio,
    Http
}

public sealed record ServerOptions(string? RootPath, string? ConfigPath, ServerTransport Transport, int HttpPort)
{
    public static ServerOptions Parse(IReadOnlyList<string> args)
    {
        string? rootPath = null;
        string? configPath = null;
        var transport = ServerTransport.Stdio;
        var httpPort = 3001;
        var portSpecified = false;

        for (var index = 0; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--root":
                    if (rootPath is not null)
                    {
                        throw new ServerStartupException("Specify --root only once.");
                    }

                    if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]))
                    {
                        throw new ServerStartupException("--root requires a path to an existing directory.");
                    }

                    rootPath = args[++index];
                    break;

                case "--config":
                    if (configPath is not null)
                    {
                        throw new ServerStartupException("Specify --config only once.");
                    }

                    if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]))
                    {
                        throw new ServerStartupException("--config requires a path to a JSON project catalog.");
                    }

                    configPath = args[++index];
                    break;

                case "--transport":
                    if (index + 1 >= args.Count)
                    {
                        throw new ServerStartupException("--transport requires either 'stdio' or 'http'.");
                    }

                    transport = args[++index].ToLowerInvariant() switch
                    {
                        "stdio" => ServerTransport.Stdio,
                        "http" => ServerTransport.Http,
                        _ => throw new ServerStartupException("--transport must be either 'stdio' or 'http'.")
                    };
                    break;

                case "--port":
                    if (index + 1 >= args.Count || !int.TryParse(args[index + 1], out httpPort) || httpPort is < 1 or > 65535)
                    {
                        throw new ServerStartupException("--port must be a number from 1 through 65535.");
                    }

                    portSpecified = true;
                    index++;
                    break;
            }
        }

        if (rootPath is null && configPath is null)
        {
            throw new ServerStartupException("Specify either --root for one project or --config for a JSON project catalog. Example: LocalFileSystemMcpServer --root \"C:\\Projects\\my-app\".");
        }

        if (rootPath is not null && configPath is not null)
        {
            throw new ServerStartupException("Specify either --root or --config, not both.");
        }

        if (transport == ServerTransport.Stdio && portSpecified)
        {
            throw new ServerStartupException("--port can be used only with --transport http.");
        }

        return new ServerOptions(rootPath, configPath, transport, httpPort);
    }
}

public sealed class ServerStartupException(string message) : Exception(message);
