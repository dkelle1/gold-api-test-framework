using ApiTestFramework.OpenApi.Generator;
using ApiTestFramework.OpenApi.Loader;

// ============================================================================
// ApiTestFramework.Generator.Cli
//
// Regenerates test artifacts of ONE consumer project from its offline
// contracts, as described by a generator config file (generator.json):
//   1. Fluent test-data builders (*.g.cs, partial classes)
//   2. Test class scaffolds      (*.cs.txt, promoted to .cs by hand)
//
// All paths inside the config are relative to the config file, so the tool
// knows nothing about any particular product. See docs/framework/generators.md.
// The work is done by GeneratorRunner (ApiTestFramework.OpenApi).
// ============================================================================

const string usage = """
    Usage:
      ApiTestFramework.Generator.Cli [--config <generator.json>] [--service <name>]... [--check] [--strict]
      ApiTestFramework.Generator.Cli normalize <contract.(json|yaml)> [<output.json>]

    Options:
      -c, --config <path>    generator config (default: generator.json in the current directory)
      -s, --service <name>   only this service; repeat or separate with commas
          --check            write nothing; exit 1 when generated files differ from the contracts
          --strict           treat every problem the OpenAPI reader reports as an error
      -h, --help             this text

    normalize                converts a YAML and/or OpenAPI 3.1 contract to OpenAPI 3.0 JSON
                             (the format the Python tools read); prints to stdout without <output.json>

    Exit codes: 0 ok, 1 contract error or stale files, 2 usage or configuration error.
    """;

if (args.Length > 0 && args[0] == "normalize")
    return Normalize(args.Skip(1).ToArray());

string? configPath = null;
var services = new List<string>();
var check = false;
bool? strict = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-h" or "--help":
            Console.WriteLine(usage);
            return 0;
        case "-c" or "--config" when i + 1 < args.Length:
            configPath = args[++i];
            break;
        case "-s" or "--service" when i + 1 < args.Length:
            services.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            break;
        case "--check":
            check = true;
            break;
        case "--strict":
            strict = true;
            break;
        case "generate":
            break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            Console.Error.WriteLine(usage);
            return 2;
    }
}

// Convenience: a generator.json in the current directory
configPath ??= File.Exists("generator.json") ? "generator.json" : null;
if (configPath is null)
{
    Console.Error.WriteLine(usage);
    return 2;
}

return GeneratorRunner.Run(new GeneratorRunOptions
{
    ConfigPath = configPath,
    Services = services,
    Check = check,
    Strict = strict,
    Output = Console.Out,
    Error = Console.Error
}).ExitCode;

static int Normalize(string[] arguments)
{
    if (arguments.Length is < 1 or > 2 || arguments[0].StartsWith('-'))
    {
        Console.Error.WriteLine("Usage: ApiTestFramework.Generator.Cli normalize <contract.(json|yaml)> [<output.json>]");
        return 2;
    }

    var input = Path.GetFullPath(arguments[0]);
    if (!File.Exists(input))
    {
        Console.Error.WriteLine($"Contract file not found: {input}");
        return 2;
    }

    try
    {
        var text = File.ReadAllText(input);
        var normalized = OpenApiSpecNormalizer.Normalize(text, markAnonymousOperations: false);

        // Read the result back, so a file that is written is a file the generators accept.
        var loaded = OpenApiSpecLoader.Parse(normalized.Json, input);
        foreach (var warning in loaded.Warnings.Concat(normalized.Notes).Distinct())
            Console.Error.WriteLine($"warning: {warning}");

        if (arguments.Length == 2)
        {
            var output = Path.GetFullPath(arguments[1]);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, normalized.Json + Environment.NewLine);
            Console.Error.WriteLine(
                $"OpenAPI {normalized.SourceVersion}{(normalized.Converted ? " -> 3.0.3" : string.Empty)}: " +
                $"{loaded.Document.Paths.Count} path(s) -> {output}");
        }
        else
        {
            Console.Out.WriteLine(normalized.Json);
        }

        return 0;
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}
