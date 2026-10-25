using System.Text.RegularExpressions;
using System.Data.SQLite;
using Newtonsoft.Json;

namespace com.erlendthune.polpriser
{
    class Program
    {

        static async Task Main(string[] args)
        {
            if (args.Length < 1 || args.Skip(1).Any(option => option != "--verbose" && option != "--resume")
                || (args.Contains("--resume") && args[0] != "get-products-json-files"))
            {
                Console.WriteLine("Usage: dotnet run -- [command] [--verbose] [--resume]");
                Console.WriteLine("--resume is available for get-products-json-files only.");
                Console.WriteLine("Available commands:");
                Console.WriteLine("- create-database");
                Console.WriteLine("- get-products-json-files");
                Console.WriteLine("- create-version-file");
                Console.WriteLine("- extract-product-data");
                return;
            }

            string command = args[0];

            switch (command)
            {
                case "create-database":
                    DatabaseInitializer.ExecuteAsync();
                    break;
                case "create-version-file":
                    CreateVersionFileCommand.ExecuteAsync();
                    break;
                case "get-products-json-files":
                    try
                    {
                        await GetVinmonopoletProductsCommand.ExecuteAsync(args.Contains("--verbose"), args.Contains("--resume"));
                    }
                    catch (Exception error) when (error is HttpRequestException or InvalidOperationException
                        or IOException or Newtonsoft.Json.JsonException or TaskCanceledException)
                    {
                        Console.Error.WriteLine($"Download stopped: {error.Message}");
                        Environment.ExitCode = 1;
                    }
                    break;
                case "extract-product-data":
                     GetVinmonopoletProductsDataCommand.ExecuteAsync();
                    break;
                default:
                    Console.WriteLine($"Unknown command: {command}");
                    break;
            }
        }
    }
}
