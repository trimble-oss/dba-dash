using DBADash;
using DBADashWeb.Security;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DBADashWeb.Setup;

/// <summary>Writes this server's own settings, leaving alone any that setup doesn't ask about</summary>
public static class SettingsFile
{
    public const string Name = "appsettings.local.json";
    /// <summary>The settings from before setup last changed them</summary>
    public const string BackupName = "appsettings.local.previous.json";

    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="protect">Limits who can read a file.  Done before there is anything in it.</param>
    public static void Save(string folder, SetupAnswers answers, Action<string> protect)
    {
        var path = Path.Combine(folder, Name);
        var text = Merge(File.Exists(path) ? File.ReadAllText(path) : null, answers);
        var added = path + ".new";
        File.Delete(added);
        File.Create(added).Dispose();
        protect(added);
        File.WriteAllText(added, text);
        if (File.Exists(path))
        {
            protect(path);
            File.Move(path, Path.Combine(folder, BackupName), true);
        }
        File.Move(added, path);
    }

    internal static string Merge(string? existing, SetupAnswers answers)
    {
        JsonObject root;
        try
        {
            // Read the way the app does: names in any case, comments and trailing commas
            root = string.IsNullOrWhiteSpace(existing) ? new JsonObject(Names)
                : JsonNode.Parse(existing, Names, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"{Name} isn't valid JSON, so setup can't change it.  Correct or remove the file, and try again.");
        }

        root["Address"] = Hosting.ReadAddress(answers.Address).GetLeftPart(UriPartial.Authority);
        root["Certificate"] = answers.Certificate;
        var connection = answers.ConnectionString();
        // Only a password needs to be kept secret, and the rest is easier to check when it can be read
        Section(root, "ConnectionStrings")["Repository"] = answers.IsSqlLogin ? connection.ToMachineProtectedConfigValue() : connection;

        var signIn = Section(root, SignInOptions.Section);
        signIn["Mode"] = answers.IsWindows ? SignInOptions.Windows : SignInOptions.Oidc;
        if (answers.IsWindows)
        {
            signIn["KerberosOnly"] = answers.KerberosOnly;
        }
        else
        {
            var oidc = Section(signIn, "OpenIdConnect");
            oidc["Authority"] = answers.Authority.Trim();
            oidc["ClientId"] = answers.ClientId.Trim();
            oidc["ExtraScopes"] = answers.ExtraScopes.Trim();
            if (answers.ClientSecret.Length > 0) oidc["ClientSecret"] = answers.ClientSecret.ToMachineProtectedConfigValue();
        }

        var administrators = Section(Section(root, AccessOptions.Section), "Administrators");
        administrators["Groups"] = List(answers, true);
        administrators["Users"] = List(answers, false);
        return root.ToJsonString(Format);
    }

    private static readonly JsonNodeOptions Names = new() { PropertyNameCaseInsensitive = true };

    // With Windows, names are kept so that the file can be read.  They are looked up when the app starts.
    private static JsonArray List(SetupAnswers answers, bool groups) =>
        new(answers.Administrators.Where(a => a.IsGroup == groups).Select(a => (JsonNode)JsonValue.Create(answers.IsWindows ? a.Name : a.Id)).ToArray());

    private static JsonObject Section(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject section) return section;
        section = new JsonObject(Names);
        parent[name] = section;
        return section;
    }
}
