using System.Text.Json;

namespace InsuranceRefill.Core;

public sealed record FirebaseDesktopOptions(string ProjectId,string ApiKey,string? StorageBucket,string? AuthFunctionUrl,string? BootstrapKey)
{
    public FirebaseDesktopOptions(string projectId,string apiKey):this(projectId,apiKey,null,null,null) { }
    public static string ConfigurationPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InsuranceRefill-GoogleDrive","firebase-desktop.json");

    public static FirebaseDesktopOptions Load(string? path=null)
    {
        path ??= ConfigurationPath;
        if(!File.Exists(path))
            throw new FileNotFoundException(
                "Firebase desktop configuration is missing. Create firebase-desktop.json using the setup guide.",path);

        using var stream=File.OpenRead(path);
        var value=JsonSerializer.Deserialize<ConfigFile>(stream,
            new JsonSerializerOptions{PropertyNameCaseInsensitive=true});
        if(value is null||string.IsNullOrWhiteSpace(value.ProjectId)||string.IsNullOrWhiteSpace(value.ApiKey))
            throw new InvalidOperationException("Firebase configuration must contain projectId and apiKey.");
        if(value.ProjectId.Any(ch=>!(char.IsAsciiLetterOrDigit(ch)||ch=='-')))
            throw new InvalidOperationException("Firebase projectId contains invalid characters.");
        var bucket=string.IsNullOrWhiteSpace(value.StorageBucket)
            ?$"{value.ProjectId.Trim()}.firebasestorage.app"
            :value.StorageBucket.Trim();
        return new FirebaseDesktopOptions(value.ProjectId.Trim(),value.ApiKey.Trim(),bucket,
            string.IsNullOrWhiteSpace(value.AuthFunctionUrl)?$"https://us-central1-{value.ProjectId.Trim()}.cloudfunctions.net/desktopAuth":value.AuthFunctionUrl.Trim(),
            string.IsNullOrWhiteSpace(value.BootstrapKey)?null:value.BootstrapKey.Trim());
    }

    public static void ClearBootstrapKey(string? path=null)
    {
        path ??= ConfigurationPath;
        if(!File.Exists(path))return;
        System.Text.Json.Nodes.JsonObject? node;
        using(var stream=File.OpenRead(path))
            node=System.Text.Json.Nodes.JsonNode.Parse(stream) as System.Text.Json.Nodes.JsonObject;
        if(node is null||!node.Remove("bootstrapKey"))return;
        File.WriteAllText(path,node.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
    }

    private sealed class ConfigFile
    {
        public string ProjectId { get; set; }="";
        public string ApiKey { get; set; }="";
        public string? StorageBucket { get; set; }
        public string? AuthFunctionUrl { get; set; }
        public string? BootstrapKey { get; set; }
    }
}
