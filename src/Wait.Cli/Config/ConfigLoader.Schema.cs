using System.Text;

namespace Wait.Cli.Config;

public static partial class ConfigLoader
{
    // ------------------------------------------------------------------ schema

    // The schema lives at the repository root (config.schema.json) so the same file can be
    // referenced by `$schema` via its raw GitHub URL and embedded into the binary.
    private const string SchemaResourceName = "Wait.Config.config.schema.json";

    private static readonly string SchemaText = LoadSchemaText();

    public static string GenerateSchema() => SchemaText;

    private static string LoadSchemaText()
    {
        using var stream = typeof(ConfigLoader).Assembly.GetManifestResourceStream(SchemaResourceName)
            ?? throw new InvalidOperationException($"embedded config schema is missing: {SchemaResourceName}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().TrimEnd('\r', '\n');
    }
}
